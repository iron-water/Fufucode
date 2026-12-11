using System.Collections.Concurrent;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Services;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主进程全局资源池（fumohost-scope §4 H6）：
/// 1) 跨所有客户端/会话共享全局回合并发上限（<see cref="MaxConcurrentTurns"/>）；
/// 2) 聚合全局模型 token 用量与可选预算；
/// 3) 统一持有 <see cref="WorkspaceService"/> 并池化空闲干净的工作区视图，避免重复克隆。
/// </summary>
internal sealed class HostResourcePool : IAsyncDisposable
{
    private sealed record PooledWorkspace(string Key, WorkspaceView View, string Commit);
    private sealed record ActiveLease(string LeaseId, string Key, WorkspaceView View, string Commit);

    private readonly SemaphoreSlim? _turnGate;
    private readonly SemaphoreSlim _workspaceGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ActiveLease> _activeLeases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Stack<PooledWorkspace>> _idleWorkspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UsageSnapshot> _sessionUsage = new(StringComparer.Ordinal);
    private readonly Lock _statsGate = new();
    private int _activeTurns;
    private int _waitingTurns;
    private int _peakTurns;
    private long _workspaceCreates;
    private long _workspaceReuses;
    private bool _disposed;

    private readonly record struct UsageSnapshot(long Input, long Output, long CacheRead, long CacheWrite);

    public HostResourcePool(string dataRoot, KernelServices services, int? maxConcurrentTurns = null, long? tokenBudget = null)
    {
        Workspaces = new WorkspaceService(dataRoot, services);
        MaxConcurrentTurns = maxConcurrentTurns is { } cap && cap > 0 ? cap : null;
        TokenBudget = tokenBudget is { } budget && budget > 0 ? budget : null;
        _turnGate = MaxConcurrentTurns is { } limit ? new SemaphoreSlim(limit, limit) : null;
    }

    public WorkspaceService Workspaces { get; }
    public int? MaxConcurrentTurns { get; }
    public long? TokenBudget { get; }

    public async ValueTask<IDisposable> AcquireTurnSlotAsync(CancellationToken ct)
    {
        if (_turnGate is not null)
        {
            Interlocked.Increment(ref _waitingTurns);
            try { await _turnGate.WaitAsync(ct).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _waitingTurns); }
        }
        var current = Interlocked.Increment(ref _activeTurns);
        lock (_statsGate)
            if (current > _peakTurns) _peakTurns = current;
        return new TurnSlot(this);
    }

    private void ReleaseTurnSlot()
    {
        Interlocked.Decrement(ref _activeTurns);
        _turnGate?.Release();
    }

    public void RecordSessionUsage(string sessionId, UsageTotals? totals)
    {
        if (totals is null) return;
        _sessionUsage[sessionId] = new UsageSnapshot(
            totals.Input.Value ?? 0,
            totals.Output.Value ?? 0,
            totals.CacheRead.Value ?? 0,
            totals.CacheWrite.Value ?? 0);
    }

    public async Task<HostWorkspaceLease> AcquireWorkspaceAsync(HostWorkspaceAcquireArgs args, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(args.Repository);
        var repoFull = Path.GetFullPath(args.Repository).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var from = string.IsNullOrWhiteSpace(args.From) ? "HEAD" : args.From.Trim();
        var commit = await ResolveCommitAsync(repoFull, from, ct).ConfigureAwait(false);
        var key = repoFull + "|" + commit;

        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_idleWorkspaces.TryGetValue(key, out var stack))
            {
                while (stack.Count > 0)
                {
                    var pooled = stack.Pop();
                    if (!Directory.Exists(pooled.View.Root)) continue;
                    var leaseId = Guid.NewGuid().ToString("N");
                    _activeLeases[leaseId] = new(leaseId, key, pooled.View, pooled.Commit);
                    Interlocked.Increment(ref _workspaceReuses);
                    return new HostWorkspaceLease(leaseId, pooled.View.Root, pooled.Commit, Reused: true);
                }
            }
        }
        finally { _workspaceGate.Release(); }

        var request = new WorkspaceRequest(repoFull, repoFull, TaskId: args.TaskId, Host: "host", Trusted: () => args.Trusted);
        var view = await Workspaces.ForkAsync(request, commit, ct).ConfigureAwait(false);
        var createdLeaseId = Guid.NewGuid().ToString("N");
        _activeLeases[createdLeaseId] = new(createdLeaseId, key, view, commit);
        Interlocked.Increment(ref _workspaceCreates);
        return new HostWorkspaceLease(createdLeaseId, view.Root, commit, Reused: false);
    }

    public async Task ReleaseWorkspaceAsync(HostWorkspaceReleaseArgs args)
    {
        if (!_activeLeases.TryRemove(args.LeaseId, out var lease)) return;
        var keep = args.Reusable && !_disposed && Directory.Exists(lease.View.Root);
        if (keep)
        {
            await _workspaceGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_disposed)
                {
                    if (!_idleWorkspaces.TryGetValue(lease.Key, out var stack))
                        _idleWorkspaces[lease.Key] = stack = new();
                    stack.Push(new(lease.Key, lease.View, lease.Commit));
                    return;
                }
            }
            finally { _workspaceGate.Release(); }
        }
        try { await lease.View.DisposeAsync().ConfigureAwait(false); }
        catch { }
    }

    public HostResourceSnapshot Snapshot()
    {
        long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
        foreach (var entry in _sessionUsage.Values)
        {
            input += entry.Input;
            output += entry.Output;
            cacheRead += entry.CacheRead;
            cacheWrite += entry.CacheWrite;
        }
        var pooledCount = 0;
        if (_workspaceGate.Wait(0))
        {
            try
            {
                foreach (var stack in _idleWorkspaces.Values) pooledCount += stack.Count;
            }
            finally { _workspaceGate.Release(); }
        }
        int peak;
        lock (_statsGate) peak = _peakTurns;
        return new HostResourceSnapshot(
            MaxConcurrentTurns,
            Volatile.Read(ref _activeTurns),
            Volatile.Read(ref _waitingTurns),
            peak,
            ProcessCapacity.Snapshot(),
            _activeLeases.Count,
            pooledCount,
            Volatile.Read(ref _workspaceCreates),
            Volatile.Read(ref _workspaceReuses),
            input,
            output,
            cacheRead,
            cacheWrite,
            TokenBudget);
    }

    private static async Task<string> ResolveCommitAsync(string repoPath, string from, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = repoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("rev-parse");
        psi.ArgumentList.Add("--verify");
        psi.ArgumentList.Add(from + "^{commit}");
        using var proc = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 git 解析提交。");
        using var stdoutReader = proc.StandardOutput;
        using var stderrReader = proc.StandardError;
        var stdout = await stdoutReader.ReadToEndAsync(ct).ConfigureAwait(false);
        var stderr = await stderrReader.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"无法解析提交 '{from}'：{stderr.Trim()}");
        return stdout.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        List<WorkspaceView> toDispose = [];
        await _workspaceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var stack in _idleWorkspaces.Values)
                while (stack.Count > 0) toDispose.Add(stack.Pop().View);
            _idleWorkspaces.Clear();
            foreach (var key in _activeLeases.Keys.ToArray())
                if (_activeLeases.TryRemove(key, out var active)) toDispose.Add(active.View);
        }
        finally { _workspaceGate.Release(); }
        foreach (var view in toDispose)
        {
            try { await view.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
        _turnGate?.Dispose();
        _workspaceGate.Dispose();
    }

    private sealed class TurnSlot(HostResourcePool pool) : IDisposable
    {
        private HostResourcePool? _pool = pool;
        public void Dispose() => Interlocked.Exchange(ref _pool, null)?.ReleaseTurnSlot();
    }
}
