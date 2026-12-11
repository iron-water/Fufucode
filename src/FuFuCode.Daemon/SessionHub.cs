using System.Diagnostics;
using System.Runtime;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主进程里全部活会话的唯一持有者。会话按需从磁盘装载；没有订阅者、没在跑、没被命令钉住，
/// 且闲置超过宽限期才卸载。装载、订阅、替换（移动 / 分叉交接）与卸载都过同一把门，订阅不会落到正在卸载的会话上。
/// </summary>
internal sealed class SessionHub(HostServices services, TimeSpan idleGrace) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, HubSession> _live = new(StringComparer.Ordinal);
    private volatile string? _focusedSessionId;
    private long _lastIdleCompactTimestamp;
    private bool _disposed;

    public PersistentSessionManager Manager => services.Manager;
    public string? FocusedSessionId => _focusedSessionId;

    /// <summary>记录最近聚焦的会话并同步无头扩展的当前项目上下文（H5 computer-use / H7 浏览器发送目标）。</summary>
    public void SetFocused(string sessionId, string? projectPath = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _focusedSessionId = sessionId;
        var resolved = projectPath;
        if (string.IsNullOrWhiteSpace(resolved))
        {
            if (FindLive(sessionId) is { } live)
            {
                resolved = live.Info.ProjectPath;
            }
            else if (services.Manager.Metadata.TryGetSession(sessionId) is { } record)
            {
                try { resolved = services.Manager.Metadata.GetProject(record.ProjectId).Path; }
                catch (KeyNotFoundException) { }
            }
        }
        if (!string.IsNullOrWhiteSpace(resolved))
            _ = services.Extensions.SetProjectAsync(resolved);
    }

    public bool TryNotifyFocused(string kind, string text)
    {
        HubSession? target = null;
        var focused = _focusedSessionId;
        lock (_live)
        {
            if (focused is not null && _live.TryGetValue(focused, out var candidate) && candidate.SubscriberCount > 0)
                target = candidate;
            else
                target = _live.Values.FirstOrDefault(s => s.SubscriberCount > 0);
        }
        if (target is null) return false;
        target.EmitNotice(kind, text);
        return true;
    }

    public bool TryNotifySession(string sessionId, string kind, string text)
    {
        if (FindLive(sessionId) is not { SubscriberCount: > 0 } live) return false;
        live.EmitNotice(kind, text);
        return true;
    }

    public async Task<HubSession> SubscribeAsync(HostSubscribeArgs args, IFrameSink sink, Func<HostSubscribeResult, bool> respond,
        CancellationToken cancellationToken)
    {
        services.Manager.Settings.ReloadIfChanged();
        var configuredEndpoint = services.Manager.Settings.Current.Endpoint;
        HubSession? existing;
        lock (_live) _live.TryGetValue(args.SessionId, out existing);
        if (existing is not null && configuredEndpoint is { BaseUrl.Length: > 0, ModelId.Length: > 0 } &&
            existing.NeedsEndpointSync(configuredEndpoint))
            await existing.SyncEndpointIfIdleAsync(configuredEndpoint, cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await GetOrLoadLockedAsync(args.SessionId, SessionLaunch.Of(args.Environment, args.CheckpointsMode),
                cancellationToken).ConfigureAwait(false);
            await session.SubscribeAsync(sink, args.Epoch, args.Since, respond, cancellationToken).ConfigureAwait(false);
            SetFocused(session.Info.Id, session.Info.ProjectPath);
            return session;
        }
        finally { _gate.Release(); }
    }

    /// <summary>取得活会话并钉住；调用方用完释放返回的钉。</summary>
    public async Task<(HubSession Session, IDisposable Pin)> AcquireAsync(string sessionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await GetOrLoadLockedAsync(sessionId, null, cancellationToken).ConfigureAwait(false);
            return (session, session.Pin());
        }
        finally { _gate.Release(); }
    }

    /// <summary>新建会话；模式 / 模型 / 思考级别在交给任何客户端之前设好并落盘，任一步失败就不留下这条会话的活实例。</summary>
    public async Task<HostSessionInfo> CreateAsync(HostCreateArgs args, CancellationToken cancellationToken)
    {
        var manager = services.Manager;
        manager.Settings.ReloadIfChanged();
        var path = AppDataLayout.NormalizeProjectPath(args.ProjectPath);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"项目目录不存在：{path}");
        if (manager.GetProjectTrustStatus(path).RequiresDecision)
        {
            if (!args.Trust) throw new InvalidOperationException("project-trust-required");
            manager.SetProjectTrustDecision(path, ProjectTrustDecision.Trust);
        }
        if (!string.IsNullOrWhiteSpace(args.Backend)) BackendCapabilities.Parse(args.Backend);
        HubSession session;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PersistentSession created;
            using (services.Launches.Use(SessionLaunch.Of(args.Environment, args.CheckpointsMode, args.MaxIterations, args.Execution)))
                created = await manager.CreateAsync(path, args.Name, cancellationToken).ConfigureAwait(false);
            session = Track(created);
        }
        finally { _gate.Release(); }

        try
        {
            using (session.Pin())
                await session.ConfigureAsync(args.Model, args.ThinkingLevel, args.ExecutionMode, cancellationToken,
                        args.MaxIterations, args.Execution?.Workspace?.RestoreCheckpointId)
                    .ConfigureAwait(false);
        }
        catch
        {
            await RemoveAsync(session, () => true).ConfigureAwait(false);
            throw;
        }
        ScheduleIdleCheck(session);
        SetFocused(session.Info.Id, session.Info.ProjectPath);
        return session.Info;
    }

    public async Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        using (pin) return await session.ForkPointsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 分叉出新会话并由宿主持有，工具环境沿用父会话。原生会话分叉后父会话照常可用；Pi 系后端把运行中的进程交给子会话，
    /// 父会话的活实例随之作废，这里把它卸载，订阅者收到 closed 帧后重新订阅即重新装载。
    /// </summary>
    public async Task<HostForkResult> ForkAsync(HostForkArgs args, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(args.EntryId);
        var (parent, pin) = await AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        SessionForkResult? fork = null;
        try
        {
            fork = await parent.ForkAsync(args.EntryId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pin.Dispose();
            if (fork is not null && parent.Session.Session.Backend != BackendId.NativeCSharp) await RetireAsync(parent).ConfigureAwait(false);
        }

        var child = await AdoptAsync(fork.Session).ConfigureAwait(false);
        return new(child.Info, fork.ParentSessionId, fork.ForkEntryId);
    }

    /// <summary>
    /// 把会话移到另一个项目。会话文件换了位置、工作区换了根，旧的活实例作废：先卸载它（订阅者收到 closed 帧），
    /// 再按新位置装载同一会话 ID，工具环境沿用。
    /// </summary>
    public async Task<HostMoved> MoveAsync(HostMoveArgs args, CancellationToken cancellationToken)
    {
        var (source, pin) = await AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        SessionMoveResult moved;
        using (pin)
            moved = await source.MoveAsync(args, cancellationToken).ConfigureAwait(false);
        var session = await AdoptAsync(moved.Session, replacing: source).ConfigureAwait(false);
        return new(session.Info, moved.TargetProject.Path, moved.TargetProjectName, moved.TargetSectionName,
            moved.CreatedProject, moved.RelocatedAssets);
    }

    public IReadOnlyList<HostSessionInfo> List(string? projectPath)
    {
        var metadata = services.Manager.Metadata;
        var filter = string.IsNullOrWhiteSpace(projectPath) ? null : AppDataLayout.NormalizeProjectPath(projectPath);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return metadata.ListProjects()
            .Where(project => filter is null || comparer.Equals(project.Path, filter))
            .SelectMany(project => metadata.ListSessions(project.Id).Select(session => new HostSessionInfo(session.Id,
                project.Id, project.Path, SessionTitles.Display(session), BackendCapabilities.StorageId(session.Backend),
                session.ParentSessionId)))
            .ToArray();
    }

    public IReadOnlyList<HostLiveSession> Live()
    {
        HubSession[] sessions;
        lock (_live) sessions = [.. _live.Values];
        return sessions.Select(s => new HostLiveSession(s.Info.Id, s.State.Activity, s.SubscriberCount, s.Busy)).ToArray();
    }

    public HostPendingApprovalsSnapshot ListPendingApprovals(string? sessionId = null)
    {
        HubSession[] sessions;
        lock (_live)
        {
            sessions = string.IsNullOrWhiteSpace(sessionId)
                ? [.. _live.Values]
                : _live.TryGetValue(sessionId, out var matched) ? [matched] : [];
        }
        var approvals = new List<HostPendingApprovalEntry>();
        var dialogs = new List<HostPendingDialogEntry>();
        foreach (var session in sessions)
        {
            var (pendingApprovals, pendingDialogs) = session.PendingInteractionSnapshot();
            foreach (var a in pendingApprovals)
                approvals.Add(new(session.Info.Id, session.Info.ProjectPath, session.Info.Name, a));
            foreach (var d in pendingDialogs)
                dialogs.Add(new(session.Info.Id, session.Info.ProjectPath, session.Info.Name, d));
        }
        return new(approvals, dialogs);
    }

    internal HubSession? FindLive(string sessionId)
    {
        lock (_live) return _live.GetValueOrDefault(sessionId);
    }

    internal HubSession? FindActiveLive()
    {
        lock (_live)
        {
            HubSession? singleRunning = null;
            var runningCount = 0;
            foreach (var session in _live.Values)
            {
                if (session.State.Activity == FuFuCode.App.Abstractions.SessionActivity.Running)
                {
                    singleRunning = session;
                    runningCount++;
                }
            }
            if (runningCount == 1 && singleRunning is not null)
                return singleRunning;
            if (!string.IsNullOrWhiteSpace(_focusedSessionId) &&
                _live.TryGetValue(_focusedSessionId, out var focused))
                return focused;
            return singleRunning ?? _live.Values.FirstOrDefault();
        }
    }

    internal Task UnloadIfIdleAsync(string sessionId) =>
        FindLive(sessionId) is { } live ? UnloadIfIdleAsync(live) : Task.CompletedTask;

    /// <summary>刷新设置并安全卸载空闲会话；所有订阅者随后收到 closed 帧并按新配置重装。</summary>
    public async Task RestartAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        services.Manager.Settings.ReloadIfChanged();
        var live = FindLive(sessionId);
        if (live is null) return;
        if (live.Busy) throw new InvalidOperationException("busy");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            lock (_live)
            {
                if (!_live.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, live))
                    return;
                if (live.Busy) throw new InvalidOperationException("busy");
                _live.Remove(sessionId);
            }
            await live.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public bool AnyBusy
    {
        get
        {
            lock (_live) return _live.Values.Any(s => s.Busy);
        }
    }

    /// <summary>
    /// 移动 / 分叉产生的会话已经打开，直接交给宿主持有。<paramref name="replacing"/> 是同一会话 ID 的旧活实例，
    /// 在同一把门内卸载，期间到来的订阅只会看到新实例。
    /// </summary>
    private async Task<HubSession> AdoptAsync(PersistentSession opened, HubSession? replacing = null)
    {
        HubSession session;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(SessionHub));
            }
            if (replacing is not null)
            {
                lock (_live)
                    if (_live.TryGetValue(replacing.Info.Id, out var current) && ReferenceEquals(current, replacing))
                        _live.Remove(replacing.Info.Id);
                try { await replacing.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { services.Log.Write("retire " + replacing.Info.Id + " failed: " + e.Message); }
            }
            session = Track(opened);
        }
        finally { _gate.Release(); }
        ScheduleIdleCheck(session);
        return session;
    }

    private async Task<HubSession> GetOrLoadLockedAsync(string sessionId, SessionLaunch? launch, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_live)
            if (_live.TryGetValue(sessionId, out var live)) return live;
        // 续接的前半段是同步的 JSON / SQLite / 历史解析，放到线程池上；装载选项在装载期间挂在当前异步流上。
        PersistentSession resumed;
        using (services.Launches.Use(launch))
            resumed = await Task.Run(() => services.Manager.ResumeAsync(sessionId, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        var session = Track(resumed);
        ScheduleIdleCheck(session);
        return session;
    }

    private HubSession Track(PersistentSession session)
    {
        var tracked = new HubSession(session, services, ScheduleIdleCheck);
        lock (_live) _live[tracked.Info.Id] = tracked;
        return tracked;
    }

    private void ScheduleIdleCheck(HubSession session)
    {
        if (_disposed) return;
        _ = Task.Delay(idleGrace).ContinueWith(_ => UnloadIfIdleAsync(session), TaskScheduler.Default).Unwrap();
    }

    private Task UnloadIfIdleAsync(HubSession session) =>
        RemoveAsync(session, () => session.SubscriberCount == 0 && !session.Busy);

    private Task RetireAsync(HubSession session) => RemoveAsync(session, () => true);

    private async Task RemoveAsync(HubSession session, Func<bool> when)
    {
        var unloadedAllIdle = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !when()) return;
            lock (_live)
            {
                if (!_live.TryGetValue(session.Info.Id, out var current) || !ReferenceEquals(current, session)) return;
                _live.Remove(session.Info.Id);
                unloadedAllIdle = _live.Count == 0;
            }
            services.Launches.Forget(session.Info.Id);
            // 在门内释放：同一会话的下一次装载必须等旧持有者完全放手。
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) { services.Log.Write("unload " + session.Info.Id + " failed: " + e.Message); }
        finally { _gate.Release(); }

        if (unloadedAllIdle) MaybeCompactLohWhenIdle();
    }

    /// <summary>
    /// 全部会话均已卸载（零活会话、零活跃回合）时，若 LOH 碎片达到 16 MiB 以上，
    /// 节流触发一次后台压缩 GC 把碎片归还操作系统；活跃期绝不触发，不影响交互延迟。
    /// </summary>
    private void MaybeCompactLohWhenIdle()
    {
        const long LohFragmentationThresholdBytes = 16L * 1024 * 1024;
        var now = Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref _lastIdleCompactTimestamp);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(60)) return;
        var generations = GC.GetGCMemoryInfo().GenerationInfo;
        if (generations.Length <= 3 || generations[3].FragmentationAfterBytes < LohFragmentationThresholdBytes) return;
        if (Interlocked.CompareExchange(ref _lastIdleCompactTimestamp, now, last) != last) return;
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: true);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            HubSession[] sessions;
            lock (_live)
            {
                sessions = [.. _live.Values];
                _live.Clear();
            }
            foreach (var session in sessions)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { services.Log.Write("dispose " + session.Info.Id + " failed: " + e.Message); }
            }
        }
        finally { _gate.Release(); }
    }
}
