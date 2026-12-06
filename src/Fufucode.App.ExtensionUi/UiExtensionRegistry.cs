using System.Text.Json;
using Avalonia.Controls;
using Fufucode.App.Features.FilePreview;

namespace Fufucode.App.Features.Extensions;

/// <summary>会话导出的一条消息。</summary>
public sealed record SessionExportMessage(string Speaker, string Text, bool IsUser = false);

/// <summary>交给导出格式的会话内容：标题、元数据行与按时间排列的消息。</summary>
public sealed record SessionExportDocument(
    string Title,
    IReadOnlyList<(string Label, string Value)> Metadata,
    IReadOnlyList<SessionExportMessage> Messages);

/// <summary>扩展提供的会话导出格式。<see cref="Id"/> 为 <c>pdf</c> 时取代宿主内置的 PDF 排版。</summary>
public interface ISessionExportFormat
{
    /// <summary>格式标识，同时是文件扩展名（不含点），例如 <c>pdf</c>、<c>docx</c>。</summary>
    string Id { get; }

    void Write(Stream output, SessionExportDocument document);
}

/// <summary>
/// 扩展为 ```ui 交互组件提供的额外组件类型（例如 chart、table）。
/// 返回的控件由交互组件宿主放进带标签的一行；解析失败时抛出 <see cref="FormatException"/>，宿主显示为组件错误。
/// </summary>
public interface IContentWidgetRenderer
{
    string Kind { get; }

    Control Create(JsonElement element);
}

/// <summary>
/// 宿主提供给扩展的界面扩展点：文件预览、会话导出格式、交互组件类型。
/// 扩展在激活时登记，返回的句柄在停用时释放即撤回；宿主每次使用时读取当前登记，不缓存扩展对象。
/// 同一扩展点、同一标识后登记者优先，撤回后恢复先前的登记。
/// </summary>
public sealed class UiExtensionRegistry
{
    private readonly object _gate = new();
    private readonly List<IFilePreviewPlugin> _filePreviews = [];
    private readonly List<ISessionExportFormat> _exports = [];
    private readonly List<IContentWidgetRenderer> _widgets = [];

    /// <summary>任一扩展点的登记发生变化（宿主据此刷新菜单与动作）。</summary>
    public event EventHandler? Changed;

    public IDisposable AddFilePreview(IFilePreviewPlugin plugin) => Add(_filePreviews, plugin);

    public IDisposable AddSessionExport(ISessionExportFormat format) => Add(_exports, format);

    public IDisposable AddWidget(IContentWidgetRenderer renderer) => Add(_widgets, renderer);

    /// <summary>能处理该请求的已登记预览扩展；后登记者优先。</summary>
    public IFilePreviewPlugin? ResolveFilePreview(FilePreviewRequest request)
    {
        lock (_gate)
            for (var index = _filePreviews.Count - 1; index >= 0; index--)
                if (_filePreviews[index].CanHandle(request)) return _filePreviews[index];
        return null;
    }

    public IReadOnlyList<IFilePreviewPlugin> FilePreviews
    {
        get { lock (_gate) return _filePreviews.ToArray(); }
    }

    public ISessionExportFormat? FindSessionExport(string id)
    {
        lock (_gate)
            return _exports.LastOrDefault(format => string.Equals(format.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public IContentWidgetRenderer? FindWidget(string kind)
    {
        lock (_gate)
            return _widgets.LastOrDefault(renderer => string.Equals(renderer.Kind, kind, StringComparison.OrdinalIgnoreCase));
    }

    private IDisposable Add<T>(List<T> list, T item) where T : class
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate) list.Add(item);
        Changed?.Invoke(this, EventArgs.Empty);
        return new Registration(() =>
        {
            bool removed;
            lock (_gate) removed = list.Remove(item);
            if (removed) Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    private sealed class Registration(Action remove) : IDisposable
    {
        private Action? _remove = remove;
        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }
}
