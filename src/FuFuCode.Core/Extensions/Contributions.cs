namespace FuFuCode.Core.Extensions;

/// <summary>
/// 一个挂载点的实例登记表。运行时（全端挂载点）或端（端专属挂载点）创建并作为服务交给扩展；
/// 扩展经 <see cref="ExtensionScopeExtensions.Contribute{T}"/> 登记，作用域撤回时移除。
/// 同一扩展可登记多项；读取顺序为登记顺序。
/// </summary>
public sealed class Contributions<T> where T : class
{
    private readonly Lock _gate = new();
    private (string ExtensionId, T Item)[] _entries = [];

    /// <summary>登记或撤回后触发；可能在后台线程，且不在锁内。</summary>
    public event Action? Changed;

    public IReadOnlyList<T> Items => Array.ConvertAll(_entries, e => e.Item);

    public IReadOnlyList<(string ExtensionId, T Item)> Entries => _entries;

    public IReadOnlyList<T> For(string extensionId) =>
        _entries.Where(e => string.Equals(e.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase)).Select(e => e.Item).ToArray();

    public IDisposable Add(string extensionId, T item)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentNullException.ThrowIfNull(item);
        var entry = (extensionId, item);
        lock (_gate) _entries = [.. _entries, entry];
        Changed?.Invoke();
        return new Registration(this, entry);
    }

    private void Remove((string, T) entry)
    {
        bool removed;
        lock (_gate)
        {
            var index = Array.FindIndex(_entries, e => ReferenceEquals(e.Item, entry.Item2) && e.ExtensionId == entry.Item1);
            removed = index >= 0;
            if (removed) _entries = [.. _entries[..index], .. _entries[(index + 1)..]];
        }
        if (removed) Changed?.Invoke();
    }

    private sealed class Registration(Contributions<T> owner, (string, T) entry) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Remove(entry);
        }
    }
}
