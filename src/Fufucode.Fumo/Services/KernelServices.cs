namespace Fufucode.Core.Services;

/// <summary>注册和撤回按事务串行，调用走已发布快照；作用域实例决定隔离范围。</summary>
public sealed class KernelServices : IAsyncDisposable
{
    private sealed class Node(ServiceModule module, long order)
    {
        internal long Order => order;
        internal ServiceModule Module => module;
        internal Dictionary<Type, Node[]> Inputs = [];
        internal ServiceLifetime? Life;
        internal string? Error;
        internal ModuleState State;
    }
    private readonly SemaphoreSlim _change = new(1);
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
    private volatile Dictionary<Type, (object Value, ServiceLifetime Lifetime)[]> _snapshot = [];
    private volatile ModuleStatus[] _status = [];
    private bool _disposed;
    private long _order;
    public KernelEventBus Events { get; } = new();
    public IReadOnlyList<ModuleStatus> Status => _status;
    public T? Get<T>() where T : class => (T?)Get(typeof(T));
    public object? Get(Type contract) => _snapshot.TryGetValue(contract, out var entries) && entries.Length > 0 ? entries[^1].Value : null;
    public IReadOnlyList<T> All<T>() where T : class => _snapshot.TryGetValue(typeof(T), out var entries) ? entries.Select(e => (T)e.Value).ToArray() : [];
    public async ValueTask<TResult> Call<T, TResult>(Func<T, CancellationToken, ValueTask<TResult>> invoke, CancellationToken ct = default) where T : class
    {
        if (!_snapshot.TryGetValue(typeof(T), out var providers) || providers.Length == 0) throw new InvalidOperationException("服务未就绪：" + typeof(T));
        var (value, life) = providers[^1]; using var lease = life.Lease();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(life.Token, ct);
        return await invoke((T)value, linked.Token).ConfigureAwait(false);
    }
    /// <summary>提供一项宿主服务；调用方持有返回的句柄，撤回它即撤回服务。</summary>
    public ValueTask<IAsyncDisposable> ProvideAsync<T>(T value, CancellationToken ct = default) where T : class => RegisterAsync(new("host:" + typeof(T).Name + ":" + Guid.NewGuid().ToString("N"),
        [new(typeof(T))], [], [], (s, _) => { s.Provide(value); return ValueTask.CompletedTask; }), ct);

    public async ValueTask<IAsyncDisposable> RegisterAsync(ServiceModule module, CancellationToken ct = default)
    {
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var node = new Node(module, ++_order); _nodes.Add(module.Id, node);
            try { Validate(); } catch { _nodes.Remove(module.Id); throw; }
            await Reconcile();
            return new AsyncCleanup(() => Remove(module.Id));
        }
        finally { _change.Release(); }
    }
    private Node[] Candidates(Type contract) => _nodes.Values.Where(n => n.Module.Provides.Any(s => s.Contract == contract)).OrderBy(n => n.Module.Priority).ThenBy(n => n.Order).ToArray();
    private static IEnumerable<Type> Depends(Node n) => n.Module.Requires.Concat(n.Module.Optional).Distinct();
    private void Validate()
    {
        foreach (var slots in _nodes.Values.SelectMany(n => n.Module.Provides).GroupBy(s => s.Contract))
            if (slots.Select(s => s.Cardinality).Distinct().Count() != 1) throw new ArgumentException("服务基数冲突：" + slots.Key);
        HashSet<Node> visiting = [], seen = [];
        void Visit(Node n)
        {
            if (seen.Contains(n)) return;
            if (!visiting.Add(n)) throw new InvalidOperationException("循环服务依赖：" + n.Module.Id);
            foreach (var dependency in Depends(n).SelectMany(Candidates)) Visit(dependency);
            visiting.Remove(n); seen.Add(n);
        }
        foreach (var n in _nodes.Values) Visit(n);
    }
    private Node[] Resolve(Type type)
    {
        var available = Candidates(type).Where(n => n.State == ModuleState.Active).ToArray();
        if (available.Length == 0) return [];
        return available[^1].Module.Provides.Single(s => s.Contract == type).Cardinality == ServiceCardinality.Exclusive ? [available[^1]] : available;
    }
    private async ValueTask Stop(Node node)
    {
        if (node.Life is null) return;
        foreach (var child in _nodes.Values.Where(n => n.Life is not null && n.Inputs.Values.Any(inputs => inputs.Contains(node))).ToArray()) await Stop(child);
        node.State = ModuleState.Releasing; Publish(); Events.Publish(new ServiceTransition(node.Module.Id, "releasing"), persist: true);
        await node.Life.DisposeAsync().ConfigureAwait(false);
        node.Life = null; node.Inputs.Clear(); node.State = ModuleState.Waiting; Publish();
        Events.Publish(new ServiceTransition(node.Module.Id, "waiting"), persist: true);
    }
    private async ValueTask Reconcile()
    {
        HashSet<Node> failed = [];
        bool changed;
        do
        {
            changed = false;
            foreach (var n in _nodes.Values)
            {
                var inputs = Depends(n).ToDictionary(t => t, Resolve);
                if (n.Life is not null && inputs.Any(p => !p.Value.SequenceEqual(n.Inputs[p.Key]))) { await Stop(n); changed = true; }
                if (n.Life is not null || failed.Contains(n) || n.Module.Requires.Any(t => inputs[t].Length == 0)) continue;
                var life = new ServiceLifetime(n.Module.Provides, inputs.ToDictionary(p => p.Key, p => p.Value.Select(v => v.Life!.Instance(p.Key)).ToArray()), Events);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(life.Token); timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await n.Module.Activate(life, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                    foreach (var declared in n.Module.Provides) _ = life.Instance(declared.Contract);
                    n.Inputs = inputs; n.Life = life; n.Error = null; n.State = ModuleState.Active; changed = true;
                }
                catch (Exception e) { n.Error = e.Message; failed.Add(n); await life.DisposeAsync(); }
                Publish();
                Events.Publish(new ServiceTransition(n.Module.Id, n.State.ToString(), n.Error), persist: true);
            }
        } while (changed);
        Publish();
    }
    private void Publish()
    {
        _snapshot = _nodes.Values.SelectMany(n => n.Module.Provides).Select(s => s.Contract).Distinct().ToDictionary(t => t,
            t => Resolve(t).Select(n => (n.Life!.Instance(t), n.Life)).ToArray());
        _status = _nodes.Values.Select(n => new ModuleStatus(n.Module.Id, n.State, n.Error)).ToArray();
    }
    private async ValueTask Remove(string id)
    {
        await _change.WaitAsync().ConfigureAwait(false);
        try { if (_nodes.TryGetValue(id, out var n)) { await Stop(n); _nodes.Remove(id); await Reconcile(); } }
        finally { _change.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await _change.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; foreach (var n in _nodes.Values.Reverse()) await Stop(n); _nodes.Clear(); Publish(); }
        finally { _change.Release(); }
    }
}
