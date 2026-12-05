using Fufucode.App.Features.Extensions;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.LayerFs;

/// <summary>LayerFS 的 App 部件：工作区页面，跟随宿主当前项目。</summary>
public sealed class LayerFsAppExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var context = scope.Context;
        scope.AddPage(new ExtensionPage("layerfs", "LayerFS", "Branch", () =>
        {
            var page = new LayerFsPage(context.Directory, context.DataDirectory);
            page.SetProject(context.Project.Path);
            void Follow(string? path) => Avalonia.Threading.Dispatcher.UIThread.Post(() => page.SetProject(path));
            context.Project.Changed += Follow;
            page.DetachedFromVisualTree += (_, _) => context.Project.Changed -= Follow;
            return page;
        }));
        return Task.CompletedTask;
    }
}
