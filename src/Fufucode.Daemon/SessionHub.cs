using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

/// <summary>
/// 宿主进程里全部活会话的唯一持有者。会话按需从磁盘装载；没有订阅者、没在跑、没被命令钉住，
/// 且闲置超过宽限期才卸载。装载、订阅与卸载都过同一把门，订阅不会落到正在卸载的会话上。
/// </summary>
internal sealed class SessionHub(PersistentSessionManager manager, TimeSpan idleGrace, HostLog log) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, HubSession> _live = new(StringComparer.Ordinal);
    private bool _disposed;

    public PersistentSessionManager Manager => manager;

    public async Task<HubSession> SubscribeAsync(string sessionId, IFrameSink sink, string? epoch, long since,
        Func<HostSubscribeResult, bool> respond, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await GetOrLoadLockedAsync(sessionId, cancellationToken).ConfigureAwait(false);
            session.Subscribe(sink, epoch, since, respond);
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
            var session = await GetOrLoadLockedAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return (session, session.Pin());
        }
        finally { _gate.Release(); }
    }

    public async Task<HostSessionInfo> CreateAsync(HostCreateArgs args, CancellationToken cancellationToken)
    {
        var path = AppDataLayout.NormalizeProjectPath(args.ProjectPath);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"项目目录不存在：{path}");
        if (manager.GetProjectTrustStatus(path).RequiresDecision)
        {
            if (!args.Trust) throw new InvalidOperationException("project-trust-required");
            manager.SetProjectTrustDecision(path, ProjectTrustDecision.Trust);
        }
        var backend = string.IsNullOrWhiteSpace(args.Backend) ? manager.PreferredBackend : BackendCapabilities.Parse(args.Backend);
        if (!manager.IsBackendAvailable(backend))
            throw new InvalidOperationException($"后端 '{BackendCapabilities.For(backend).Name}' 未安装或不可用。");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var created = await manager.CreateAsync(path, args.Name, cancellationToken, backend).ConfigureAwait(false);
            var session = Track(created);
            ScheduleIdleCheck(session);
            return session.Info;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        using (pin) return await SessionForks.PointsAsync(session.Session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 分叉出新会话并由宿主持有。原生会话分叉后父会话照常可用；Pi 系后端把运行中的进程交给子会话，
    /// 父会话的活实例随之作废，这里把它卸载，订阅者收到 closed 帧后重新订阅即重新装载。
    /// </summary>
    public async Task<HostForkResult> ForkAsync(HostForkArgs args, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(args.EntryId);
        var (parent, pin) = await AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        SessionForkResult? fork = null;
        try
        {
            fork = await manager.ForkAsync(parent.Session, args.EntryId, cancellationToken).ConfigureAwait(false);
            await SessionForks.CarryOverAsync(parent.Session, fork.Session, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (fork is not null) await fork.Session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            pin.Dispose();
            if (fork is not null && parent.Session.Session.Backend != BackendId.NativeCSharp) await RetireAsync(parent).ConfigureAwait(false);
        }

        HubSession child;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                await fork.Session.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(SessionHub));
            }
            child = Track(fork.Session);
        }
        finally { _gate.Release(); }
        ScheduleIdleCheck(child);
        return new(child.Info, fork.ParentSessionId, fork.ForkEntryId);
    }

    public IReadOnlyList<HostSessionInfo> List(string? projectPath)
    {
        var metadata = manager.Metadata;
        var filter = string.IsNullOrWhiteSpace(projectPath) ? null : AppDataLayout.NormalizeProjectPath(projectPath);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return metadata.ListProjects()
            .Where(project => filter is null || comparer.Equals(project.Path, filter))
            .SelectMany(project => metadata.ListSessions(project.Id).Select(session => new HostSessionInfo(session.Id,
                project.Id, project.Path, SessionTitles.Display(session), BackendCapabilities.StorageId(session.Backend))))
            .ToArray();
    }

    public IReadOnlyList<HostLiveSession> Live()
    {
        HubSession[] sessions;
        lock (_live) sessions = [.. _live.Values];
        return sessions.Select(s => new HostLiveSession(s.Info.Id, s.Status.Activity, s.SubscriberCount, s.Busy)).ToArray();
    }

    public bool AnyBusy
    {
        get
        {
            lock (_live) return _live.Values.Any(s => s.Busy);
        }
    }

    private async Task<HubSession> GetOrLoadLockedAsync(string sessionId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_live)
            if (_live.TryGetValue(sessionId, out var live)) return live;
        // 续接的前半段是同步的 JSON / SQLite / 历史解析，放到线程池上。
        var resumed = await Task.Run(() => manager.ResumeAsync(sessionId, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        var session = Track(resumed);
        ScheduleIdleCheck(session);
        return session;
    }

    private HubSession Track(PersistentSession session)
    {
        var tracked = new HubSession(session, ScheduleIdleCheck);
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
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !when()) return;
            lock (_live)
            {
                if (!_live.TryGetValue(session.Info.Id, out var current) || !ReferenceEquals(current, session)) return;
                _live.Remove(session.Info.Id);
            }
            // 在门内释放：同一会话的下一次装载必须等旧持有者完全放手。
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) { log.Write("unload " + session.Info.Id + " failed: " + e.Message); }
        finally { _gate.Release(); }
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
                catch (Exception e) { log.Write("dispose " + session.Info.Id + " failed: " + e.Message); }
            }
        }
        finally { _gate.Release(); }
    }
}
