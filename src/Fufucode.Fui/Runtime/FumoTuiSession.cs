using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Approvals;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

/// <summary>Owns one actual FUMO lease. No subprocess or external-backend selection path.</summary>
internal sealed partial class FumoTuiSession : ITuiSession, IFuiWorkbenchSession, IChatAttachments, IFuiStructuredPromptSession,
    IFuiPlanSession, IFuiSessionInspector, IFuiStatusProvider, IFuiRuntimeCatalogSource, IFuiProviderSession,
    IFuiBusyPromptSession, IFuiBusyAttachmentSession, IFuiQueueControlSession, IFuiContextNoteSession,
    IFuiSessionSyncSession, IFuiDialogSession, IFuiExtensionSession, IFuiSubagentControlSession,
    IFuiAppSettingsSession
{
    private readonly PersistentSession _session;
    private readonly FumoProjectRuntime _project;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _workbenchLifetime = new();
    private readonly IExtensionUiSession _ui;
    private readonly SharedApprovalGate _approvals;
    private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly FumoEventProjection _projection;
    private readonly object _lifecycle = new();
    private readonly HashSet<string> _visibleApprovals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExtensionUiRequest> _visibleDialogs = new(StringComparer.Ordinal);
    private Task? _shutdown;
    private Task _settling = Task.CompletedTask;
    private bool _closing;
    private long _turnRevision;
    private long _statusContextWindow = -1;
    private long _statusContextTokens = -1;
    private long _lastExternalSyncTicks;
    // Reserves an accepted prompt before the native worker announces ActivityChanged.
    private volatile bool _workerPending;

    private FumoTuiSession(PersistentSession session, FumoProjectRuntime project)
    {
        _session = session;
        _project = project;
        var settings = project.Manager.Settings.Current;
        _imageEndpoint = settings.Endpoint;
        _nativeProbeModel = string.IsNullOrWhiteSpace(_imageEndpoint?.ModelId) ? settings.SelectedModel : _imageEndpoint.ModelId;
        _ui = session.Chat as IExtensionUiSession
            ?? throw new InvalidOperationException("FUMO 会话没有原生审批入口。");
        var historyProjection = FumoEventProjection.ReadHistoryWithSources(session);
        History = historyProjection.Lines;
        HistorySources = historyProjection.Sources;
        var historyMessages = session.History.CurrentBranchMessages;
        _projection = new(_events.Writer, historyMessages.Count,
            historyMessages.Sum(message => message.Content.OfType<PiToolCallBlock>().Count()),
            historyMessages.Sum(message => message.Content.OfType<PiThinkingBlock>().Count()));
        _approvals = SharedApprovalRegistry.For(_ui);
        _approvals.Requested += OnApproval;
        _approvals.Decided += OnDecision;
        _ui.ExtensionUiRequestReceived += OnNativeRequest;
        _ui.ExtensionUiRequestClosed += OnNativeRequestClosed;
        session.Chat.Event += OnSessionEvent;
        if (session.Chat is NativeCSharpChatSession nativeChat)
        {
            nativeChat.BackgroundCommandsChanged += OnBackgroundCommandsChanged;
            AttachImageHooks();
            var persistedJobs = nativeChat.ListSubagentJobs();
            if (persistedJobs.Count > 0)
                _projection.SeedAgents(persistedJobs);
        }
        foreach (var status in project.Extensions.List())
            if (status.Phase == Fufucode.Core.Extensions.ExtensionPhase.Failed)
                _events.Writer.TryWrite(new TuiEvent.Message("extension:" + status.Id, "info", $"扩展 {status.Id}：{status.Error}"));
        if (session.Coordinator.Snapshot.LastResult == TaskResult.Interrupted)
            _events.Writer.TryWrite(new TuiEvent.Status("上次运行已中断", false));
        project.Retain();
        project.AttachSession(session, OnExternalBrowserCollect);
    }

    public string Project => _session.Project.Path;
    public string Id => _session.Session.Id;
    public AppSettingsStore AppSettings => _project.Manager.Settings;
    public string? Model => _session.Chat.CurrentModel;
    public string? CurrentPlanSnippet => (_session.Chat as NativeCSharpChatSession)?.CurrentPlanSnippet;
    public string ExecutionMode => (_session.Chat as IExecutionModeSession)?.ExecutionMode ?? "unknown";
    public string? ThinkingLevel => (_session.Chat as NativeCSharpChatSession)?.ThinkingLevel;
    public long? ContextWindow => _statusContextWindow > 0 ? _statusContextWindow : null;
    public long? ContextTokens => _statusContextTokens >= 0 ? _statusContextTokens : null;
    public string RuntimeLabel => "FUMO";
    public int QueuedCount => _session.Chat.QueuedCount;
    public string? UsageSummary
    {
        get
        {
            var usage = _session.Coordinator.GetUsage().Session;
            if (usage.AssistantMessageCount == 0) return null;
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

    public static async Task<FumoTuiSession> OpenAsync(string project, string? dataRoot, string? sessionId,
        bool resumeLatest, CancellationToken ct, string? checkpointsMode = null)
    {
        ct.ThrowIfCancellationRequested();
        if (sessionId is not null && resumeLatest)
            throw new ArgumentException("--session 与 --continue 不能同时使用。");
        project = AppDataLayout.NormalizeProjectPath(project);
        var host = new FumoProjectRuntime(new AppDataLayout(dataRoot), checkpointsMode);
        try
        {
            var selected = SelectSession(host.Manager, project, sessionId, resumeLatest,
                allowOtherProjects: false);
            var targetProject = selected is null
                ? project
                : host.Manager.Metadata.GetProject(selected.ProjectId).Path;
            var trust = host.Manager.GetProjectTrustStatus(targetProject);
            if (trust.RequiresDecision) throw new ProjectTrustDecisionRequiredException(trust);
            var reusedEmpty = false;
            if (selected is null && sessionId is null && !resumeLatest)
            {
                selected = FindReusableEmptySession(host.Manager, targetProject);
                reusedEmpty = selected is not null;
            }
            await host.StartAsync(targetProject, ct);
            return await OpenSelectedAsync(host, targetProject, selected, ct, reusedEmpty);
        }
        finally { await host.ReleaseAsync(); }
    }

    private static SessionRecord? FindReusableEmptySession(PersistentSessionManager manager, string project)
    {
        var owner = manager.Metadata.TryGetProject(project);
        if (owner is null) return null;
        var archivedProjects = ProjectArchive.LoadSet(manager.Metadata);
        var fumoDir = Path.Combine(manager.Layout.ProjectSessionsDirectory(owner.Id), "fumo");
        foreach (var record in manager.Metadata.ListSessions(owner.Id))
        {
            if (record.Backend != BackendId.NativeCSharp) continue;
            if (!string.IsNullOrWhiteSpace(record.Name)) continue;
            if (SessionArchive.IsArchived(manager.Metadata, record, archivedProjects)) continue;
            if (!IsKnownEmptySession(manager.Layout, manager.Metadata, record)) continue;
            if (SessionTurnLock.IsBusy(fumoDir, record.Id, out _)) continue;
            return record;
        }
        return null;
    }

    private static bool IsKnownEmptySession(AppDataLayout layout, DesktopMetadataStore metadata, SessionRecord record)
    {
        if (SessionPresence.IsEstablished(metadata, record)) return false;
        var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        if (!File.Exists(path)) return string.IsNullOrWhiteSpace(record.FilePath);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = PersistentSessionManager.ParseNativeMessages(stream);
            return parsed is not null && parsed.Messages.Count == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<FumoTuiSession> OpenSelectedAsync(FumoProjectRuntime host, string project, SessionRecord? selected,
        CancellationToken ct, bool reusedEmpty = false)
    {
        var hadMessages = selected is not null && CheckPersistedHistory(host.Manager.Layout, selected);
        ct.ThrowIfCancellationRequested();
        var opened = selected is null
            ? await host.Manager.CreateAsync(project, backend: BackendId.NativeCSharp, cancellationToken: ct)
            : await host.Manager.ResumeAsync(selected.Id, ct);
        return await AttachAsync(host, opened, selected is null, hadMessages, ct,
            configure: reusedEmpty ? () => SyncReusedEmptyDefaultsAsync(host.Manager.Settings.Current, opened, ct) : null);
    }

    private static async Task SyncReusedEmptyDefaultsAsync(AppSettings settings, PersistentSession opened, CancellationToken ct)
    {
        var desiredModel = string.IsNullOrWhiteSpace(settings.Endpoint?.ModelId)
            ? settings.SelectedModel
            : settings.Endpoint.ModelId;
        var desiredThinking = string.IsNullOrWhiteSpace(settings.ThinkingLevel)
            ? "off"
            : FuiThinkingLevels.Normalize(settings.ThinkingLevel);
        var changed = false;
        if (!string.IsNullOrWhiteSpace(desiredModel) &&
            !string.Equals(opened.Chat.CurrentModel, desiredModel, StringComparison.Ordinal))
        {
            RequireSuccess(await opened.Coordinator.SetModelAsync("fumo", desiredModel, ct));
            changed = true;
        }
        var currentThinking = (opened.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? "off";
        if (!string.Equals(currentThinking, desiredThinking, StringComparison.OrdinalIgnoreCase))
        {
            var response = await opened.Coordinator.SetThinkingLevelAsync(desiredThinking, ct);
            if (response.Success) changed = true;
        }
        if (changed && opened.Chat is IExecutionModeSession modes)
            await modes.SetExecutionModeAsync(modes.ExecutionMode, ct);
    }

    internal static async Task<FumoTuiSession> AttachAsync(FumoProjectRuntime host, PersistentSession opened, bool isNew, bool hadMessages, CancellationToken ct,
        Func<Task>? configure = null)
    {
        try
        {
            // PersistentSession owns the chat and lease; the separate native coordinator also owns a model catalogue.
            opened.Disposables.Add(opened.Coordinator);
            if (!isNew && hadMessages && (!File.Exists(opened.Session.FilePath) || opened.History.Entries.Count == 0))
                throw new InvalidDataException("FUMO 未能恢复已有历史；未打开替代会话。");
            if (!File.Exists(opened.Session.FilePath) && opened.Chat is IExecutionModeSession modes)
            {
                // FUI 默认开启完全访问权限并立即落盘，确保新建空会话同样可恢复且沿用完整权限。
                await modes.SetExecutionModeAsync(FuiPermissionModes.FullAccess, ct);
                if (!File.Exists(opened.Session.FilePath)) throw new IOException("未能保存新的 FUMO 会话。");
            }
            if (configure is not null) await configure();
            ct.ThrowIfCancellationRequested();
            return new FumoTuiSession(opened, host);
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
        }
    }

    private static SessionRecord? SelectSession(PersistentSessionManager manager, string project,
        string? id, bool resumeLatest, bool allowOtherProjects = false)
    {
        if (id is null && !resumeLatest) return null;
        var owner = manager.Metadata.TryGetProject(project);
        if (id is not null)
        {
            var record = manager.Metadata.TryGetSession(id);
            if (record is null && owner is not null)
            {
                var localMatches = manager.Metadata.ListSessions(owner.Id)
                    .Where(candidate => candidate.Backend == BackendId.NativeCSharp &&
                                        candidate.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (localMatches.Length == 1) record = localMatches[0];
                else if (localMatches.Length > 1)
                    throw new InvalidOperationException($"会话前缀“{id}”匹配当前项目的多条会话，请使用更长前缀或完整 ID。");
            }
            if (record is null && allowOtherProjects)
            {
                var globalMatches = manager.Metadata.ListAllSessions()
                    .Where(candidate => candidate.Backend == BackendId.NativeCSharp &&
                                        candidate.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (globalMatches.Length == 1) record = globalMatches[0];
                else if (globalMatches.Length > 1)
                    throw new InvalidOperationException($"会话前缀“{id}”匹配多条会话，请使用更长前缀或完整 ID。");
            }
            record ??= manager.Metadata.GetSession(id);
            if (!allowOtherProjects && owner?.Id != record.ProjectId)
                throw new InvalidOperationException("所选会话不属于当前项目。");
            if (record.Backend != BackendId.NativeCSharp)
                throw new InvalidOperationException("所选会话不是 FUMO 会话。");
            var recordProject = manager.Metadata.GetProject(record.ProjectId);
            if (!Directory.Exists(recordProject.Path))
                throw new DirectoryNotFoundException($"会话所属项目目录已不存在：{recordProject.Path}");
            return record;
        }
        // ListSessions is ordered by last_opened_utc. Skip known-empty ghost sessions so --continue
        // lands on a real conversation, while never hiding corrupt or missing persisted files.
        var archivedProjects = ProjectArchive.LoadSet(manager.Metadata);
        if (owner is not null)
        {
            var candidates = manager.Metadata.ListSessions(owner.Id)
                .Where(record => record.Backend == BackendId.NativeCSharp &&
                                 !SessionArchive.IsArchived(manager.Metadata, record, archivedProjects))
                .ToArray();
            var nonEmpty = candidates.FirstOrDefault(record =>
                !IsKnownEmptySession(manager.Layout, manager.Metadata, record));
            if (nonEmpty is not null) return nonEmpty;
            var fallback = candidates.FirstOrDefault();
            if (fallback is not null) return fallback;
        }
        throw new InvalidOperationException("当前项目没有可继续的 FUMO 会话。");
    }

    private static bool CheckPersistedHistory(AppDataLayout layout, SessionRecord record)
    {
        // Core's recovery UI may quarantine corrupt files and reopen empty; an explicit terminal resume must
        // not mutate an unreadable transcript or claim that an empty replacement is the previous conversation.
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
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var parsed = PersistentSessionManager.ParseNativeMessages(stream) ?? throw new InvalidDataException("FUMO 会话历史不可读。");
        return parsed.Messages.Count != 0;
    }

    public Task SendAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (_lifecycle)
        {
            EnsureIdleForPrompt(ct);
            return SubmitPrompt(() => _session.Chat.SendAsync(text, ct));
        }
    }

    public Task SteerAsync(string text, CancellationToken ct) => SubmitBusyPromptAsync(steer: true, text, ct);

    public Task QueueAsync(string text, CancellationToken ct) => SubmitBusyPromptAsync(steer: false, text, ct);

    public Task<FuiDequeuedPrompt?> DequeueLastAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_session.Chat is not NativeCSharpChatSession native ||
                !native.TryDequeueLast(out var text, out var wasSteering, out var storedImages))
                return Task.FromResult<FuiDequeuedPrompt?>(null);
            List<ChatImage>? images = null;
            if (storedImages is { Count: > 0 })
            {
                images = new(storedImages.Count);
                foreach (var img in storedImages)
                {
                    var data = SessionImageStore.Resolve(img);
                    if (!string.IsNullOrEmpty(data)) images.Add(new(data, img.MimeType));
                }
            }
            return Task.FromResult<FuiDequeuedPrompt?>(new(text, wasSteering, images));
        }
    }

    public void AddContextNote(string note)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_session.Chat is NativeCSharpChatSession native) native.AddUserContextNote(note);
        }
    }

    public IReadOnlyList<NativeSubagentJobSnapshot> ListSubagentJobs()
    {
        lock (_lifecycle)
        {
            if (_closing) return [];
            return (_session.Chat as NativeCSharpChatSession)?.ListSubagentJobs() ?? [];
        }
    }

    public Task<NativeSubagentControlResult> StopSubagentAsync(string jobId, CancellationToken ct)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_session.Chat is not NativeCSharpChatSession native)
                return Task.FromResult(new NativeSubagentControlResult(false, "当前会话不支持子代理控制。", jobId));
            return native.StopSubagentAsync(jobId, ct);
        }
    }

    public Task<NativeSubagentControlResult> ResumeSubagentAsync(string jobId, string? prompt, CancellationToken ct)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_session.Chat is not NativeCSharpChatSession native)
                return Task.FromResult(new NativeSubagentControlResult(false, "当前会话不支持子代理控制。", jobId));
            return native.ResumeSubagentAsync(jobId, prompt, background: true, ct);
        }
    }

    private void OnExternalBrowserCollect(string formattedText, int imageCount, string title)
    {
        lock (_lifecycle)
        {
            if (_closing) return;
            if (_session.Chat is NativeCSharpChatSession native)
                native.AddUserContextNote(formattedText);
            _events.Writer.TryWrite(new TuiEvent.Status(
                imageCount > 0
                    ? $"已注入浏览器上下文：{title}（含 {imageCount} 张截图）"
                    : $"已注入浏览器上下文：{title}",
                false));
        }
    }

    private async Task SubmitBusyPromptAsync(bool steer, string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        Task submitted;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (_session.Chat is not NativeCSharpChatSession native)
                throw new InvalidOperationException("FUMO 未提供原生排队和插话入口。");
            if (!_workerPending || !_settling.IsCompleted ||
                native.Activity is not (SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying))
                throw new InvalidOperationException("仅能向运行中的会话插话或排队。");
            submitted = steer ? native.SteerAsync(text, ct) : native.SendAsync(text, ct);
        }
        await submitted;
    }

    // Both checks and native submission run under _lifecycle; the worker otherwise treats a late prompt as a follow-up.
    private void EnsureIdleForPrompt(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_closing, this);
        if (_session.Coordinator.IsInIdleMaintenance) throw new InvalidOperationException("会话正在进行工作台操作。");
        ct.ThrowIfCancellationRequested();
        if (_workerPending || _session.Chat.Activity != SessionActivity.Idle || _session.Chat.QueuedCount != 0)
            throw new InvalidOperationException("会话仍在运行；请使用 /queue 排队或 /steer 插话。");
    }

    public void PollExternalChanges()
    {
        if (_closing || _workerPending) return;
        var now = Environment.TickCount64;
        if (now - _lastExternalSyncTicks < 1000) return;
        _lastExternalSyncTicks = now;
        if (_session.Chat.Activity != SessionActivity.Idle) return;
        try
        {
            if (_session.TryRefreshFromExternalDisk(out var historyChanged, out var metadataChanged))
            {
                if (historyChanged || metadataChanged)
                {
                    var projected = FumoEventProjection.ReadHistoryWithSources(_session);
                    _events.Writer.TryWrite(new TuiEvent.HistorySynced(
                        projected.Lines, projected.Sources, _session.Session.Name));
                }
            }
        }
        catch { }
    }

    public string? LoadPersistedDraft()
    {
        try { return _project.Manager.Metadata.GetDraft(Id); }
        catch { return null; }
    }

    public void SavePersistedDraft(string text)
    {
        try { _project.Manager.Metadata.SetDraft(Id, text ?? ""); }
        catch { }
    }

    public bool CanAutoTitle()
    {
        try
        {
            var pres = SessionPresentation.Load(_project.Manager.Metadata, Id);
            return !pres.NameUserSet && !pres.NameAutoAttempted;
        }
        catch { return true; }
    }

    public bool IsNameUserSet
    {
        get
        {
            try { return SessionPresentation.Load(_project.Manager.Metadata, Id).NameUserSet; }
            catch { return false; }
        }
    }

    public void MarkAutoTitleAttempted()
    {
        try
        {
            var metadata = _project.Manager.Metadata;
            var pres = SessionPresentation.Load(metadata, Id);
            if (!pres.NameAutoAttempted)
                SessionPresentation.Save(metadata, Id, pres with { NameAutoAttempted = true });
        }
        catch { }
    }

    private Task SubmitPrompt(Func<Task> submit, IReadOnlyList<TuiImage>? images = null)
    {
        _workerPending = true;
        _turnRevision++;
        _projection.ExpectUserImages(images);
        try
        {
            // Keep Desktop App & FUI unified session presence and ordering in sync immediately.
            try
            {
                SessionPresence.MarkEstablished(_project.Manager.Metadata, Id);
                _project.Manager.Metadata.TouchSession(Id);
            }
            catch { }
            return submit();
        }
        catch { _workerPending = false; _projection.ExpectUserImages(null); throw; }
    }

    public Task StopAsync(CancellationToken ct)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _turnRevision++;
            return (_settling.IsCompleted ? StopTurnAsync() : _settling).WaitAsync(ct);
        }
    }

    private async Task StopTurnAsync()
    {
        await _session.Coordinator.StopAsync(CancellationToken.None);
        Task settled;
        lock (_lifecycle)
        {
            settled = _settling;
            // Stop can clear a follow-up after the previous TurnSettled and before native promotion.
            // No new worker started in that case, so there is no second terminal event to wait for.
            if (settled.IsCompleted && _workerPending && _session.Chat.Activity == SessionActivity.Idle)
            {
                _workerPending = false;
                _events.Writer.TryWrite(new TuiEvent.Status("已取消排队", false));
            }
        }
        await settled;
    }

    public Task RespondAsync(string id, bool allow, CancellationToken ct) =>
        DecideAsync(id, () => _approvals.DecideAsync(id, allow, "FUI", ct), ct);

    // Grants an outside command start directory for the rest of this session (only offered when AllowSession).
    public Task RespondForSessionAsync(string id, CancellationToken ct) =>
        DecideAsync(id, () => _approvals.DecideForSessionAsync(id, "FUI", ct), ct);

    private async Task DecideAsync(string id, Func<Task<SharedApprovalResolution>> decide, CancellationToken ct)
    {
        Task<SharedApprovalResolution> decision;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (!_visibleApprovals.Contains(id)) throw new InvalidOperationException("审批不存在或已失效。");
            var request = _ui.PendingExtensionUiRequests.FirstOrDefault(r => r.Method == "confirm" &&
                string.Equals($"{r.Generation:N}:{r.Id}", id, StringComparison.Ordinal));
            if (request is null || DateTimeOffset.UtcNow >= request.ReceivedAt + request.Timeout)
                throw new InvalidOperationException("审批不存在或已失效。");
            decision = decide();
        }
        var result = await decision;
        if (!result.Accepted) throw new InvalidOperationException(result.Message ?? "审批已失效。");
    }

    private void OnApproval(SharedApprovalRequest request)
    {
        // The gate exposes only confirms. Never synthesize values for select/input/unknown requests.
        // Summary can be just a title: show the actual redacted request, not a blind yes/no prompt.
        using var data = JsonDocument.Parse(request.ArgsJson);
        var payload = data.RootElement;
        var text = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString() : null;
        lock (_lifecycle)
            if (!_closing && _workerPending && _session.Chat.Activity != SessionActivity.Cancelling &&
                _visibleApprovals.Add(request.ApprovalId))
                _events.Writer.TryWrite(new TuiEvent.Approval(request.ApprovalId,
                    string.IsNullOrWhiteSpace(text) ? $"{request.ToolName}\n{request.ArgsJson}" : text,
                    request.AllowSession));
    }

    private void OnDecision(SharedApprovalResolution decision)
    {
        lock (_lifecycle)
            if (_visibleApprovals.Remove(decision.ApprovalId))
                _events.Writer.TryWrite(new TuiEvent.ApprovalClosed(decision.ApprovalId));
    }

    private void OnBackgroundCommandsChanged(
        IReadOnlyList<NativeCSharpChatSession.BackgroundCommandInfo> commands, string? notice)
    {
        var projected = commands.Select(item => new FuiBackgroundCommand(item.Id, item.Command, item.StartedAt)).ToArray();
        _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(projected, notice));
    }

    private void OnSessionEvent(object? sender, SessionEvent ev)
    {
        if (ev is SessionEvent.TurnSettled or SessionEvent.ActivityChanged or SessionEvent.QueueChanged)
        {
            lock (_lifecycle)
            {
                if (ev is SessionEvent.ActivityChanged { Activity: SessionActivity.Running } or SessionEvent.QueueChanged { QueuedCount: > 0 })
                    _workerPending = true;
                if (ev is SessionEvent.TurnSettled or SessionEvent.ActivityChanged { Activity: SessionActivity.Cancelling })
                    CloseApprovals();
                if (ev is SessionEvent.TurnSettled && _session.Chat.QueuedCount == 0)
                {
                    _settling = PublishIdleAsync(sender, ev);
                    return;
                }
                _projection.OnEvent(sender, ev);
                return;
            }
        }
        _projection.OnEvent(sender, ev);
    }

    private async Task PublishIdleAsync(object? sender, SessionEvent settled)
    {
        // TurnSettled runs inside the worker. Until it releases ownership a normal send would
        // silently become a follow-up and lose its caller's cancellation token.
        while (_session.Chat.Activity != SessionActivity.Idle) await Task.Delay(1);
        lock (_lifecycle)
        {
            _settling = Task.CompletedTask;
            _workerPending = false;
            _projection.OnEvent(sender, settled);
        }
    }

    public async Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct)
    {
        ExtensionUiRequest? request;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (!_visibleDialogs.Remove(id, out request))
                throw new InvalidOperationException("交互请求不存在或已失效。");
        }
        await _ui.RespondToExtensionUiAsync(request, response, ct);
    }

    private void CloseApprovals()
    {
        foreach (var id in _visibleApprovals) _events.Writer.TryWrite(new TuiEvent.ApprovalClosed(id));
        _visibleApprovals.Clear();
        foreach (var id in _visibleDialogs.Keys) _events.Writer.TryWrite(new TuiEvent.DialogClosed(id));
        _visibleDialogs.Clear();
    }

    private void OnNativeRequest(ExtensionUiRequest request)
    {
        if (request.Method == "confirm") return;
        if (request.Method is "ask_user" or "select" or "input" or "editor")
        {
            var id = $"{request.Generation:N}:{request.Id}";
            var payload = request.Payload;
            string? Field(string name) =>
                payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                    ? prop.GetString() : null;
            string[]? Options() =>
                payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("options", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray()
                    : null;

            var title = Field("title") ?? request.Method switch
            {
                "ask_user" => "模型提问",
                "select" => "请选择一项",
                "input" => "请输入内容",
                "editor" => "编辑内容",
                _ => $"交互请求（{request.Method}）"
            };
            var message = Field("message");
            var options = Options();
            var placeholder = Field("placeholder");
            var prefill = Field("prefill");
            var payloadJson = request.Method == "ask_user" ? payload.GetRawText() : null;
            lock (_lifecycle)
            {
                if (_closing) return;
                _visibleDialogs[id] = request;
            }
            _events.Writer.TryWrite(new TuiEvent.DialogRequest(id, request.Method, title, message, options, placeholder, prefill, payloadJson));
            return;
        }
        _ = DeclineUnsupportedAsync(request);
    }

    private void OnNativeRequestClosed(ExtensionUiRequest request)
    {
        var id = $"{request.Generation:N}:{request.Id}";
        bool removed;
        lock (_lifecycle) removed = _visibleDialogs.Remove(id);
        if (removed) _events.Writer.TryWrite(new TuiEvent.DialogClosed(id));
    }

    private async Task DeclineUnsupportedAsync(ExtensionUiRequest request)
    {
        string message;
        try
        {
            await _ui.RespondToExtensionUiAsync(request, PiExtensionUiResponse.Cancel());
            message = $"不支持的交互请求已取消：{request.Method}";
        }
        catch (Exception error) { message = $"无法应答交互请求 {request.Method}：{error.Message}"; }
        _events.Writer.TryWrite(new TuiEvent.Message("request:" + request.Id, "error", message));
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle) return new ValueTask(_shutdown ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        _closing = true;
        CloseApprovals();
        try
        {
            _workbenchLifetime.Cancel();
            await StopTurnAsync();
        }
        finally
        {
            await _operations.WaitAsync();
            try { await _session.DisposeAsync(); }
            finally
            {
                _session.Chat.Event -= OnSessionEvent;
                if (_session.Chat is NativeCSharpChatSession nativeChat)
                    nativeChat.BackgroundCommandsChanged -= OnBackgroundCommandsChanged;
                _ui.ExtensionUiRequestReceived -= OnNativeRequest;
                _ui.ExtensionUiRequestClosed -= OnNativeRequestClosed;
                _approvals.Requested -= OnApproval;
                _approvals.Decided -= OnDecision;
                _approvals.Dispose();
                _workbenchLifetime.Dispose();
                _events.Writer.TryComplete();
                _project.DetachSession(_session);
                try { await _project.ReleaseAsync(); }
                finally { _operations.Release(); }
            }
        }
    }
}
