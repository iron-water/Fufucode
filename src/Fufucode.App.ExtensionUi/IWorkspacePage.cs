using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;

namespace Fufucode.App.Features.Extensions;

/// <summary>
/// 停靠区工作页的宿主契约。内置页（浏览器、终端、资料库）直接实现；
/// 扩展页面可以实现它，也可以只返回控件，由 <see cref="ControlWorkspacePage"/> 包装。
/// </summary>
public interface IWorkspacePage : IDisposable
{
    /// <summary>页面标识，与 <see cref="ExtensionPage.PageId"/> 一致。</summary>
    string PageId { get; }

    /// <summary>可放入停靠页的内容控件。</summary>
    Control View { get; }

    /// <summary>页面可见性或能力变化（例如选中页签、是否有选区）。</summary>
    event EventHandler? StateChanged;

    bool IsVisible { get; }
    void Show();
    void Hide();

    /// <summary>切换项目；页面按项目路径保留自己的页面状态。</summary>
    void SetProject(string? projectPath, bool useMock);

    /// <summary>终端作用域快捷键匹配；没有该概念的可选页面返回 null。</summary>
    Func<string, KeyEventArgs, bool>? ShortcutMatches { get; set; }

    /// <summary>把当前快捷键绑定写进页面提示。</summary>
    void UpdateShortcutLabels(Func<string, string> binding);

    bool HasTabs { get; }
    bool HasRunningTab { get; }
    bool HasOutputSelection { get; }

    /// <summary>页面内的命令输入框；用于“复制或中断”快捷键在文本选择时放行编辑器复制。</summary>
    Control? CommandInput { get; }

    Task CopySelectionAsync();
    Task PasteToDraftAsync();
    void FindOutput();
    void ReturnToBottom();
    Task CopyOrInterruptAsync();
    void Interrupt();
    void CreateTerminal();
    Task CloseSelectedAsync();
}

/// <summary>把裸控件包装成工作页契约；放置与布局由宿主停靠区负责，项目切换由扩展自己订阅。</summary>
public sealed class ControlWorkspacePage(string pageId, Control view) : IWorkspacePage
{
    public string PageId { get; } = pageId;
    public Control View { get; } = view;
    public bool IsVisible { get; private set; } = true;

    public event EventHandler? StateChanged { add { } remove { } }

    public void Show() => IsVisible = true;
    public void Hide() => IsVisible = false;
    public void SetProject(string? projectPath, bool useMock) { }

    public Func<string, KeyEventArgs, bool>? ShortcutMatches { get; set; }
    public void UpdateShortcutLabels(Func<string, string> binding) { }
    public bool HasTabs => false;
    public bool HasRunningTab => false;
    public bool HasOutputSelection => false;
    public Control? CommandInput => null;
    public Task CopySelectionAsync() => Task.CompletedTask;
    public Task PasteToDraftAsync() => Task.CompletedTask;
    public void FindOutput() { }
    public void ReturnToBottom() { }
    public Task CopyOrInterruptAsync() => Task.CompletedTask;
    public void Interrupt() { }
    public void CreateTerminal() { }
    public Task CloseSelectedAsync() => Task.CompletedTask;

    public void Dispose()
    {
        if (View is IDisposable disposable) disposable.Dispose();
    }
}
