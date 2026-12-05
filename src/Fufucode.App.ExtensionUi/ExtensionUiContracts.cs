using Fufucode.Core.Extensions;

namespace Fufucode.App.Features.Extensions;

/// <summary>
/// 扩展贡献的停靠工作页。<see cref="Create"/> 可返回 <see cref="IWorkspacePage"/> 或裸控件；
/// 宿主每次打开调用一次，页面关闭或扩展停用时释放。
/// </summary>
public sealed record ExtensionPage(string PageId, string Title, string IconKey, Func<object> Create);

/// <summary>消息正文里的富内容：聊天渲染遇到 <see cref="FenceLanguage"/> 围栏时交给扩展创建控件。</summary>
public sealed record ExtensionContent(string FenceLanguage, Func<ExtensionContentContext, object> Create);

/// <summary>
/// 富内容渲染上下文。Submit 把文本作为新的用户消息发给当前会话并返回是否被接受；InsertDraft 只填进输入框。
/// </summary>
public sealed record ExtensionContentContext(
    string Language,
    string Payload,
    Func<string, Task<bool>> Submit,
    Action<string> InsertDraft);

/// <summary>扩展贡献的聊天输入栏工具。</summary>
public sealed record ExtensionComposer(string MenuText, Func<ExtensionComposerContext, Task> ExecuteAsync);

public sealed record ExtensionComposerContext(
    object Owner,
    bool SupportsImages,
    Func<string, Task> AttachImageAsync,
    Func<object, Task<bool>> ShowDialogAsync,
    Action<string>? Notify = null);

/// <summary>App 端挂载点：宿主启动扩展运行时前登记这些实例，扩展经作用域贡献。</summary>
public static class AppExtensionScopeExtensions
{
    public static void AddPage(this IExtensionScope scope, ExtensionPage page) => scope.Contribute(page);

    public static void AddContent(this IExtensionScope scope, ExtensionContent content) => scope.Contribute(content);

    public static void AddComposer(this IExtensionScope scope, ExtensionComposer composer) => scope.Contribute(composer);

    /// <summary>文件预览、会话导出格式、交互组件类型。</summary>
    public static UiExtensionRegistry Ui(this IExtensionScope scope) => scope.Require<UiExtensionRegistry>();
}
