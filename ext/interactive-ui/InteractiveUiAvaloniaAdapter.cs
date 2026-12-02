using Fufucode.App.Features.Plugins;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.InteractiveUI;

/// <summary>
/// 交互增强插件的 Avalonia 视图适配器：声明 <c>ui</c> 围栏语言，把 JSONL 描述的组件渲染成原生控件。
/// 额外组件类型（chart、table 等）由其它插件登记到宿主的界面扩展表，这里按需读取。
/// </summary>
public sealed class InteractiveUiAvaloniaAdapter : IPluginViewAdapter
{
    public System.Collections.Generic.IReadOnlyList<System.Type> Optional => [typeof(UiExtensionRegistry)];
    public string PluginId => "chat.interactive-ui";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var extensions = scope.Context.GetService<UiExtensionRegistry>();
        scope.AddContent(new PluginContentContribution(
            "ui",
            content => new WidgetsView(content, extensions)));

        return Task.CompletedTask;
    }
}
