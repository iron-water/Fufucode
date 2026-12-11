using System.Collections.Concurrent;

namespace FuFuCode.Core.Backend;

public sealed record CapacityClaim(string Name, int Limit);
public sealed record CapacityPoolSnapshot(string Name, int Limit, int InUse, int Available);
public sealed record SchedulingRules(bool SkipWritesAfterFailure = false, TimeSpan? DefaultTimeout = null);

/// <summary>容量是进程全局的；相同资源不能因两个会话声明不同容量而悄悄分裂成两个池。</summary>
public static class ProcessCapacity
{
    private sealed class Pool(int limit) { public readonly int Limit = limit; public readonly SemaphoreSlim Gate = new(limit, limit); }
    private static readonly ConcurrentDictionary<string, Pool> Pools = new(StringComparer.Ordinal);
    public static async ValueTask<IDisposable> EnterAsync(CapacityClaim claim, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claim.Name);
        ArgumentOutOfRangeException.ThrowIfLessThan(claim.Limit, 1);
        var pool = Pools.GetOrAdd(claim.Name, static (_, limit) => new(limit), claim.Limit);
        if (pool.Limit != claim.Limit) throw new ArgumentException($"容量池 {claim.Name} 已按 {pool.Limit} 创建。");
        await pool.Gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(pool.Gate);
    }

    public static IReadOnlyList<CapacityPoolSnapshot> Snapshot() =>
        Pools.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p =>
            {
                var available = p.Value.Gate.CurrentCount;
                return new CapacityPoolSnapshot(p.Key, p.Value.Limit, Math.Max(0, p.Value.Limit - available), available);
            })
            .ToArray();

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    { private SemaphoreSlim? _gate = gate; public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release(); }
}

/// <summary>一次调用只有一个超时 CTS；原语提供初值，明确重设后不能再被原语覆盖。</summary>
public sealed class InvocationDeadline : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _timer = new();
    private readonly CancellationToken _parent;
    private bool _overridden, _disposed;
    internal InvocationDeadline(TimeSpan? initial, CancellationToken parent = default)
    {
        _parent = parent;
        if (initial is { } time) _timer.CancelAfter(time);
    }
    public CancellationToken Token => _timer.Token;
    /// <summary>当前异步执行上下文关联的调度超时控制器；未经过 <see cref="KernelScheduler"/> 调度时为 null。</summary>
    public static InvocationDeadline? Active => Current.Value;
    /// <summary>仅当本次调用自身超时到期且父取消令牌未触发时为 true。</summary>
    public bool IsTimedOut => _timer.IsCancellationRequested && !_parent.IsCancellationRequested;
    public bool WasOverridden { get { lock (_gate) return _overridden; } }
    internal static readonly AsyncLocal<InvocationDeadline?> Current = new();
    public void SetDefault(TimeSpan value) { lock (_gate) if (!_disposed && !_overridden) _timer.CancelAfter(value); }
    public bool Reset(TimeSpan value)
    {
        lock (_gate) { if (_disposed || _timer.IsCancellationRequested) return false; _timer.CancelAfter(value); _overridden = true; return true; }
    }
    public void Dispose() { lock (_gate) { _disposed = true; _timer.Dispose(); } }
}

/// <summary>不同路径可以越过被挡住的等待者；同一资源必须尊重之前的等待者，未知效应两侧都不能越过。</summary>
public sealed class KernelScheduler
{
    private readonly ConcurrentDictionary<string, InvocationDeadline> _active = new(StringComparer.Ordinal);
    public SchedulingRules Rules { get => Volatile.Read(ref _rules); set => Volatile.Write(ref _rules, value); }
    private SchedulingRules _rules = new();
    public bool ResetTimeout(string id, TimeSpan remaining) => _active.TryGetValue(id, out var timer) && timer.Reset(remaining);

    public async Task<PureToolResult[]> RunAsync(IReadOnlyList<PureToolCall> calls, Func<PureToolCall, CapabilityDescriptor> describe,
        string workspace, Func<PureToolCall, CancellationToken, Task<PureToolResult>> execute, LoopOptions options, CancellationToken ct)
    {
        var results = new PureToolResult?[calls.Count];
        var pending = Enumerable.Range(0, calls.Count).ToList();
        var running = new Dictionary<int, Task<PureToolResult>>();
        bool failed = false;
        bool Conflicts(int a, int b) => describe(calls[a]).Claims(calls[a], workspace).Any(x => describe(calls[b]).Claims(calls[b], workspace).Any(y => options.Scheduler.Conflicts(x, y)));
        try
        {
            while (pending.Count != 0 || running.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                foreach (int i in pending.ToArray())
                {
                    var rules = Rules; var descriptor = describe(calls[i]);
                    if (running.Keys.Any(j => Conflicts(j, i)) || pending.TakeWhile(j => j != i).Any(j => Conflicts(j, i))) continue;
                    if (rules.SkipWritesAfterFailure && descriptor.ChangesWorkspace &&
                        (pending.Any(j => j < i && describe(calls[j]).ChangesWorkspace) || running.Keys.Any(j => j < i && describe(calls[j]).ChangesWorkspace))) continue;
                    pending.Remove(i);
                    if (rules.SkipWritesAfterFailure && failed && descriptor.ChangesWorkspace)
                        results[i] = Error(calls[i], "之前的变更失败，依当前调度规则跳过。");
                    else running[i] = Launch(i, descriptor, rules);
                }
                if (running.Count == 0) continue;
                await Task.WhenAny(running.Values).ConfigureAwait(false);
                foreach (var (i, task) in running.Where(p => p.Value.IsCompleted).ToArray())
                {
                    var result = await task.ConfigureAwait(false); running.Remove(i); results[i] = result;
                    if (!result.Success && describe(calls[i]).ChangesWorkspace) failed = true;
                    if (result.Detached) { foreach (var n in pending) results[n] = Error(calls[n], "deferred due to user steer"); pending.Clear(); }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var (i, task) in running)
            {
                try { results[i] = await task.ConfigureAwait(false); }
                catch (ToolCanceledWithReceiptException withReceipt)
                {
                    results[i] = new PureToolResult(calls[i].Id, false, withReceipt.Receipt) { Cancelled = true };
                }
                catch (OperationCanceledException) { results[i] = null; }
            }
        }
        return calls.Select((c, i) => results[i] ?? (Error(c, "canceled before completion") with { Cancelled = true })).ToArray();

        async Task<PureToolResult> Launch(int i, CapabilityDescriptor descriptor, SchedulingRules rules)
        {
            var call = calls[i];
            var detached = descriptor.Detachable && options.WaitForSteering is not null && options.OnToolDetachedToBackground is not null;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(detached ? options.ToolCancellationProvider?.Invoke(call) ?? ct : ct);
            // 父回合取消始终传递，只有确实交接给后台后才解除本回合的订阅。
            using var link = ct.Register(() => { try { cancellation.Cancel(); } catch (ObjectDisposedException) { /* 调用已结束。 */ } });
            var task = Invoke();
            if (detached && !task.IsCompleted)
            {
                using var steer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var signal = options.WaitForSteering!(steer.Token);
                if (await Task.WhenAny(task, signal).ConfigureAwait(false) != task && !task.IsCompleted && !ct.IsCancellationRequested)
                {
                    await signal.ConfigureAwait(false);
                    options.OnToolDetachedToBackground!(call, task);
                    return new(call.Id, true, "[工具已转入后台继续运行；结果将另行追加。请先回应用户插话。]") { Detached = true };
                }
                await steer.CancelAsync();
            }
            return await task.ConfigureAwait(false);

            async Task<PureToolResult> Invoke()
            {
                using var timer = new InvocationDeadline(rules.DefaultTimeout, cancellation.Token);
                if (!_active.TryAdd(call.Id, timer)) return Error(call, "当前会话有同 ID 的在途调用。");
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, timer.Token);
                List<IDisposable> leases = []; var previous = InvocationDeadline.Current.Value;
                try
                {
                    foreach (var claim in descriptor.Pools.OrderBy(p => p.Name, StringComparer.Ordinal))
                        leases.Add(await ProcessCapacity.EnterAsync(claim, linked.Token).ConfigureAwait(false));
                    linked.Token.ThrowIfCancellationRequested();
                    InvocationDeadline.Current.Value = timer; options.OnToolStarting?.Invoke(call);
                    return await execute(call, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timer.Token.IsCancellationRequested && !cancellation.IsCancellationRequested) { return Error(call, "执行超时"); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { return Error(call, e.Message); }
                finally { InvocationDeadline.Current.Value = previous; _active.TryRemove(call.Id, out _); foreach (var lease in leases.AsEnumerable().Reverse()) lease.Dispose(); cancellation.Dispose(); }
            }
        }
    }
    private static PureToolResult Error(PureToolCall c, string message) => new(c.Id, false, $"<tool_use_error>{message}</tool_use_error>");
}
