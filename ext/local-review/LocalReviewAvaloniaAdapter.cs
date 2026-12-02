using Fufucode.App.Features.Plugins;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.LocalReview;

/// <summary>可选本地审查页的 Avalonia 视图适配器；页面实现仍由宿主组合根提供。</summary>
public sealed class LocalReviewAvaloniaAdapter : IPluginViewAdapter
{
    public System.Collections.Generic.IReadOnlyList<System.Type> Optional => [typeof(ILocalReviewPageFactory)];
    public string PluginId => "workspace.local-review";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var factory = scope.Context.GetService<ILocalReviewPageFactory>()
            ?? throw new InvalidOperationException("宿主没有提供本地审查页面工厂。");

        scope.AddPage(new PluginPageContribution(
            PageId: "local-review",
            Title: "本地审查",
            IconKey: "ShieldCheckmark",
            ModuleId: PluginId,
            CreateView: () => factory.CreatePage()));

        return Task.CompletedTask;
    }
}
