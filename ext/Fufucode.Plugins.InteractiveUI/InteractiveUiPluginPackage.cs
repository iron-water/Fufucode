using System;
using Fufucode.App.Features.Plugins;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.InteractiveUI;

/// <summary>
/// 交互增强插件入口：声明 <c>ui</c> 围栏语言，把 JSONL 描述的组件渲染成原生控件。
/// 插件只依赖宿主契约，不引用聊天页类型。
/// </summary>
public sealed class InteractiveUiPluginPackage : IPluginPackage
{
    public string Id => "chat.interactive-ui";

    public string Version => "1.0.0";

    public IPluginToolHandler? CreateToolHandler(PluginPackageContext context) => null;

    /// <summary>额外组件类型（chart、table 等）由其它插件登记到宿主的界面扩展表，这里按需读取。</summary>
    public PluginContentContribution? CreateContentContribution(PluginPackageContext context) =>
        new("ui", content => new WidgetsView(content, context.GetService<UiExtensionRegistry>()));
}
