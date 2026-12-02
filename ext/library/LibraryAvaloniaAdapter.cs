using Fufucode.App.Features.Plugins;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Library;

/// <summary>可选资料库页的 Avalonia 视图适配器；页面实现仍由宿主组合根提供。</summary>
public sealed class LibraryAvaloniaAdapter : IPluginViewAdapter
{
    public System.Collections.Generic.IReadOnlyList<System.Type> Optional => [typeof(ILibraryPageFactory)];
    public string PluginId => "workspace.library";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var factory = scope.Context.GetService<ILibraryPageFactory>()
            ?? throw new InvalidOperationException("宿主没有提供资料库页面工厂。");

        scope.AddPage(new PluginPageContribution(
            PageId: "library",
            Title: "资料库",
            IconKey: "Folder",
            ModuleId: PluginId,
            CreateView: () => factory.CreatePage()));

        return Task.CompletedTask;
    }
}
