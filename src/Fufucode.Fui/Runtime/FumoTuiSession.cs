using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

/// <summary>
/// FumoHost 里一个 FUMO 会话在本窗口的代理。会话只由宿主持有：本端经 <see cref="RemoteSession"/> 按序收帧、发命令，
/// 帧投影成 <see cref="TuiEvent"/>；审批与交互只显示发给本窗口或未指定窗口的那些。关闭代理只是退订，回合在宿主里继续。
/// </summary>
internal sealed partial class FumoTuiSession : ITuiSession, IFuiWorkbenchSession, IChatAttachments, IFuiStructuredPromptSession,
    IFuiPlanSession, IFuiSessionInspector, IFuiStatusProvider, IFuiRuntimeCatalogManagement, IFuiProviderSession,
    IFuiBusyPromptSession, IFuiBusyAttachmentSession, IFuiQueueControlSession, IFuiContextNoteSession,
    IFuiSessionSyncSession, IFuiDialogSession, IFuiExtensionSession, IFuiSubagentControlSession,
    IFuiAppSettingsSession, IFuiTabSession, IFuiHostControlSession
{
    private static readonly string NativeBackend = BackendCapabilities.StorageId(BackendId.NativeCSharp);

    private readonly RemoteSession _remote;
    private readonly FumoClientRuntime _runtime;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Lock _gate = new();
    private readonly HashSet<string> _visibleApprovals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visibleDialogs = new(StringComparer.Ordinal);
    private readonly Task _pump;
    private FumoEventProjection _projection;
    private IReadOnlyList<HostBackgroundCommand> _background;
    private string? _lastTitle;
    // 回合落定后等宿主宣布空闲再投影，期间的普通发送会被宿主当成后续消息。
    private SessionEvent.TurnSettled? _settled;
    // 本端已提交、宿主还没宣布空闲的回合（其他窗口发起的回合也算）。
    private bool _workerPending;
    private bool _settledWhileInflight;
    private int _inflight;
    private bool _closing;
    private Task? _shutdown;

    private FumoTuiSession(RemoteSession remote, FumoClientRuntime runtime,
        IReadOnlyList<HostExtension>? hostExtensions = null)
    {
        _remote = remote;
        _runtime = runtime;
        var snapshot = remote.Snapshot;
        var history = FumoEventProjection.ToSessionHistory(snapshot.History);
        var projected = FumoEventProjection.ReadHistoryWithSources(history, snapshot.History.Native, snapshot.History.FilePath,
            snapshot.Timeline);
        History = projected.Lines;
        HistorySources = projected.Sources;
        _projection = NewProjection(history);
        _background = snapshot.State.BackgroundCommands;
        lock (_gate) ApplySnapshotLocked(snapshot, announceHistory: false);
        var reportedFailures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (hostExtensions is not null)
        {
            foreach (var status in hostExtensions)
                if (status.Phase == Fufucode.Core.Extensions.ExtensionPhase.Failed && reportedFailures.Add(status.Id))
                    _events.Writer.TryWrite(new TuiEvent.Message("extension:" + status.Id, "info", $"扩展 {status.Id}：{status.Error}"));
        }
        foreach (var status in runtime.Extensions.List())
            if (status.Phase == Fufucode.Core.Extensions.ExtensionPhase.Failed && reportedFailures.Add(status.Id))
                _events.Writer.TryWrite(new TuiEvent.Message("extension:" + status.Id, "info", $"扩展 {status.Id}：{status.Error}"));
        if (snapshot.State.PreviousRunInterrupted && !snapshot.State.Busy)
            _events.Writer.TryWrite(new TuiEvent.Status("上次运行已中断", false));
        runtime.Retain();
        _pump = Task.Run(PumpAsync);
    }

    public string Project => _remote.Info.ProjectPath;
    public string Id => _remote.Id;
    public AppSettingsStore AppSettings => _runtime.Settings;
    public string? Model => _remote.State.Model;
    public string? CurrentPlanSnippet => _remote.State.PlanSnippet;
    public string ExecutionMode => _remote.State.ExecutionMode ?? "unknown";
    public string? ThinkingLevel => _remote.State.ThinkingLevel;
    public long? ContextWindow => _remote.State.ContextWindow;
    public string RuntimeLabel => "FUMO";
    public bool? HostIsElevated => _remote.HostIsElevated;
    public int? HostPid => _remote.HostPid;
    public string? HostEpoch => _remote.HostEpoch;
    public int QueuedCount => _remote.State.QueuedCount;
    public bool CanSendImages => _remote.State.CanSendImages;
    public FuiUsageInfo? LiveUsage => _remote.State.Usage is { AssistantMessageCount: > 0 } usage
        ? new(usage.Input.Value, usage.Output.Value, usage.TotalTokens.Value, usage.CacheRead.Value, usage.CacheWrite.Value)
        : null;
    public string? UsageSummary
    {
        get
        {
            if (_remote.State.Usage is not { AssistantMessageCount: > 0 } usage) return null;
            static string Number(long? value) => value is { } known
                ? known >= 1_000_000 ? (known / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + "M"
                : known >= 1_000 ? (known / 1_000d).ToString("0.0", CultureInfo.InvariantCulture) + "k"
                : known.ToString(CultureInfo.InvariantCulture)
                : "?";
            return Number(usage.Input.Value) + "/" + Number(usage.Output.Value);
        }
    }
    public IReadOnlyList<TuiLine> History { get; }
    public IReadOnlyList<string?> HistorySources { get; }
    public ChannelReader<TuiEvent> Events => _events.Reader;

    // ── 打开 ──────────────────────────────────────────────────────

    public static async Task<FumoTuiSession> OpenAsync(string project, string? dataRoot, string? sessionId,
        bool resumeLatest, CancellationToken ct, string? checkpointsMode = null)
    {
        ct.ThrowIfCancellationRequested();
        if (sessionId is not null && resumeLatest)
            throw new ArgumentException("--session 与 --continue 不能同时使用。");
        project = AppDataLayout.NormalizeProjectPath(project);
        var runtime = new FumoClientRuntime(new AppDataLayout(dataRoot), checkpointsMode);
        try
        {
            var selected = SelectSession(runtime, project, sessionId, resumeLatest, allowOtherProjects: false);
            var targetProject = selected is null ? project : runtime.Metadata.GetProject(selected.ProjectId).Path;
            var reusedEmpty = false;
            if (selected is null && sessionId is null && !resumeLatest)
            {
                selected = await FindReusableEmptySessionAsync(runtime, targetProject, ct);
                reusedEmpty = selected is not null;
            }
            await runtime.StartAsync(targetProject, ct);
            return await OpenSelectedAsync(runtime, targetProject, selected, ct, reusedEmpty, runtime.NextTabId());
        }
        finally { await runtime.ReleaseAsync(); }
    }

    public async Task<ITuiSession> CloneTabAsync(string tabId, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var remote = await FuiHostCalls.Run(() => RemoteSession.OpenAsync(_runtime.RemoteForTab(tabId), Id, operation.Token));
        try { return new FumoTuiSession(remote, _runtime); }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }
    }

    public async Task<ITuiSession> OpenTabAsync(string tabId, string? sessionId, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var token = operation.Token;
        if (string.IsNullOrWhiteSpace(sessionId))
            return await OpenSelectedAsync(_runtime, Project, null, token, clientId: tabId);
        var target = SelectSession(_runtime, Project, sessionId.Trim(), false, allowOtherProjects: true)!;
        var targetProject = _runtime.Metadata.GetProject(target.ProjectId).Path;
        return await OpenSelectedAsync(_runtime, targetProject, target, token, clientId: tabId);
    }

    public void NotifyFocused()
    {
        var sessionId = Id;
        _ = Task.Run(async () =>
        {
            try { await _runtime.Host.FocusSessionAsync(sessionId).ConfigureAwait(false); }
            catch { }
        });
    }

    /// <summary>新开或订阅宿主里的会话。新会话默认完全访问权限并立即落盘，空会话同样可恢复。</summary>
    private static async Task<FumoTuiSession> OpenSelectedAsync(FumoClientRuntime runtime, string project, SessionRecord? selected,
        CancellationToken ct, bool reusedEmpty = false, string? clientId = null)
    {
        var hadMessages = selected is not null && CheckPersistedHistory(runtime.Layout, selected);
        ct.ThrowIfCancellationRequested();
        var options = runtime.RemoteForTab(clientId);
        var remote = await FuiHostCalls.Run(() => selected is null
            ? RemoteSession.CreateAsync(options,
                new HostCreateArgs(project, Backend: NativeBackend, ExecutionMode: FuiPermissionModes.FullAccess), ct)
            : RemoteSession.OpenAsync(options, selected.Id, ct));
        try
        {
            if (hadMessages && remote.Snapshot.History.Native.Count == 0)
                throw new InvalidDataException("FUMO 未能恢复已有历史；未打开替代会话。");
            if (selected is not null &&
                !File.Exists(NativeSessionFactory.SessionFilePath(runtime.Layout, selected.ProjectId, selected.Id)))
                await FuiHostCalls.Run(() => remote.SetModeAsync(FuiPermissionModes.FullAccess, ct));
            if (reusedEmpty) await SyncReusedEmptyDefaultsAsync(runtime.Settings.Current, remote, ct);
            IReadOnlyList<HostExtension>? hostExtensions = null;
            try { hostExtensions = (await runtime.Host.ListExtensionsAsync(ct)).Extensions; }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            return new FumoTuiSession(remote, runtime, hostExtensions);
        }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }
    }

    /// <summary>沿用空会话时把模型与思考等级对齐当前默认值；思考等级新模型不接受时保留会话原值。</summary>
    private static async Task SyncReusedEmptyDefaultsAsync(AppSettings settings, RemoteSession remote, CancellationToken ct)
    {
        var desiredModel = string.IsNullOrWhiteSpace(settings.Endpoint?.ModelId) ? settings.SelectedModel : settings.Endpoint.ModelId;
        var desiredThinking = string.IsNullOrWhiteSpace(settings.ThinkingLevel) ? "off" : FuiThinkingLevels.Normalize(settings.ThinkingLevel);
        if (!string.IsNullOrWhiteSpace(desiredModel) && !string.Equals(remote.State.Model, desiredModel, StringComparison.Ordinal))
            await FuiHostCalls.Run(() => remote.SetModelAsync(desiredModel, null, ct));
        if (!string.Equals(remote.State.ThinkingLevel ?? "off", desiredThinking, StringComparison.OrdinalIgnoreCase))
        {
            try { await remote.SetThinkingAsync(desiredThinking, ct); }
            catch (HostRequestException) { }
        }
    }

    /// <summary>不在宿主里被任何窗口打开、也没被其他端占用的已知空会话；两个新窗口不会落到同一条空会话上。</summary>
    private static async Task<SessionRecord?> FindReusableEmptySessionAsync(FumoClientRuntime runtime, string project,
        CancellationToken ct)
    {
        var owner = runtime.Metadata.TryGetProject(project);
        if (owner is null) return null;
        var archivedProjects = ProjectArchive.LoadSet(runtime.Metadata);
        var fumoDir = Path.Combine(runtime.Layout.ProjectSessionsDirectory(owner.Id), "fumo");
        HashSet<string>? open = null;
        foreach (var record in runtime.Metadata.ListSessions(owner.Id))
        {
            if (record.Backend != BackendId.NativeCSharp) continue;
            if (!string.IsNullOrWhiteSpace(record.Name)) continue;
            if (SessionArchive.IsArchived(runtime.Metadata, record, archivedProjects)) continue;
            if (!IsKnownEmptySession(runtime.Layout, runtime.Metadata, record)) continue;
            if (SessionTurnLock.IsBusy(fumoDir, record.Id, out _)) continue;
            open ??= (await LiveSessionsAsync(runtime, ct)).Where(s => s.Subscribers > 0).Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (open.Contains(record.Id)) continue;
            return record;
        }
        return null;
    }

    /// <summary>宿主当前持有的会话（连不上宿主时拉起它）。</summary>
    private static async Task<IReadOnlyList<HostLiveSession>> LiveSessionsAsync(FumoClientRuntime runtime, CancellationToken ct) =>
        (await FuiHostCalls.Run(() => RemoteSession.QueryAsync<HostStatus>(runtime.Remote, HostProtocol.Ops.Status, null, ct)))
        .Sessions;

    private static bool IsKnownEmptySession(AppDataLayout layout, DesktopMetadataStore metadata, SessionRecord record)
    {
        if (SessionPresence.IsEstablished(metadata, record)) return false;
        var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        if (!File.Exists(path)) return string.IsNullOrWhiteSpace(record.FilePath);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            return KernelEventLog.InspectSummary(stream).MessageCount == 0;
        }
        catch
        {
            return false;
        }
    }

    private static SessionRecord? SelectSession(FumoClientRuntime runtime, string project,
        string? id, bool resumeLatest, bool allowOtherProjects = false)
    {
        if (id is null && !resumeLatest) return null;
        var metadata = runtime.Metadata;
        var owner = metadata.TryGetProject(project);
        if (id is not null)
        {
            var record = metadata.TryGetSession(id);
            if (record is null && owner is not null)
            {
                var localMatches = metadata.ListSessions(owner.Id)
                    .Where(candidate => candidate.Backend == BackendId.NativeCSharp &&
                                        candidate.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (localMatches.Length == 1) record = localMatches[0];
                else if (localMatches.Length > 1)
                    throw new InvalidOperationException($"会话前缀“{id}”匹配当前项目的多条会话，请使用更长前缀或完整 ID。");
            }
            if (record is null && allowOtherProjects)
            {
                var globalMatches = metadata.ListAllSessions()
                    .Where(candidate => candidate.Backend == BackendId.NativeCSharp &&
                                        candidate.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (globalMatches.Length == 1) record = globalMatches[0];
                else if (globalMatches.Length > 1)
                    throw new InvalidOperationException($"会话前缀“{id}”匹配多条会话，请使用更长前缀或完整 ID。");
            }
            record ??= metadata.GetSession(id);
            if (!allowOtherProjects && owner?.Id != record.ProjectId)
                throw new InvalidOperationException("所选会话不属于当前项目。");
            if (record.Backend != BackendId.NativeCSharp)
                throw new InvalidOperationException("所选会话不是 FUMO 会话。");
            var recordProject = metadata.GetProject(record.ProjectId);
            if (!Directory.Exists(recordProject.Path))
                throw new DirectoryNotFoundException($"会话所属项目目录已不存在：{recordProject.Path}");
            return record;
        }
        // ListSessions is ordered by last_opened_utc. Skip known-empty ghost sessions so --continue
        // lands on a real conversation, while never hiding corrupt or missing persisted files.
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        if (owner is not null)
        {
            var candidates = metadata.ListSessions(owner.Id)
                .Where(record => record.Backend == BackendId.NativeCSharp &&
                                 !SessionArchive.IsArchived(metadata, record, archivedProjects))
                .ToArray();
            var nonEmpty = candidates.FirstOrDefault(record => !IsKnownEmptySession(runtime.Layout, metadata, record));
            if (nonEmpty is not null) return nonEmpty;
            var fallback = candidates.FirstOrDefault();
            if (fallback is not null) return fallback;
        }
        throw new InvalidOperationException("当前项目没有可继续的 FUMO 会话。");
    }

    private static bool CheckPersistedHistory(AppDataLayout layout, SessionRecord record)
    {
        // An explicit terminal resume must not claim that an empty replacement is the previous conversation.
        if (Path.GetFileName(record.Id) != record.Id)
            throw new InvalidDataException("FUMO 会话历史路径无效。");
        var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        if (!File.Exists(path))
        {
            if (!string.IsNullOrWhiteSpace(record.FilePath))
                throw new FileNotFoundException("找不到 FUMO 会话历史文件。", path);
            return false;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var relocatedMatch = record.FilePath is { Length: > 0 } stored &&
            string.Equals(Path.GetFileName(stored), record.Id + ".jsonl", comparison) &&
            string.Equals(Path.GetFileName(Path.GetDirectoryName(stored)), "fumo", comparison) &&
            File.Exists(path);
        if (record.FilePath is not null &&
            !string.Equals(Path.GetFullPath(path), Path.GetFullPath(record.FilePath), comparison) &&
            !relocatedMatch)
            throw new InvalidDataException("FUMO 会话历史路径无效。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.SequentialScan);
        return KernelEventLog.InspectSummary(stream).MessageCount != 0;
    }

    // ── 发送、队列与停止 ──────────────────────────────────────────

    public Task SendAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync(text, HostDelivery.Immediate, null, null, null, ct);
    }

    public Task SteerAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync(text, HostDelivery.Steer, null, null, null, ct);
    }

    public Task QueueAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync(text, HostDelivery.FollowUp, null, null, null, ct);
    }

    /// <summary>
    /// 本地先做与宿主相同的空闲 / 运行中检查给出可读的提示；宿主是最终裁决者。
    /// 立即发送在请求发出前就标记回合与待显示的图片：宿主可能在应答之前就推来这条用户消息。
    /// </summary>
    private async Task SubmitAsync(string text, HostDelivery delivery, IReadOnlyList<ChatImage>? images,
        IReadOnlyList<string?>? imageHashes, IReadOnlyList<TuiImage>? display, CancellationToken ct)
    {
        var immediate = delivery == HostDelivery.Immediate;
        var reserveTurn = immediate && images is not { Count: > 0 };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (immediate) EnsureIdleLocked();
            else EnsureRunningLocked();
            if (reserveTurn)
            {
                _inflight++;
                _workerPending = true;
                _settledWhileInflight = false;
            }
            if (immediate) _projection.ExpectUserImages(display);
        }
        try
        {
            await FuiHostCalls.Run(() => _remote.SendAsync(text, delivery, images, ct, imageHashes));
        }
        catch
        {
            lock (_gate)
            {
                if (reserveTurn)
                {
                    _projection.ExpectUserImages(null);
                    _workerPending = _remote.State.Busy;
                }
            }
            throw;
        }
        finally
        {
            if (reserveTurn)
                lock (_gate)
                {
                    _inflight--;
                    if (_inflight == 0 && _settledWhileInflight && _settled is null)
                    {
                        _settledWhileInflight = false;
                        _workerPending = false;
                    }
                }
        }
    }

    private void EnsureIdleLocked()
    {
        var state = _remote.State;
        if (_workerPending || state.Busy || state.QueuedCount != 0)
            throw new InvalidOperationException("会话仍在运行；请使用 /queue 排队或 /steer 插话。");
    }

    private void EnsureRunningLocked()
    {
        if (!_workerPending || _settled is not null ||
            _remote.State.Activity is not (SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying))
            throw new InvalidOperationException("仅能向运行中的会话插话或排队。");
    }

    public async Task<FuiDequeuedPrompt?> DequeueLastAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        var dequeued = await FuiHostCalls.Run(() => _remote.DequeueLastAsync(ct));
        return dequeued is null ? null : new(dequeued.Text, dequeued.WasSteering, dequeued.Images);
    }

    /// <summary>备注追加在下一轮请求的尾部；宿主拒绝时如实报错。</summary>
    public void AddContextNote(string note)
    {
        ThrowIfClosing();
        _ = AddContextNoteAsync(note);
    }

    private async Task AddContextNoteAsync(string note)
    {
        try { await FuiHostCalls.Run(() => _remote.AddContextNoteAsync(note, _lifetime.Token)); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) { Notice("error", "上下文备注未能送达：" + e.Message); }
    }

    public IReadOnlyList<NativeSubagentJobSnapshot> ListSubagentJobs() => _closing ? [] : _remote.State.Subagents;

    public Task<NativeSubagentControlResult> StopSubagentAsync(string jobId, CancellationToken ct)
    {
        ThrowIfClosing();
        return FuiHostCalls.Run(() => _remote.StopSubagentAsync(jobId, ct));
    }

    public Task<NativeSubagentControlResult> ResumeSubagentAsync(string jobId, string? prompt, CancellationToken ct)
    {
        ThrowIfClosing();
        return FuiHostCalls.Run(() => _remote.ResumeSubagentAsync(jobId, prompt, ct));
    }

    public async Task<FuiHostElevationSnapshot> ReadHostElevationAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        using var operation = BeginOperation(ct);
        var clientElevated = HostElevation.IsCurrentProcessElevated();
        try
        {
            var status = await FuiHostCalls.Run(() => _runtime.Host.StatusAsync(operation.Token)).ConfigureAwait(false);
            HostResourceSnapshot? resources = null;
            try { resources = await _runtime.Host.ResourcesAsync(operation.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            return new FuiHostElevationSnapshot(
                ClientElevated: clientElevated,
                HostElevated: status.IsElevated,
                HostPid: status.Pid,
                HostEpoch: status.Epoch,
                LiveSessions: status.Sessions.Count,
                ActiveTurns: resources?.ActiveTurns ?? 0,
                WaitingTurns: resources?.WaitingTurns ?? 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FuiHostElevationSnapshot(
                ClientElevated: clientElevated,
                HostElevated: _remote.HostIsElevated,
                HostPid: _remote.HostPid,
                HostEpoch: _remote.HostEpoch,
                LiveSessions: 0,
                ActiveTurns: 0,
                WaitingTurns: 0);
        }
    }

    public async Task<HostWelcome> RestartHostAsync(bool force, CancellationToken ct)
    {
        ThrowIfClosing();
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => _runtime.Host.RestartHostAsync(force, operation.Token)).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        return FuiHostCalls.Run(() => _remote.StopAsync(ct));
    }

    // ── 元数据（草稿、标题标记）直接读写数据根 ────────────────────

    public string? LoadPersistedDraft()
    {
        try { return _runtime.Metadata.GetDraft(Id); }
        catch { return null; }
    }

    public void SavePersistedDraft(string text)
    {
        try { _runtime.Metadata.SetDraft(Id, text ?? ""); }
        catch { }
    }

    public bool CanAutoTitle()
    {
        try
        {
            var pres = SessionPresentation.Load(_runtime.Metadata, Id);
            return !pres.NameUserSet && !pres.NameAutoAttempted;
        }
        catch { return true; }
    }

    public bool IsNameUserSet
    {
        get
        {
            try { return SessionPresentation.Load(_runtime.Metadata, Id).NameUserSet; }
            catch { return false; }
        }
    }

    public void MarkAutoTitleAttempted()
    {
        try
        {
            var metadata = _runtime.Metadata;
            var pres = SessionPresentation.Load(metadata, Id);
            if (!pres.NameAutoAttempted)
                SessionPresentation.Save(metadata, Id, pres with { NameAutoAttempted = true });
        }
        catch { }
    }

    // ── 审批与交互 ────────────────────────────────────────────────

    public Task RespondAsync(string id, bool allow, CancellationToken ct) => DecideAsync(id, allow ? "approve" : "deny", ct);

    // Grants an outside command start directory for the rest of this session (only offered when AllowSession).
    public Task RespondForSessionAsync(string id, CancellationToken ct) => DecideAsync(id, "approve-session", ct);

    private async Task DecideAsync(string id, string decision, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (!_visibleApprovals.Contains(id)) throw new InvalidOperationException("审批不存在或已失效。");
        }
        var result = await FuiHostCalls.Run(() => _remote.ApproveAsync(id, decision, ct));
        if (!result.Accepted) throw new InvalidOperationException(result.Message ?? "审批已失效。");
    }

    public async Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (!_visibleDialogs.Remove(id)) throw new InvalidOperationException("交互请求不存在或已失效。");
        }
        await FuiHostCalls.Run(() => _remote.RespondDialogAsync(id, response, ct));
    }

    private bool ForThisWindow(string? target) => target is null || target == _remote.ClientName;

    private void ShowApprovalLocked(HostApproval approval)
    {
        if (!ForThisWindow(approval.Target))
        {
            CloseApprovalLocked(approval.ApprovalId);
            return;
        }
        if (!_visibleApprovals.Add(approval.ApprovalId)) return;
        // 只显示请求里给出的说明；没有说明时给出工具名与原始参数，不做无内容的是非提问。
        string? text = null;
        try
        {
            using var data = JsonDocument.Parse(approval.ArgsJson);
            if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String)
                text = message.GetString();
        }
        catch (JsonException) { }
        _events.Writer.TryWrite(new TuiEvent.Approval(approval.ApprovalId,
            string.IsNullOrWhiteSpace(text) ? $"{approval.ToolName}\n{approval.ArgsJson}" : text, approval.AllowSession));
    }

    private void CloseApprovalLocked(string id)
    {
        if (_visibleApprovals.Remove(id)) _events.Writer.TryWrite(new TuiEvent.ApprovalClosed(id));
    }

    private void ShowDialogLocked(HostDialog dialog)
    {
        if (!ForThisWindow(dialog.Target))
        {
            CloseDialogLocked(dialog.DialogId);
            return;
        }
        if (!_visibleDialogs.Add(dialog.DialogId)) return;
        var payload = dialog.Payload;
        string? Field(string name) =>
            payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        string[]? options = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("options", out var arr) &&
                            arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray()
            : null;
        var title = Field("title") ?? dialog.Method switch
        {
            "ask_user" => "模型提问",
            "select" => "请选择一项",
            "input" => "请输入内容",
            "editor" => "编辑内容",
            _ => $"交互请求（{dialog.Method}）"
        };
        _events.Writer.TryWrite(new TuiEvent.DialogRequest(dialog.DialogId, dialog.Method, title, Field("message"), options,
            Field("placeholder"), Field("prefill"), dialog.Method == "ask_user" ? payload.GetRawText() : null));
    }

    private void CloseDialogLocked(string id)
    {
        if (_visibleDialogs.Remove(id)) _events.Writer.TryWrite(new TuiEvent.DialogClosed(id));
    }

    private void CloseInteractionsLocked()
    {
        foreach (var id in _visibleApprovals) _events.Writer.TryWrite(new TuiEvent.ApprovalClosed(id));
        _visibleApprovals.Clear();
        foreach (var id in _visibleDialogs) _events.Writer.TryWrite(new TuiEvent.DialogClosed(id));
        _visibleDialogs.Clear();
    }

    // ── 帧 ────────────────────────────────────────────────────────

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var update in _remote.Updates.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                lock (_gate)
                {
                    if (_closing) return;
                    Apply(update);
                }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) { Notice("error", "会话连接异常：" + e.GetBaseException().Message); }
    }

    /// <summary>持锁调用。状态与审批只按帧携带的值处理：<see cref="RemoteSession.State"/> 可能已领先于正在处理的帧。</summary>
    private void Apply(RemoteUpdate update)
    {
        switch (update)
        {
            case RemoteUpdate.Event e: OnSessionEventLocked(e.Value); break;
            case RemoteUpdate.State s: OnStateLocked(s.Value); break;
            case RemoteUpdate.Approval a: ShowApprovalLocked(a.Value); break;
            case RemoteUpdate.ApprovalClosed a: CloseApprovalLocked(a.Value.ApprovalId); break;
            case RemoteUpdate.Dialog d: ShowDialogLocked(d.Value); break;
            case RemoteUpdate.DialogClosed d: CloseDialogLocked(d.Value.DialogId); break;
            case RemoteUpdate.Notice n when n.Value.Kind == "background":
                _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(ToCommands(_background), n.Value.Text));
                break;
            case RemoteUpdate.Notice n: Notice(n.Value.Kind == "error" ? "error" : "info", n.Value.Text); break;
            case RemoteUpdate.Resynced r: ApplySnapshotLocked(r.Snapshot, announceHistory: true); break;
            case RemoteUpdate.Connection { Connected: false }:
                _events.Writer.TryWrite(new TuiEvent.Status("与宿主的连接已断开，正在重连", _workerPending));
                break;
            case RemoteUpdate.Connection { Connected: true }:
                _events.Writer.TryWrite(new TuiEvent.Status(_workerPending ? "运行中" : "已重新连接", _workerPending));
                break;
        }
    }

    private void OnSessionEventLocked(SessionEvent e)
    {
        FlushSettledLocked();
        if (e is SessionEvent.ActivityChanged { Activity: SessionActivity.Running } or SessionEvent.QueueChanged { QueuedCount: > 0 })
        {
            _workerPending = true;
            _settledWhileInflight = false;
        }
        if (e is SessionEvent.TurnSettled or SessionEvent.ActivityChanged { Activity: SessionActivity.Cancelling })
            CloseInteractionsLocked();
        if (e is SessionEvent.TurnSettled settled && _projection.QueuedCount == 0)
        {
            _settled = settled;
            return;
        }
        _projection.OnEvent(e);
    }

    private void OnStateLocked(HostSessionState state)
    {
        if (!state.Busy)
        {
            var hadSettled = _settled is not null;
            FlushSettledLocked();
            if (_workerPending)
            {
                if (_inflight == 0)
                {
                    _workerPending = false;
                    _settledWhileInflight = false;
                }
                else
                {
                    _settledWhileInflight = true;
                }
                if (!hadSettled)
                    _events.Writer.TryWrite(new TuiEvent.Status(state.RecoverableQueue.Count > 0 ? "已取消排队" : "已完成", false));
            }
        }
        if (!string.Equals(_lastTitle, state.Title, StringComparison.Ordinal))
        {
            _lastTitle = state.Title;
            _events.Writer.TryWrite(new TuiEvent.TitleChanged(
                string.IsNullOrWhiteSpace(state.Title) ? null : state.Title));
        }
        if (!SameCommands(_background, state.BackgroundCommands))
        {
            _background = state.BackgroundCommands;
            _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(ToCommands(_background), null));
        }
    }

    private void FlushSettledLocked()
    {
        if (_settled is not { } settled) return;
        _settled = null;
        if (_inflight == 0)
        {
            _workerPending = false;
            _settledWhileInflight = false;
        }
        else
        {
            _settledWhileInflight = true;
        }
        _projection.OnEvent(settled);
    }

    /// <summary>
    /// 打开时与重同步时的整份状态。重同步丢弃本地的流式内容与待批项：时间线、交互与状态都以快照为准。
    /// </summary>
    private void ApplySnapshotLocked(HostSnapshot snapshot, bool announceHistory)
    {
        var state = snapshot.State;
        _lastTitle = state.Title;
        if (announceHistory)
        {
            var history = FumoEventProjection.ToSessionHistory(snapshot.History);
            var projected = FumoEventProjection.ReadHistoryWithSources(history, snapshot.History.Native, snapshot.History.FilePath,
                snapshot.Timeline);
            _events.Writer.TryWrite(new TuiEvent.HistorySynced(projected.Lines, projected.Sources,
                string.IsNullOrWhiteSpace(state.Title) ? null : state.Title));
            _projection = NewProjection(history);
            CloseInteractionsLocked();
            _settled = null;
        }
        _projection.Seed(state, snapshot.Timeline);
        if (state.Subagents.Count > 0) _projection.SeedAgents(state.Subagents);
        _workerPending = state.Busy || _inflight > 0;
        if (announceHistory || state.Queue.Count > 0)
            _events.Writer.TryWrite(new TuiEvent.QueueUpdated(state.Queue.Select(q => new FuiQueueEntry(q.Text, q.Steering)).ToArray()));
        if (state.Busy) _events.Writer.TryWrite(new TuiEvent.Status(BusyText(state), true));
        else if (announceHistory) _events.Writer.TryWrite(new TuiEvent.Status("已与宿主同步", false));
        _background = state.BackgroundCommands;
        if (announceHistory || _background.Count > 0)
            _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(ToCommands(_background), null));
        foreach (var approval in snapshot.Approvals) ShowApprovalLocked(approval);
        foreach (var dialog in snapshot.Dialogs) ShowDialogLocked(dialog);
    }

    private FumoEventProjection NewProjection(SessionHistory history)
    {
        var messages = history.CurrentBranchMessages;
        return new(_events.Writer, messages.Count,
            messages.Sum(message => message.Content.OfType<PiToolCallBlock>().Count()),
            messages.Sum(message => message.Content.OfType<PiThinkingBlock>().Count()));
    }

    private static string BusyText(HostSessionState state) => state.Activity switch
    {
        SessionActivity.Cancelling => "正在停止",
        SessionActivity.Compacting => "正在压缩上下文",
        SessionActivity.Retrying => "正在重试",
        _ => state.QueuedCount > 0 ? $"运行中 · 排队 {state.QueuedCount}" : "运行中"
    };

    private static FuiBackgroundCommand[] ToCommands(IReadOnlyList<HostBackgroundCommand> commands) =>
        commands.Select(c => new FuiBackgroundCommand(c.Id, c.Command, c.StartedAt)).ToArray();

    private static bool SameCommands(IReadOnlyList<HostBackgroundCommand> a, IReadOnlyList<HostBackgroundCommand> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.Id == pair.Second.Id);

    private void Notice(string kind, string text) =>
        _events.Writer.TryWrite(new TuiEvent.Message(Guid.NewGuid().ToString("N"), kind, text));

    private void ThrowIfClosing() => ObjectDisposedException.ThrowIf(_closing, this);

    private CancellationTokenSource BeginOperation(CancellationToken ct)
    {
        ThrowIfClosing();
        return CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
    }

    // ── 关闭 ──────────────────────────────────────────────────────

    /// <summary>退订并断开；回合在宿主里继续（关窗时是否停止由窗口按设置决定）。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        lock (_gate)
        {
            _closing = true;
            CloseInteractionsLocked();
        }
        _lifetime.Cancel();
        try { await _pump.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        try { await _remote.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            _events.Writer.TryComplete();
            _lifetime.Dispose();
            await _runtime.ReleaseAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>把宿主的拒绝换成本端可读的异常：宿主给的原因原样保留，只把约定的错误码翻成说明。</summary>
internal static class FuiHostCalls
{
    public static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try { return await call().ConfigureAwait(false); }
        catch (HostRequestException e) { throw Translate(e); }
    }

    public static async Task Run(Func<Task> call)
    {
        try { await call().ConfigureAwait(false); }
        catch (HostRequestException e) { throw Translate(e); }
    }

    public static Exception Translate(HostRequestException e) => e.Error switch
    {
        "busy" => new InvalidOperationException("会话仍在运行；请使用 /queue 排队或 /steer 插话。", e),
        "project-trust-required" => new InvalidOperationException("项目尚未确认信任；重开 fui 会先询问，也可在桌面端改选。", e),
        _ => new InvalidOperationException(e.Error, e),
    };
}
