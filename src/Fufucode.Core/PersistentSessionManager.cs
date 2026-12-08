using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Core;

/// <summary>在应用私有数据根下创建与重开 FUMO 会话。</summary>
public sealed partial class PersistentSessionManager
{
    private readonly AppDataLayout _layout;
    private readonly DesktopMetadataStore _metadata;
    private readonly AppSettingsStore _settings;
    private readonly ICredentialResolver _credentials;

    public PersistentSessionManager(AppDataLayout? layout = null, ICredentialResolver? credentialResolver = null)
    {
        _layout = layout ?? new AppDataLayout();
        _metadata = new DesktopMetadataStore(_layout);
        MigrateChatViews();
        _settings = new AppSettingsStore(_layout);
        _credentials = credentialResolver ?? new LocalMagpieCredentialResolver(_layout);
        // 索引与磁盘不一致时先收养再对外提供服务：否则侧栏里那些历史会话永远点不开，
        // 而文件其实完好。幂等、只扫描几个目录，构造期成本可忽略。
        Adopted = SessionAdoption.Reconcile(_layout, _metadata);
    }

    /// <summary>本次构造收养回索引的项目/会话数量（诊断与测试用）。</summary>
    public SessionAdoption.Result Adopted { get; }

    public AppDataLayout Layout => _layout;
    public DesktopMetadataStore Metadata => _metadata;
    public AppSettingsStore Settings => _settings;
    public ICredentialResolver Credentials => _credentials;

    /// <summary>组合根在打开 FUMO 会话时提供宿主与扩展绑定；扩展启停后下一次请求立即反映。</summary>
    public Func<ProjectRecord, SessionRecord, ChatKernelBinding> BindKernel { get; set; } =
        (project, _) => new(new("chat", project.Path));

    /// <summary>可选工作目录覆写（例如受管隔离工作树）；非空时第三方后端与原生会话均以此目录作为工作区。</summary>
    public Func<ProjectRecord, SessionRecord, string?>? ResolveWorkingDirectory { get; set; }

    /// <summary>
    /// 允许多个客户端（如 Desktop App 与 FUI）并发打开同一原生 FUMO 会话：
    /// 写入仍由 <see cref="SessionTurnLock"/> 按回合互斥，避免互相覆盖或闲置锁死。
    /// </summary>
    public bool AllowSharedNativeSessions { get; set; } = true;

    /// <summary>当前宿主标识（用于跨进程回合锁诊断，如 "app" / "fui" / "cli"）。</summary>
    public string ClientName { get; set; } = "fumo";

    /// <summary>打开会话前检查项目信任，从不替用户默默决定。</summary>
    public ProjectTrustStatus GetProjectTrustStatus(string projectPath) =>
        InspectTrust(SourceProject(projectPath));

    private ProjectRecord SourceProject(string path) => _metadata.GetOrCreateProject(new WorkspaceService(_layout.Root).Lookup(path)?.Identity.ProjectPath ?? path);

    /// <summary>保存用户的显式信任决定，下一次打开会话时生效。</summary>
    public ProjectTrustStatus SetProjectTrustDecision(string projectPath, ProjectTrustDecision decision)
    {
        if (!Enum.IsDefined(decision)) throw new ArgumentOutOfRangeException(nameof(decision));
        var project = SourceProject(projectPath);
        _metadata.SetPreference(TrustPreferenceKey(project), decision == ProjectTrustDecision.Trust ? "trust" : "deny");
        return InspectTrust(project);
    }

    private ProjectTrustStatus InspectTrust(ProjectRecord project)
    {
        project = SourceProject(project.Path);
        var saved = _metadata.GetPreference(TrustPreferenceKey(project));
        var decision = saved switch
        {
            "trust" => ProjectTrustDecision.Trust,
            "deny" => ProjectTrustDecision.DoNotTrust,
            null => (ProjectTrustDecision?)null,
            _ => throw new InvalidOperationException($"Invalid project trust decision for {project.Path}.")
        };
        var resources = ProjectTrustResources.Find(project.Path).ToArray();
        return new ProjectTrustStatus(project.Path, decision, resources);
    }

    private static string TrustPreferenceKey(ProjectRecord project) => "project-trust:" + project.Id;

    private ProjectTrustStatus RequireTrustDecision(ProjectRecord project)
    {
        var status = InspectTrust(project);
        if (status.RequiresDecision) throw new ProjectTrustDecisionRequiredException(status);
        return status;
    }

    public async Task<PersistentSession> CreateAsync(string projectPath, string? name = null,
        CancellationToken cancellationToken = default)
    {
        var project = _metadata.GetOrCreateProject(projectPath);
        RequireTrustDecision(project);
        var session = _metadata.CreateSession(project, name, BackendId.NativeCSharp);
        return await OpenAsync(project, session, cancellationToken);
    }

    public async Task<PersistentSession> ResumeAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        Diagnostics.StartupProbe.Mark("resume.begin", sessionId);
        var session = _metadata.GetSession(sessionId);
        var project = _metadata.GetProject(session.ProjectId);
        if (!Directory.Exists(project.Path)) throw new DirectoryNotFoundException(project.Path);
        Diagnostics.StartupProbe.Mark("resume.before-trust", project.Path);
        var trust = RequireTrustDecision(project);
        Diagnostics.StartupProbe.Mark("resume.after-trust", trust.Decision?.ToString() ?? "no-decision");
        return await OpenAsync(project, session, cancellationToken);
    }

    /// <summary>在某条记录处分叉：复制事件前缀并以同一检查点建立隔离工作区。父会话保留。</summary>
    public async Task<SessionForkResult> ForkAsync(PersistentSession session, string entryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        if (session.Coordinator.Snapshot.Activity != ActivityState.Idle)
            throw new InvalidOperationException("Cannot fork while a run is active.");
        return await ForkNativeAsync(session, entryId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// FUMO 分叉复制不可变的事件前缀，并以同一检查点创建隔离的工作区。
    /// </summary>
    private async Task<SessionForkResult> ForkNativeAsync(PersistentSession session, string entryId, CancellationToken ct,
        ProjectRecord? destination = null)
    {
        if (session.Chat is not NativeCSharpChatSession { WorkspaceTimeline: { } timeline } chat)
            throw new NotSupportedException("此会话没有工作区历史。");
        if (timeline.TryGetHistory() is not { } shadow)
            throw new NotSupportedException("当前工作区未启用检查点，无法分叉工作区：" + timeline.UnavailableReason);
        var events = chat.KernelEvents.Read();
        var messages = ContextRenderer.Transcript(events);
        var index = NativeEntries.ResolveIndex(messages, entryId);
        var at = long.TryParse(entryId.AsSpan().StartsWith("event:") ? entryId.AsSpan(6) : default, out long sequence)
            ? events.FirstOrDefault(e => e.Sequence == sequence)
            : index < 0 ? null : events.FirstOrDefault(e => e.Message?.EntryId == messages[index].EntryId);
        if (at is null) throw new ArgumentOutOfRangeException(nameof(entryId), "没有对应的分叉事件。");
        if (at.Checkpoint is not { } checkpoint) throw new InvalidOperationException("此事件没有工作区检查点，不能只分叉对话。");
        IWorkspaceView? view = null;
        bool registered = false;
        try
        {
            if (destination is null)
            {
                var source = SourceProject(session.Project.Path);
                view = await shadow.Workspaces.ForkAsync(new(session.Project.Path,source.Path,source.Id,GitDirectory:shadow.Repository,
                    Trusted:()=>GetProjectTrustStatus(source.Path).Decision == ProjectTrustDecision.Trust),checkpoint,ct).ConfigureAwait(false);
                destination = _metadata.GetOrCreateProject(view.Root);
                _metadata.BindChatView(destination.Id,view.Root,source.Id);
            }
            else if(shadow.Workspaces.Lookup(destination.Path)?.Identity.ProjectId is { } originId) _metadata.BindChatView(destination.Id,destination.Path,originId);
            var childHistory = new ShadowGitHistory(destination.Path, _layout.Root);
            await childHistory.SeedForkAsync(shadow, checkpoint, ct).ConfigureAwait(false);
            var child = _metadata.CreateForkSession(destination, session.Session.Id, entryId);
            registered = true;
            var file = NativeSessionFactory.SessionFilePath(_layout, destination.Id, child.Id);
            var log = new KernelEventLog(); log.Bind(file);
            foreach (var e in events.TakeWhile(e => e.Sequence <= at.Sequence)) log.Append(e);
            log.Append(new("fork", Detail: $"{session.Session.Id}:{at.Sequence}") { Checkpoint = checkpoint });
            _metadata.UpdateSessionFile(child.Id, file);
            var opened = await ResumeAsync(child.Id, ct).ConfigureAwait(false);
            // 子会话拥有持久工作区，不随窗口关闭而移除。
            return new(opened, session.Session.Id, session.Session.FilePath, true, entryId);
        }
        catch
        {
            // 创建了会话索引后应保留可恢复的工作区；从不移除用户指定的目标目录。
            if (view is not null && !registered) await view.DisposeAsync();
            throw;
        }
    }

    /// <summary>把完整的已持久化分支分叉到另一个项目。</summary>
    public async Task<SessionForkResult> ForkIntoProjectAsync(PersistentSession parent, string projectPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent.Coordinator.Snapshot.Activity != ActivityState.Idle)
            throw new InvalidOperationException("Cannot fork while a run is active.");
        await parent.RefreshHistoryAsync(cancellationToken);
        var source = parent.Session.FilePath;
        var owned = _metadata.GetSession(parent.Session.Id);
        if (source is null || !File.Exists(source) || owned.FilePath != source ||
            !AppDataLayout.IsUnderDirectory(source, _layout.ProjectSessionsDirectory(owned.ProjectId)))
            throw new InvalidOperationException("The source session has no owned persisted conversation.");
        var project = _metadata.GetOrCreateProject(projectPath);
        if (project.Id == owned.ProjectId)
            throw new InvalidOperationException("An independent project fork requires a different working directory.");
        if(new WorkspaceService(_layout.Root).Lookup(projectPath)?.Identity.ProjectId is {} sourceId) _metadata.BindChatView(project.Id,project.Path,sourceId);
        RequireTrustDecision(project);
        var leaf = parent.History.Cursor ?? throw new InvalidOperationException("The source branch is empty.");
        return await ForkNativeAsync(parent, leaf, cancellationToken, project).ConfigureAwait(false);
    }

    private async Task<PersistentSession> OpenAsync(ProjectRecord project, SessionRecord session,
        CancellationToken cancellationToken)
    {
        var sessionDirectory = Path.Combine(_layout.ProjectSessionsDirectory(project.Id), "fumo");
        Directory.CreateDirectory(sessionDirectory);
        Diagnostics.StartupProbe.Mark("open.session-dir", sessionDirectory);
        if (session.FilePath is { } previous && !AppDataLayout.IsUnderDirectory(previous, sessionDirectory))
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var relocatedCanonical = Path.Combine(sessionDirectory, session.Id + ".jsonl");
            var sameLayoutLocation =
                string.Equals(Path.GetFileName(previous), session.Id + ".jsonl", comparison) &&
                string.Equals(Path.GetFileName(Path.GetDirectoryName(previous)), Path.GetFileName(sessionDirectory), comparison) &&
                File.Exists(relocatedCanonical);
            if (!sameLayoutLocation)
                throw new InvalidOperationException("Stored session path is outside its project directory.");
        }
        Diagnostics.StartupProbe.Mark("open.lease.begin", session.Id);
        var lease = AllowSharedNativeSessions
            ? SessionLease.Shared(sessionDirectory, session.Id)
            : SessionLease.Acquire(sessionDirectory, session.Id);
        Diagnostics.StartupProbe.Mark("open.lease.end", "lease acquired");
        return await OpenNativeAsync(project, session, sessionDirectory, lease, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>后台探测端点是否支持图片输入；失败保持默认“支持”，不阻塞会话打开。</summary>
    private static async Task ProbeImageSupportAsync(NativeCSharpChatSession chat, CompatibleEndpoint endpoint,
        string? apiKey, string modelId)
    {
        try
        {
            var probed = await ModelCapabilityProbe.SupportsImageInputAsync(endpoint.BaseUrl, apiKey, modelId, api: endpoint.Api)
                .ConfigureAwait(false);
            if (probed is { } known) chat.SetSupportsImages(known);
        }
        catch
        {
            // 探测失败不影响会话；保留默认值。
        }
        finally
        {
            Diagnostics.StartupProbe.Mark("native.image-probe.end", "background probe finished");
        }
    }

    private async Task<PersistentSession> OpenNativeAsync(ProjectRecord project, SessionRecord session,
        string sessionDirectory, SessionLease lease, CancellationToken cancellationToken)
    {
        var diagnosticLog = new DiagnosticLog(_layout);
        try
        {
            Diagnostics.StartupProbe.Mark("native.open.begin", "OpenNativeAsync");
            var file = NativeSessionFactory.SessionFilePath(_layout, project.Id, session.Id);
            if (!File.Exists(file) && session.FilePath is { } old && File.Exists(old) && old.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("此会话使用旧 FUMO 快照格式，不能作为事件日志恢复。原文件未修改。");
            // 目录自带项目路径标记：索引丢行时收养才有依据。
            SessionAdoption.WriteMarker(_layout, project.Id, project.Path);
            // 启动时 settings.json 可能被扫描器/备份短暂占用，当时读到的是默认值；
            // 打开会话时再读一次，避免一次读取失败就永久变成“未配置模型端点”。
            if (_settings.LastLoadError is not null && _settings.ReloadIfFailed())
                Diagnostics.StartupProbe.Mark("native.settings.reloaded", "settings.json readable again");
            var endpoint = _settings.Current.Endpoint;
            Diagnostics.StartupProbe.Mark("native.credentials.begin", "resolve api key");
            var apiKey = endpoint is null
                ? null
                : await _credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, cancellationToken)
                    .ConfigureAwait(false);
            Diagnostics.StartupProbe.Mark("native.credentials.end", apiKey is null ? "no key" : "key resolved");

            var resolvedModel = endpoint is null
                ? null
                : string.IsNullOrWhiteSpace(endpoint.ModelId) ? _settings.Current.SelectedModel : endpoint.ModelId;
            // 图片能力探测是可选能力，不是打开会话的前置条件：本地网关未就绪时会白等 2 秒。
            // 先按“支持图片”创建会话，探测在后台完成后再更新能力位。
            var binding = BindKernel(project, session);
            var chat = (NativeCSharpChatSession)NativeSessionFactory.Create(
                _settings, session.Id, binding.Host.Workspace, persistFilePath: file, apiKey: apiKey,
                extensionPrompt: binding.Prompt, extensionTools: binding.Tools, host: binding.Host);
            if (AllowSharedNativeSessions)
                chat.ConfigureSharedTurnLock(sessionDirectory, ClientName);
            if (endpoint is not null && !string.IsNullOrWhiteSpace(resolvedModel))
            {
                Diagnostics.StartupProbe.Mark("native.image-probe.begin", resolvedModel);
                _ = ProbeImageSupportAsync(chat, endpoint, apiKey, resolvedModel);
            }
            Diagnostics.StartupProbe.Mark("native.factory.end", "NativeSessionFactory.Create returned");
            var coordinator = new NativeSessionCoordinator(chat, settings: _settings, endpointApiKey: apiKey, credentials: _credentials);
            await coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
            Diagnostics.StartupProbe.Mark("native.coordinator.start", "native coordinator started");
            _metadata.BindBackendSession(session.Id, session.Id);
            session = session with { BackendSessionId = session.Id };
            _metadata.UpdateSessionFile(session.Id, file);
            _metadata.SetSessionActive(session.Id, false);

            var history = new SessionHistory();
            var interrupted = session.WasActive;
            Diagnostics.StartupProbe.Mark("native.history.begin", File.Exists(file) ? "loading saved history" : "no saved history");
            if (File.Exists(file))
            {
                var saved = LoadNativeMessages(file);
                if (saved is not null)
                {
                    if (saved.Messages.Count > 0)
                    {
                        history.ApplyEntries(NativeEntries.Build(saved.Messages, stableIds: true), leaf: NativeEntries.Leaf(saved.Messages, stableIds: true), replace: true);
                        interrupted |= saved.Messages[^1].Role == PureAgentRole.User;
                        if (interrupted) chat.MarkInterrupted();
                    }
                }
                chat.SyncDiskWatermark();
            }

            coordinator.RestoreHistory(history, interrupted);

            // 新会话的文件可能尚未写入；仍把预定路径暴露给调用方（恢复/删除/诊断都依赖它）。
            var opened = new PersistentSession(session with { FilePath = file }, project, coordinator, history,
                _metadata, lease, file, chat, diagnosticLog);
            return opened;
        }
        catch
        {
            await diagnosticLog.DisposeAsync().ConfigureAwait(false);
            lease.Dispose();
            throw;
        }
    }

    /// <summary>已解析的 FUMO 会话文件（外部宿主复用同一格式与损坏隔离语义）。</summary>
    public sealed record NativeSessionFile(List<PureAgentMessage> Messages, string? ModelId,
        string? ThinkingLevel, string? ExecutionMode);

    public static NativeSessionFile? LoadNativeMessages(string file)
    {
        if (!File.Exists(file)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ParseNativeMessages(stream);
    }

    public static NativeSessionFile? ParseNativeMessages(Stream stream)
    {
        var events = KernelEventLog.Parse(stream);
        var selection = events.LastOrDefault(e => e.Selection is not null)?.Selection;
        return new(ContextRenderer.Transcript(events), selection?.Model, selection?.Thinking, selection?.Mode);
    }
}

/// <summary>Ready-to-use session. History is loaded before this object becomes available to callers.</summary>
public sealed class PersistentSession : IAsyncDisposable
{
    private readonly DesktopMetadataStore _metadata;
    private readonly SessionLease _lease;
    private readonly string _sessionFile;
    private readonly Fufucode.App.Abstractions.IChatSession _chat;
    private readonly DiagnosticLog _diagnosticLog;
    private bool _fileRecorded;
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    // 状态元数据只需保留最新的活跃/故障状态；读取端落后时丢弃旧值，内存有界。
    private const int MetadataChannelCapacity = 64;
    private readonly Channel<(bool Active, bool Faulted)> _metadataChanges =
        Channel.CreateBounded<(bool, bool)>(new BoundedChannelOptions(MetadataChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    private readonly Task _metadataWriter;
    private readonly object _metadataLock = new();
    private readonly object _enqueueLock = new();
    private bool _observedActive;
    private bool _recordedActive;
    private bool _disposed;
    private bool _relocated;

    internal PersistentSession(SessionRecord session, ProjectRecord project, ISessionCoordinator coordinator,
        SessionHistory history, DesktopMetadataStore metadata, SessionLease lease, string sessionFile,
        Fufucode.App.Abstractions.IChatSession chat, DiagnosticLog diagnosticLog)
    {
        Session = File.Exists(sessionFile) ? session with { FilePath = sessionFile } : session;
        Project = project;
        Coordinator = coordinator;
        History = history;
        _metadata = metadata;
        _lease = lease;
        _sessionFile = sessionFile;
        _chat = chat;
        _diagnosticLog = diagnosticLog;
        _fileRecorded = File.Exists(sessionFile);
        _metadataWriter = WriteMetadataAsync();
        Coordinator.SnapshotChanged += OnSnapshot;
    }

    public SessionRecord Session { get; private set; }

    internal void UpdateBackendSessionId(string backendSessionId)
    {
        Session = Session with { BackendSessionId = backendSessionId };
    }
    public ProjectRecord Project { get; }
    public ISessionCoordinator Coordinator { get; }
    public SessionHistory History { get; }
    public Fufucode.App.Abstractions.IChatSession Chat => _chat;
    public List<IAsyncDisposable> Disposables { get; } = new();

    internal DiagnosticLog Diagnostics => _diagnosticLog;
    public string DiagnosticFilePath => _diagnosticLog.FilePath;

    /// <summary>标记会话文件与索引已迁移至新项目：旧实例释放时不再回写旧路径或活跃位。</summary>
    internal void MarkRelocated()
    {
        lock (_metadataLock)
        {
            _relocated = true;
            _fileRecorded = true;
        }
        Coordinator.SnapshotChanged -= OnSnapshot;
    }

    public async Task RenameAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var response = await Coordinator.SetSessionNameAsync(name, cancellationToken);
        if (!response.Success) throw new RpcException($"Pi refused session name: {response.Error}");
        _metadata.SetSessionName(Session.Id, name);
        Session = Session with { Name = name };
        RecordFileIfCreated();
    }

    private void OnSnapshot(SessionSnapshot snapshot)
    {
        var active = snapshot.Activity is ActivityState.Running or ActivityState.Compacting or ActivityState.Retrying or ActivityState.Cancelling;
        lock (_enqueueLock)
        {
            if (active == _observedActive && snapshot.Connection != ConnectionState.Faulted) return;
            _observedActive = active;
            _metadataChanges.Writer.TryWrite((active, snapshot.Connection == ConnectionState.Faulted));
        }
    }

    private async Task WriteMetadataAsync()
    {
        await foreach (var (active, faulted) in _metadataChanges.Reader.ReadAllAsync())
        {
            // SQLite and filesystem checks run off the RPC event pump.
            lock (_metadataLock)
            {
                RecordFileIfCreated();
                // A crashed process may have emitted entries without agent_settled.
                if (faulted && _recordedActive) continue;
                if (active == _recordedActive) continue;
                _metadata.SetSessionActive(Session.Id, active);
                _recordedActive = active;
            }
        }
    }

    private void RecordFileIfCreated()
    {
        lock (_metadataLock)
        {
            if (_relocated || _fileRecorded || !File.Exists(_sessionFile)) return;
            _metadata.UpdateSessionFile(Session.Id, _sessionFile);
            Session = Session with { FilePath = _sessionFile };
            _fileRecorded = true;
        }
    }

    /// <summary>
    /// Shared App/FUI live sync: while idle, checks whether another client updated the native session file
    /// or session metadata (title) and refreshes <see cref="History"/> and <see cref="Session"/> in place.
    /// </summary>
    public bool TryRefreshFromExternalDisk(out bool historyChanged, out bool metadataChanged)
    {
        historyChanged = false;
        metadataChanged = false;
        if (_disposed || Session.Backend != BackendId.NativeCSharp) return false;
        if (_chat is not NativeCSharpChatSession native || _chat.Activity != Fufucode.App.Abstractions.SessionActivity.Idle)
            return false;

        if (native.TrySyncFromDiskIfNewer(out var updated) && updated is not null)
        {
            History.ApplyEntries(NativeEntries.Build(updated, stableIds: true),
                leaf: NativeEntries.Leaf(updated, stableIds: true), replace: true);
            Coordinator.RestoreHistory(History, updated.Count > 0 && updated[^1].Role == PureAgentRole.User);
            historyChanged = true;
        }

        try
        {
            var latest = _metadata.TryGetSession(Session.Id);
            if (latest is not null && !string.Equals(latest.Name, Session.Name, StringComparison.Ordinal))
            {
                Session = Session with { Name = latest.Name };
                metadataChanged = true;
            }
        }
        catch { }

        return historyChanged || metadataChanged;
    }

    public async Task RefreshHistoryAsync(CancellationToken cancellationToken = default)
    {
        await _historyGate.WaitAsync(cancellationToken);
        try
        {
            if (Coordinator.Snapshot.Activity != ActivityState.Idle)
                throw new InvalidOperationException("Cannot refresh persisted history during a run.");
            var result = await Coordinator.QueryEntriesAsync(null, cancellationToken);
            if (!result.Success || result.Data is not { ValueKind: JsonValueKind.Object } data)
                throw new RpcException($"get_entries failed: {result.Error}");
            History.ApplyEntriesResponse(data, replace: true);
            RecordFileIfCreated();
            Coordinator.RestoreHistory(History, Coordinator.Snapshot.LastResult == TaskResult.Interrupted);
        }
        finally { _historyGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Coordinator.SnapshotChanged -= OnSnapshot;
        try
        {
            foreach (var d in Disposables)
            {
                try { await d.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (_chat is IAsyncDisposable disposableChat) await disposableChat.DisposeAsync();
            _metadataChanges.Writer.TryComplete();
            await _metadataWriter;
            RecordFileIfCreated();
        }
        finally
        {
            await _diagnosticLog.DisposeAsync();
            _historyGate.Dispose();
            _lease.Dispose();
        }
    }
}

/// <summary>分叉结果。</summary>
public sealed record SessionForkResult(PersistentSession Session, string ParentSessionId, string? ParentFilePath,
    bool ParentFileUnchanged, string ForkEntryId);
