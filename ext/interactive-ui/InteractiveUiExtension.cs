using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.InteractiveUI;

/// <summary>
/// 交互增强扩展（App 端）：声明 <c>ui</c> 围栏语言，把 JSONL 描述的组件渲染成原生控件。
/// 额外组件类型（chart、table 等）由其它扩展登记到宿主的界面扩展表，这里按需读取。
/// </summary>
public sealed class InteractiveUiExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var widgets = scope.Get<UiExtensionRegistry>();
        scope.AddContent(new ExtensionContent("ui", content => new WidgetsView(content, widgets)));
        return Task.CompletedTask;
    }
}
