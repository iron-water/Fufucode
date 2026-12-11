using Avalonia.Controls;

namespace FuFuCode.App.Features.Extensions;

/// <summary>
/// 扩展弹出的模态对话框经宿主展示，从而继承宿主当前皮肤与对话框底色。
/// 宿主启动时设置 <see cref="Presenter"/>；未设置（例如扩展单独测试）时退回普通模态窗口。
/// </summary>
public static class HostDialogs
{
    /// <summary>宿主提供的展示实现：参数为对话框与所有者窗口，返回 <see cref="Window.Close(object)"/> 的结果。</summary>
    public static Func<Window, Window, Task<object?>>? Presenter { get; set; }

    public static async Task<T> ShowAsync<T>(Window dialog, Window owner)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(owner);
        var result = Presenter is { } presenter
            ? await presenter(dialog, owner).ConfigureAwait(true)
            : await dialog.ShowDialog<object?>(owner).ConfigureAwait(true);
        return result is T value ? value : default!;
    }
}
