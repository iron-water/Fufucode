namespace FuFuCode.Core.Backend;

/// <summary>
/// 进程级可动态收紧、防嵌套死锁的子代理并发池：
/// - 仅活跃执行轮次占槽；list / read_result 不占槽；
/// - 显式传入 Slot 句柄，嵌套等待子代理期间直接让出自身槽位，不依赖 AsyncLocal 跨 async 边界回流；
/// - 允许不同会话按各自用户策略传入不同上限，不会因同名池限额不同抛错。
/// </summary>
internal static class SubagentConcurrency
{
    private sealed class Waiter(int limit)
    {
        public int Limit { get; } = limit;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Reg;
    }

    private sealed class DynamicGate
    {
        private readonly Lock _gate = new();
        private readonly Queue<Waiter> _waiters = new();
        private int _active;

        public Task AcquireAsync(int limit, CancellationToken ct)
        {
            limit = Math.Max(1, limit);
            ct.ThrowIfCancellationRequested();
            Waiter waiter;
            lock (_gate)
            {
                if (_active < limit)
                {
                    _active++;
                    return Task.CompletedTask;
                }
                waiter = new Waiter(limit);
                _waiters.Enqueue(waiter);
            }
            waiter.Reg = ct.Register(static state =>
            {
                var (self, target, token) = ((DynamicGate, Waiter, CancellationToken))state!;
                if (target.Ready.TrySetCanceled(token))
                    self.Pump();
            }, (this, waiter, ct), useSynchronizationContext: false);
            if (waiter.Ready.Task.IsCompleted)
                waiter.Reg.Dispose();
            return waiter.Ready.Task;
        }

        public void Release()
        {
            lock (_gate)
            {
                if (_active > 0) _active--;
                PumpLocked();
            }
        }

        private void Pump()
        {
            lock (_gate) PumpLocked();
        }

        private void PumpLocked()
        {
            var count = _waiters.Count;
            for (var i = 0; i < count; i++)
            {
                var entry = _waiters.Dequeue();
                if (entry.Ready.Task.IsCompleted)
                {
                    entry.Reg.Dispose();
                    continue;
                }
                if (_active < entry.Limit)
                {
                    _active++;
                    entry.Reg.Dispose();
                    if (!entry.Ready.TrySetResult())
                        _active--;
                }
                else
                {
                    _waiters.Enqueue(entry);
                }
            }
        }
    }

    private static readonly DynamicGate ProcessGate = new();

    internal sealed class Slot : IAsyncDisposable
    {
        public static Slot Unlimited { get; } = new(null);

        private readonly int? _limit;
        private int _held;
        private int _disposed;

        internal Slot(int? limit)
        {
            _limit = limit is { } cap ? Math.Max(1, cap) : null;
            _held = _limit is not null ? 1 : 0;
        }

        /// <summary>在嵌套派发子代理等待期间让出当前槽位，返回后再重新领回（无上限时直接透传）。</summary>
        public async Task<T> YieldWhileWaitingAsync<T>(Func<Task<T>> work, CancellationToken ct)
        {
            if (_limit is not { } cap)
                return await work().ConfigureAwait(false);
            var yielded = Interlocked.Exchange(ref _held, 0) == 1;
            if (yielded) ProcessGate.Release();
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                if (yielded && Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
                {
                    try
                    {
                        await ProcessGate.AcquireAsync(cap, ct).ConfigureAwait(false);
                        if (Volatile.Read(ref _disposed) != 0)
                            ProcessGate.Release();
                        else
                            Interlocked.Exchange(ref _held, 1);
                    }
                    catch (OperationCanceledException) { }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_limit is null) return ValueTask.CompletedTask;
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            if (Interlocked.Exchange(ref _held, 0) == 1)
                ProcessGate.Release();
            return ValueTask.CompletedTask;
        }
    }

    public static async Task<Slot> EnterAsync(int? limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (limit is not { } cap) return Slot.Unlimited;
        cap = Math.Max(1, cap);
        await ProcessGate.AcquireAsync(cap, ct).ConfigureAwait(false);
        return new Slot(cap);
    }
}

/// <summary>运行时激活代次：Dispose 先撤销并取消在途调用，等待全部 lease 退出后再释放 CTS。</summary>
internal sealed class SubagentGeneration
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private int _pending;
    private bool _revoked;
    private bool _disposed;
    private bool _cancellationFinished;
    private TaskCompletionSource? _drained;

    public bool IsActive { get { lock (_gate) return !_revoked && !_disposed; } }
    internal bool IsDisposed { get { lock (_gate) return _disposed; } }

    public bool TryEnter(out CancellationToken token)
    {
        lock (_gate)
        {
            if (_revoked || _disposed) { token = default; return false; }
            _pending++;
            token = _cts.Token;
            return true;
        }
    }

    public void Revoke()
    {
        CancellationTokenSource? cts = null;
        lock (_gate)
        {
            if (_revoked) return;
            _revoked = true;
            if (!_disposed) cts = _cts;
        }
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally
        {
            TaskCompletionSource? drained = null;
            lock (_gate)
            {
                _cancellationFinished = true;
                if (_pending == 0) { DisposeLocked(); drained = _drained; }
            }
            drained?.TrySetResult();
        }
    }

    public Task DrainAsync(CancellationToken cancellationToken)
    {
        Task drained;
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            if (_pending == 0 && _cancellationFinished) { DisposeLocked(); return Task.CompletedTask; }
            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = _drained.Task;
        }
        return drained.WaitAsync(cancellationToken);
    }

    public void Exit()
    {
        TaskCompletionSource? drained = null;
        lock (_gate)
        {
            if (_pending <= 0) return;
            _pending--;
            if (_pending != 0 || !_revoked || !_cancellationFinished || _disposed) return;
            DisposeLocked();
            drained = _drained;
            _drained = null;
        }
        drained?.TrySetResult();
    }

    private void DisposeLocked()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Dispose();
    }
}
