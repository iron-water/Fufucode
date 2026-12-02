using System.Threading.Channels;

namespace Fufucode.Core.Services;

/// <summary>每个订阅独立排队；发布不等待接收者，同一发布序列在每个订阅上保持顺序。</summary>
public sealed class KernelEventBus
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Type, List<Action<object>>> _subscriptions = [];
    public event Action<Exception>? Faulted;
    public event Action<Type, object>? PersistentEvent;

    public void Publish<T>(T value, bool persist = false) where T : notnull
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(typeof(T), out var sinks)) foreach (var sink in sinks) sink(value);
            if (persist) PersistentEvent?.Invoke(typeof(T), value);
        }
    }

    public IAsyncDisposable On<T>(Func<T, CancellationToken, ValueTask> handler) where T : notnull
    {
        var queue = Channel.CreateUnbounded<T>(new() { SingleReader = true, AllowSynchronousContinuations = false });
        var cancel = new CancellationTokenSource();
        void Send(object value) => queue.Writer.TryWrite((T)value);
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(typeof(T), out var list)) _subscriptions[typeof(T)] = list = [];
            list.Add(Send);
        }
        var worker = Task.Run(async () =>
        {
            await foreach (var value in queue.Reader.ReadAllAsync())
            {
                if (cancel.IsCancellationRequested) break;
                try { await handler(value, cancel.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
                catch (Exception e) { Faulted?.Invoke(e); }
            }
        });
        return new AsyncCleanup(async () =>
        {
            lock (_gate)
            {
                var list = _subscriptions[typeof(T)]; list.Remove(Send);
                if (list.Count == 0) _subscriptions.Remove(typeof(T));
            }
            queue.Writer.TryComplete(); await cancel.CancelAsync();
            try { await worker.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            finally { if (worker.IsCompleted) cancel.Dispose(); else _ = worker.ContinueWith(_ => cancel.Dispose(), TaskScheduler.Default); }
        });
    }
}

internal sealed class AsyncCleanup(Func<ValueTask> cleanup) : IAsyncDisposable
{
    private Func<ValueTask>? _cleanup = cleanup;
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _cleanup, null)?.Invoke() ?? ValueTask.CompletedTask;
}
