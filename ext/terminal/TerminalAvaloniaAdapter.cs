using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Terminal;

/// <summary>交互终端插件的 Avalonia 视图适配器，由宿主插件管理器按 manifest 动态实例化。</summary>
public sealed class TerminalAvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => "workspace.terminal";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var dataRoot = PageDataRoot(scope.Context);
        TerminalDockPage? created = null;

        scope.AddPage(new PluginPageContribution(
            PageId: "terminal",
            Title: "终端",
            IconKey: "Terminal",
            ModuleId: PluginId,
            CreateView: () => created = new TerminalDockPage(dataRoot),
            DetachView: view =>
            {
                if (view is IDisposable disposable) disposable.Dispose();
                if (ReferenceEquals(created, view)) created = null;
            }));

        scope.OnDispose(() =>
        {
            created?.Dispose();
            created = null;
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// 插件自己的设置目录。优先使用宿主提供的 <see cref="PluginPackageContext.DataRoot"/>；
    /// 无法判定时回退到包目录上两级或包目录本身。
    /// </summary>
    private static string PageDataRoot(PluginPackageContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.DataRoot)) return context.DataRoot;
        var package = Path.GetFullPath(context.PackageDirectory);
        var plugins = Path.GetDirectoryName(package);
        var root = plugins is null ? null : Path.GetDirectoryName(plugins);
        return string.IsNullOrEmpty(root) ? package : root;
    }
}
