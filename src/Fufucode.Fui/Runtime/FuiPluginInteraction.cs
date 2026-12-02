using Fufucode.Core.Plugins;

namespace Fufucode.Fui;

/// <summary>
/// 面向 FUI 宿主的插件运行时交互原语代理：
/// 已附着 <see cref="TuiController"/> 时转发到终端弹窗、提示与状态栏；
/// 无头或未附着时 fail-closed 返回 <c>null</c> / <c>false</c>。
/// </summary>
internal sealed class FuiPluginInteraction : IPluginInteraction
{
    internal interface ISink
    {
        Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct);
        Task<bool> ConfirmAsync(string title, string message, CancellationToken ct);
        Task<string?> InputAsync(string title, string? placeholder, string? initialValue, CancellationToken ct);
        Task<string?> EditAsync(string title, string? prefill, CancellationToken ct);
        void Notify(string message, PluginNoticeLevel level);
        void SetStatus(string key, string? text);
    }

    private readonly object _gate = new();
    private ISink? _sink;

    internal bool IsAttached
    {
        get { lock (_gate) return _sink is not null; }
    }

    internal void Attach(ISink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate) _sink = sink;
    }

    internal void Detach(ISink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            if (ReferenceEquals(_sink, sink))
                _sink = null;
        }
    }

    internal void DetachAll()
    {
        lock (_gate) _sink = null;
    }

    private ISink? CurrentSink()
    {
        lock (_gate) return _sink;
    }

    public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct = default)
    {
        if (options is null || options.Count == 0)
            return Task.FromResult<string?>(null);
        var sink = CurrentSink();
        if (sink is null)
            return Task.FromResult<string?>(null);
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<string?>(ct);
        return sink.SelectAsync(title, options, ct);
    }

    public Task<bool> ConfirmAsync(string title, string message, CancellationToken ct = default)
    {
        var sink = CurrentSink();
        if (sink is null)
            return Task.FromResult(false);
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<bool>(ct);
        return sink.ConfirmAsync(title, message, ct);
    }

    public Task<string?> InputAsync(string title, string? placeholder = null, string? initialValue = null,
        CancellationToken ct = default)
    {
        var sink = CurrentSink();
        if (sink is null)
            return Task.FromResult<string?>(null);
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<string?>(ct);
        return sink.InputAsync(title, placeholder, initialValue, ct);
    }

    public Task<string?> EditAsync(string title, string? prefill = null, CancellationToken ct = default)
    {
        var sink = CurrentSink();
        if (sink is null)
            return Task.FromResult<string?>(null);
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<string?>(ct);
        return sink.EditAsync(title, prefill, ct);
    }

    public void Notify(string message, PluginNoticeLevel level = PluginNoticeLevel.Info)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        CurrentSink()?.Notify(message, level);
    }

    public void SetStatus(string key, string? text)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        CurrentSink()?.SetStatus(key.Trim(), text);
    }
}
