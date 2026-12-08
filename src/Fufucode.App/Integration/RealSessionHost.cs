using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.App.Integration;

/// <summary>
/// 桌面端会话宿主代理（H3）：全部会话生命周期（创建、订阅、切换、分叉、移动、重命名、安全重启）
/// 统一经 <see cref="RemoteSession"/> 走 <c>FumoHost</c>；每个窗口拥有独立 <c>ClientId</c>
/// 以支持 §8 第 7 条审批路由（只问发起窗口，断线后广播，先答者生效）。
/// 关窗退订不中断宿主里的运行中回合（是否停止由退出策略决定）。
/// </summary>
public sealed class RealSessionHost : IAsyncDisposable
{
    private static int _windowSequence;
    private readonly PersistentSessionManager _manager;
    private readonly ProjectRecord _project;
    private readonly string _clientId;
    private readonly RemoteSessionOptions _remoteOptions;
    private readonly RemoteHostClient _hostClient;
    private RemoteAppSession _current;
    private bool _disposed;
    private readonly Dictionary<string, RemoteAppSession> _retained = new(StringComparer.Ordinal);
    private bool _sessionReleased;
    private readonly SemaphoreSlim _extensionApplyGate = new(1, 1);

    /// <summary>测试接缝：进程内宿主测试时关闭自动拉起外部 <c>FumoHost</c> 进程。</summary>
    internal static bool StartHostForTesting { get; set; } = true;

    internal Func<Task>? ExtensionsResumedForTesting;

    private RealSessionHost(PersistentSessionManager manager, ProjectRecord project, string clientId,
        RemoteSessionOptions remoteOptions, RemoteAppSession current)
    {
        _manager = manager;
        _project = project;
        _clientId = clientId;
        _remoteOptions = remoteOptions;
        _hostClient = new RemoteHostClient(remoteOptions);
        _current = current;
        _retained.Add(current.Session.Id, current);
    }

    private static string NextWindowClientId() => "win-" + Interlocked.Increment(ref _windowSequence);

    /// <summary>首次打开：--session 指定 id；否则恢复该项目最近会话（失败如实诊断并新建）；无会话则新建。</summary>
    public static async Task<RealSessionHost> OpenAsync(AppOptions options, CancellationToken cancellationToken,
        AppDataLayout? layout = null,
        Func<string, string, IReadOnlyList<Fufucode.Core.Backend.ICapabilityProvider>>? sessionToolProviders = null)
    {
        _ = sessionToolProviders;
        var projectPath = AppDataLayout.NormalizeProjectPath(options.ProjectPath ?? Environment.CurrentDirectory);
        var appDataLayout = layout ?? new AppDataLayout(options.AppDataRootOverride);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.project", projectPath);

        var (node, cli) = RealSessionBootstrap.ResolveRuntime(options, required: false);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.runtime", "six backend runtimes probed");

        // 仅用于元数据、设置与信任状态；会话与无头后端扩展全部由 FumoHost 单点持有（App 不再加载 fumo 部件）。
        var extHost = AppExtensionHost.TryGet(appDataLayout.Root);
        var manager = new PersistentSessionManager(node, cli, appDataLayout,
            ompExecutablePath: RealSessionBootstrap.ResolveOmpRuntime(options),
            claudeExecutablePath: RealSessionBootstrap.ResolveClaudeRuntime(options),
            codexExecutablePath: RealSessionBootstrap.ResolveCodexRuntime(options),
            dshExecutablePath: RealSessionBootstrap.ResolveDshRuntime(options))
        {
            ClientName = "app",
        };
        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.manager", "metadata manager constructed");

        var project = manager.Metadata.GetOrCreateProject(projectPath);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.project-metadata", project.Id);

        var enabled = ExtensionPreferences.LoadEnabled(manager.Metadata, project.Id);
        var (existingPaths, missingPaths) = FilterExisting(enabled);
        manager.UserExtensionPaths = existingPaths;
        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.extensions", $"{existingPaths.Length} enabled, {missingPaths.Length} missing");

        var trustStatus = manager.GetProjectTrustStatus(project.Path);
        if (trustStatus.RequiresDecision)
            throw new ProjectTrustDecisionRequiredException(trustStatus);

        var clientId = NextWindowClientId();
        var remoteOptions = new RemoteSessionOptions(appDataLayout, "app")
        {
            ClientId = clientId,
            StartHost = StartHostForTesting,
        };

        string? diagnostic = null;
        RemoteAppSession session;
        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.session.open.begin", options.SessionId ?? "recent-or-new");
        if (options.SessionId is { Length: > 0 } sessionId)
        {
            if (manager.Metadata.GetSession(sessionId).ProjectId != project.Id)
                throw new InvalidOperationException("会话与指定工作目录不匹配。");
            session = await OpenRemoteAsync(manager, remoteOptions, sessionId, cancellationToken).ConfigureAwait(false);
        }
        else if (options.NewSession)
        {
            var preferredBackend = options.Backend ?? manager.PreferredBackend;
            session = await CreateRemoteAsync(manager, remoteOptions, projectPath, null, preferredBackend, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var archivedProjects = ProjectArchive.LoadSet(manager.Metadata);
            var presentations = SessionPresentation.LoadAll(manager.Metadata);
            var existing = manager.Metadata.ListSessions(project.Id)
                .Where(s => (options.Backend is null || s.Backend == options.Backend) &&
                            !SessionArchive.IsArchived(presentations, s, archivedProjects))
                .ToArray();
            if (existing.Length == 0)
            {
                var preferredBackend = options.Backend ?? manager.PreferredBackend;
                session = await CreateRemoteAsync(manager, remoteOptions, projectPath, null, preferredBackend, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                try
                {
                    session = await OpenRemoteAsync(manager, remoteOptions, existing[0].Id, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is not ProjectTrustDecisionRequiredException
                                              and not UserExtensionLoadException
                                              and not ProjectExtensionNotTrustedException
                                              and not OperationCanceledException)
                {
                    diagnostic = $"恢复最近会话失败（{error.GetBaseException().Message}），已新建会话。";
                    try
                    {
                        session = await CreateRemoteAsync(manager, remoteOptions, projectPath, null, existing[0].Backend, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (HostRequestException) when (existing[0].Backend != BackendId.NativeCSharp)
                    {
                        session = await CreateRemoteAsync(manager, remoteOptions, projectPath, null, BackendId.NativeCSharp, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        if (extHost is not null)
            await extHost.SyncWithHostAsync(startHost: false, cancellationToken).ConfigureAwait(false);

        Fufucode.Core.Diagnostics.StartupProbe.Mark("host.session.open.end", session.Session.Id);
        ExtensionPreferences.ClearErrors(manager.Metadata, project.Id, existingPaths);
        return new RealSessionHost(manager, project, clientId, remoteOptions, session)
        {
            Diagnostic = diagnostic,
            EnabledExtensionPaths = enabled,
            ActiveExtensionPaths = session.Session.Backend == BackendId.Pi ? existingPaths : [],
            SkippedMissingExtensionPaths = missingPaths,
        };
    }

    internal bool IsBackendAvailable(BackendId backend)
    {
        if (backend == BackendId.NativeCSharp) return true;
        return AppExtensionHost.TryGet(_manager.Layout.Root)?.IsBackendAvailable(backend)
            ?? _manager.IsBackendAvailable(backend);
    }

    private static async Task<RemoteAppSession> OpenRemoteAsync(PersistentSessionManager manager,
        RemoteSessionOptions options, string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            var remote = await RemoteSession.OpenAsync(options, sessionId, cancellationToken).ConfigureAwait(false);
            return LiveSessionPool.Register(manager, new RemoteAppSession(remote, manager.Metadata));
        }
        catch (HostRequestException ex) when (ex.Error == "project-trust-required")
        {
            var record = manager.Metadata.GetSession(sessionId);
            var proj = manager.Metadata.GetProject(record.ProjectId);
            throw new ProjectTrustDecisionRequiredException(manager.GetProjectTrustStatus(proj.Path));
        }
    }

    private static async Task<RemoteAppSession> CreateRemoteAsync(PersistentSessionManager manager,
        RemoteSessionOptions options, string projectPath, string? name, BackendId backend,
        CancellationToken cancellationToken)
    {
        try
        {
            var storageId = BackendCapabilities.StorageId(backend);
            var remote = await RemoteSession.CreateAsync(options,
                new HostCreateArgs(projectPath, Name: name, Backend: storageId), cancellationToken).ConfigureAwait(false);
            return LiveSessionPool.Register(manager, new RemoteAppSession(remote, manager.Metadata));
        }
        catch (HostRequestException ex) when (ex.Error == "project-trust-required")
        {
            throw new ProjectTrustDecisionRequiredException(manager.GetProjectTrustStatus(projectPath));
        }
    }

    /// <summary>新窗口为同一会话建立独立 <c>FumoHost</c> 订阅（独立 <c>ClientId</c>，审批互不混淆）。</summary>
    internal async Task<RealSessionHost> CreateWindowViewAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !HasLiveSession) throw new InvalidOperationException("当前会话正在关闭或重启，请稍后再新建窗口。");
        var clientId = NextWindowClientId();
        var options = _remoteOptions with { ClientId = clientId };
        var session = await OpenRemoteAsync(_manager, options, _current.Session.Id, cancellationToken).ConfigureAwait(false);
        return new RealSessionHost(_manager, _project, clientId, options, session)
        {
            Diagnostic = Diagnostic,
            EnabledExtensionPaths = EnabledExtensionPaths.ToArray(),
            ActiveExtensionPaths = ActiveExtensionPaths.ToArray(),
            SkippedMissingExtensionPaths = SkippedMissingExtensionPaths.ToArray(),
        };
    }

    /// <summary>为侧聊新建独立订阅的远端会话。</summary>
    internal Task<RemoteAppSession> CreateSideSessionAsync(string? name = "侧聊",
        BackendId backend = BackendId.NativeCSharp, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sideOptions = _remoteOptions with { ClientId = _clientId + "-side-" + Interlocked.Increment(ref _windowSequence) };
        return CreateRemoteAsync(_manager, sideOptions, _project.Path, name, backend, cancellationToken);
    }

    /// <summary>在宿主中分叉指定会话并打开新的独立订阅。</summary>
    internal async Task<RemoteForkResult> ForkSessionAsync(RemoteAppSession source, string entryId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fork = await source.Remote.ForkAsync(entryId, cancellationToken).ConfigureAwait(false);
        var childOptions = _remoteOptions with { ClientId = source.Remote.ClientId ?? _clientId };
        var child = await OpenRemoteAsync(_manager, childOptions, fork.Session.Id, cancellationToken).ConfigureAwait(false);
        return new RemoteForkResult(child, source.Session.Id, fork.ForkEntryId);
    }

    /// <summary>保存项目信任决定，下次会话启动生效。</summary>
    public static void SaveTrustDecision(AppOptions options, ProjectTrustStatus status,
        ProjectTrustDecision decision, AppDataLayout? layout = null)
    {
        var manager = new PersistentSessionManager(string.Empty, string.Empty,
            layout ?? new AppDataLayout(options.AppDataRootOverride));
        manager.SetProjectTrustDecision(status.ProjectPath, decision);
    }

    public bool HasLiveSession => !_disposed && !_sessionReleased;
    internal string ClientId => _clientId;
    internal string ClientName => _remoteOptions.ClientName;
    internal RemoteHostClient Host => _hostClient;

    /// <summary>向 <c>FumoHost</c> 汇报当前窗口聚焦的会话（用于项目相关扩展与「发送到 Fufucode」路由）。</summary>
    internal void NotifyFocused()
    {
        if (!HasLiveSession) return;
        var sessionId = _current.Session.Id;
        _ = Task.Run(async () =>
        {
            try { await _hostClient.FocusSessionAsync(sessionId).ConfigureAwait(false); }
            catch { }
        });
    }

    public IReadOnlyList<string> ActiveExtensionPaths { get; private set; } = [];
    public IReadOnlyList<string> EnabledExtensionPaths { get; private set; } = [];
    public IReadOnlyList<string> SkippedMissingExtensionPaths { get; private set; } = [];

    public IReadOnlyList<string> AddedExtensionPaths =>
        ExtensionPreferences.LoadAdded(_manager.Metadata, _project.Id);

    public IReadOnlyDictionary<string, string> ExtensionLoadErrors =>
        ExtensionPreferences.LoadErrors(_manager.Metadata, _project.Id);

    public void AddExtensionPath(string path)
    {
        var full = Path.GetFullPath(path);
        var added = ExtensionPreferences.LoadAdded(_manager.Metadata, _project.Id);
        if (added.Any(p => PathEquals(p, full))) return;
        ExtensionPreferences.SaveAdded(_manager.Metadata, _project.Id, [.. added, full]);
    }

    public void RemoveAddedExtensionPath(string path)
    {
        var added = ExtensionPreferences.LoadAdded(_manager.Metadata, _project.Id)
            .Where(p => !PathEquals(p, path)).ToArray();
        ExtensionPreferences.SaveAdded(_manager.Metadata, _project.Id, added);
    }

    public void SaveEnabledExtensions(IReadOnlyList<string> paths)
    {
        ExtensionPreferences.SaveEnabled(_manager.Metadata, _project.Id, paths);
        EnabledExtensionPaths = paths;
    }

    public static void DisableExtension(AppOptions options, string extensionPath, AppDataLayout? layout = null)
    {
        var manager = new PersistentSessionManager(string.Empty, string.Empty,
            layout ?? new AppDataLayout(options.AppDataRootOverride));
        var projectPath = AppDataLayout.NormalizeProjectPath(options.ProjectPath ?? Environment.CurrentDirectory);
        var project = manager.Metadata.GetOrCreateProject(projectPath);
        var enabled = ExtensionPreferences.LoadEnabled(manager.Metadata, project.Id)
            .Where(p => !PathEquals(p, extensionPath)).ToArray();
        ExtensionPreferences.SaveEnabled(manager.Metadata, project.Id, enabled);
        var added = ExtensionPreferences.LoadAdded(manager.Metadata, project.Id)
            .Where(p => !PathEquals(p, extensionPath)).ToArray();
        ExtensionPreferences.SaveAdded(manager.Metadata, project.Id, added);
    }

    public async Task<ExtensionApplyFailure?> ApplyExtensionsAndRestartAsync(
        IReadOnlyList<string> newEnabled, CancellationToken cancellationToken = default)
    {
        await _extensionApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await ApplyExtensionsCoreAsync(newEnabled, cancellationToken).ConfigureAwait(false); }
        finally { _extensionApplyGate.Release(); }
    }

    private async Task<ExtensionApplyFailure?> ApplyExtensionsCoreAsync(
        IReadOnlyList<string> newEnabled, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_current.Session.Backend != BackendId.Pi)
            throw new NotSupportedException("此扩展管理入口仅支持 Pi；OMP 扩展兼容与管理尚未接入。");
        using var maintenance = !_sessionReleased ? _current.Coordinator.BeginIdleMaintenance() : null;
        var sessionId = _current.Session.Id;
        var active = ActiveExtensionPaths;
        var (existing, missing) = FilterExisting(newEnabled);
        var status = _manager.GetProjectTrustStatus(_project.Path);
        if (status.RequiresDecision)
            throw new ProjectTrustDecisionRequiredException(status);

        SaveEnabledExtensions(newEnabled);
        try
        {
            await RestartCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ExtensionsResumedForTesting is { } resumed) await resumed().ConfigureAwait(false);
            ActiveExtensionPaths = existing;
            SkippedMissingExtensionPaths = missing;
            ExtensionPreferences.ClearErrors(_manager.Metadata, _project.Id, existing);
            Diagnostic = null;
            return null;
        }
        catch (Exception ex) when (ex is UserExtensionLoadException or ProjectExtensionNotTrustedException)
        {
            var failure = ExtensionApplyFailure.From(ex);
            ExtensionPreferences.RecordError(_manager.Metadata, _project.Id, failure.ExtensionPath, failure.Message);
            SaveEnabledExtensions(active);
            _current = await OpenRemoteAsync(_manager, _remoteOptions, sessionId, cancellationToken).ConfigureAwait(false);
            _sessionReleased = false;
            _retained[_current.Session.Id] = _current;
            return failure;
        }
    }

    internal static (string[] Existing, string[] Missing) FilterExisting(IReadOnlyList<string> paths)
    {
        var existing = new List<string>();
        var missing = new List<string>();
        foreach (var path in paths)
        {
            if (File.Exists(path) || Directory.Exists(path)) existing.Add(path);
            else missing.Add(path);
        }
        return (existing.ToArray(), missing.ToArray());
    }

    internal static bool PathEquals(string a, string b) =>
        string.Equals(NormalizePath(a), NormalizePath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public RemoteAppSession Current => _current;
    public IChatSession Chat => _current.Chat;
    public string ProjectPath => _project.Path;
    public string? Diagnostic { get; private set; }
    public IReadOnlyList<SessionRecord> Sessions => _manager.Metadata.ListSessions(_project.Id);
    public ProjectTrustStatus TrustStatus => _manager.GetProjectTrustStatus(_project.Path);
    public string AgentDirectory => _manager.Layout.AgentDirectory;
    public PersistentSessionManager Manager => _manager;

    public IReadOnlyList<ChatMessage> CurrentTranscript() => CurrentTranscriptSnapshot().Messages;

    internal LiveSessionPool.TranscriptSnapshot CurrentTranscriptSnapshot() => LiveSessionPool.Snapshot(_manager, _current);

    public async Task<RemoteForkResult> ForkAsync(string entryId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = await ForkSessionAsync(_current, entryId, cancellationToken).ConfigureAwait(false);
        await ReplaceAsync(result.Session).ConfigureAwait(false);
        return result;
    }

    /// <summary>经宿主移动当前会话到目标项目（文件与元数据原子更新并重装）。</summary>
    public Task<HostMoved> MoveCurrentAsync(string targetProjectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _current.Remote.MoveAsync(targetProjectId, null, createDirectory: false, cancellationToken);
    }

    /// <summary>新建会话并切换过去；旧订阅保留到本窗口关闭，不取消后台回合。</summary>
    public async Task NewSessionAsync(string? name = null, CancellationToken cancellationToken = default,
        BackendId backend = BackendId.NativeCSharp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var next = await CreateRemoteAsync(_manager, _remoteOptions, _project.Path, name, backend, cancellationToken)
            .ConfigureAwait(false);
        await ReplaceAsync(next).ConfigureAwait(false);
    }

    /// <summary>切换到项目内既有会话；目标是当前会话时不动。切换失败保留旧会话。</summary>
    public async Task SwitchToAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId == _current.Session.Id && !_sessionReleased) return;
        var next = _retained.TryGetValue(sessionId, out var retained)
            ? retained
            : await OpenRemoteAsync(_manager, _remoteOptions, sessionId, cancellationToken).ConfigureAwait(false);
        await ReplaceAsync(next).ConfigureAwait(false);
    }

    /// <summary>在宿主中安全重启当前空闲会话并重新订阅（刷新端点与配置）。</summary>
    public async Task RestartCurrentAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sessionId = _current.Session.Id;
        if (!_sessionReleased)
        {
            await _current.Remote.RestartAsync(cancellationToken).ConfigureAwait(false);
            await ReleaseCurrentAsync().ConfigureAwait(false);
            _sessionReleased = true;
        }
        _current = await OpenRemoteAsync(_manager, _remoteOptions, sessionId, cancellationToken).ConfigureAwait(false);
        _sessionReleased = false;
        _retained[_current.Session.Id] = _current;
        Diagnostic = null;
    }

    public Task RenameCurrentAsync(string name, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sessionReleased)
            throw new InvalidOperationException("会话已终止（上次重启/恢复失败）；请重试重启或切换到其他会话。");
        return _current.RenameAsync(name, cancellationToken);
    }

    public string? LoadDraft() => _manager.Metadata.GetDraft(_current.Session.Id);
    public void SaveDraft(string text) => _manager.Metadata.SetDraft(_current.Session.Id, text);

    internal async Task AdoptSessionAsync(RemoteAppSession next)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (next.Project.Id != _project.Id) throw new InvalidOperationException("侧边会话与主聊天项目不一致。");
        if (ReferenceEquals(next, _current)) return;
        await ReplaceAsync(next).ConfigureAwait(false);
    }

    /// <summary>按退出策略停止本窗口仍处于运行中的全部保留会话。</summary>
    internal async Task StopRunningSessionsAsync(CancellationToken cancellationToken)
    {
        var tasks = new List<Task>();
        foreach (var session in _retained.Values)
        {
            if (session.Remote.State.Busy || session.Chat.PendingExtensionUiRequests.Count > 0)
                tasks.Add(session.Remote.StopAsync(cancellationToken));
        }
        if (tasks.Count > 0)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch { }
        }
    }

    internal bool AnySessionRunning =>
        _retained.Values.Any(s => s.Remote.State.Busy || s.Chat.PendingExtensionUiRequests.Count > 0);

    private Task ReplaceAsync(RemoteAppSession next)
    {
        _current = next;
        _sessionReleased = false;
        _retained[_current.Session.Id] = _current;
        ActiveExtensionPaths = next.Session.Backend == BackendId.Pi ? _manager.UserExtensionPaths : [];
        Diagnostic = null;
        return Task.CompletedTask;
    }

    private async Task ReleaseCurrentAsync()
    {
        _retained.Remove(_current.Session.Id);
        await LiveSessionPool.ReleaseAsync(_manager, _current).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _extensionApplyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var session in _retained.Values)
                await LiveSessionPool.ReleaseAsync(_manager, session).ConfigureAwait(false);
            _retained.Clear();
        }
        finally { _extensionApplyGate.Release(); }
    }
}
