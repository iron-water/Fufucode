using Fufucode.App.Features.Plugins;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Browser;

/// <summary>
/// 可选内置浏览器页的 Avalonia 视图适配器。页面实现仍由宿主提供（WebView2、设置桥、聊天引用都在 App），
/// 插件只声明适配器入口和页面贡献；未安装时宿主不会创建浏览器页。
/// </summary>
public sealed class BrowserAvaloniaAdapter : IPluginViewAdapter
{
    public System.Collections.Generic.IReadOnlyList<System.Type> Optional => [typeof(IBrowserPageFactory)];
    public string PluginId => "workspace.browser";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var factory = scope.Context.GetService<IBrowserPageFactory>()
            ?? throw new InvalidOperationException("宿主没有提供浏览器页面工厂。");

        scope.AddPage(new PluginPageContribution(
            PageId: "browser",
            Title: "浏览器",
            IconKey: "Globe",
            ModuleId: PluginId,
            CreateView: () => factory.CreatePage()));

        return Task.CompletedTask;
    }
}
