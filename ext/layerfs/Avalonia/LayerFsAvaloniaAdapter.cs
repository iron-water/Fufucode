using Fufucode.App.Features.Plugins;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.LayerFs;

/// <summary>
/// LayerFS 工作区的 Avalonia 视图适配器：向宿主挂载 <see cref="LayerFsPage"/> 并在卸载时清理客户端资源。
/// </summary>
public sealed class LayerFsAvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => LayerFsPluginPackage.PluginId;
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var root = LayerFsPluginPackage.ResolveDataRoot(scope.Context);
        LayerFsPage? current = null;

        var pageView = new PluginPageView(
            "layerfs",
            "LayerFS",
            "Branch",
            PluginId,
            () =>
            {
                current = new LayerFsPage(scope.Context.PackageDirectory, root);
                return current;
            },
            path => current?.SetProject(path),
            onDetached: () =>
            {
                current?.Dispose();
                current = null;
            });

        scope.AddPage(pageView.Contribution);
        scope.OnDispose(() =>
        {
            current?.Dispose();
            current = null;
        });

        return Task.CompletedTask;
    }
}
