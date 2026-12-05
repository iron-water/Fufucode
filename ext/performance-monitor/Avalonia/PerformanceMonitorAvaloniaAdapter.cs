using Avalonia.Controls;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.PerformanceMonitor;

/// <summary>
/// 性能监控插件的 Avalonia 视图适配器：向宿主挂载 <see cref="PerfDockPage"/> 并注册设置宿主桥。
/// </summary>
public sealed class PerformanceMonitorAvaloniaAdapter : IPluginViewAdapter
{
    public System.Collections.Generic.IReadOnlyList<System.Type> Optional => [typeof(IPerfHostServices), typeof(IPerfContextSource)];
    public string PluginId => PerformanceMonitorPluginPackage.PluginId;
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        if (!PerformanceMonitorPluginPackage.TryGetActivationState(scope, out var state))
            return Task.CompletedTask;

        var bridge = ResolveBridge(scope.Context);
        var contextSource = scope.Context.GetService<IPerfContextSource>();
        if (bridge is null)
            return Task.CompletedTask;

        if (!state.OwnsSink)
        {
            PerfDockPage? fallback = null;
            var remote = PerfTracer.Sink as IPerfDataSource;
            scope.AddPage(new PluginPageContribution(
                PageId: PerformanceMonitorPluginPackage.PageId,
                Title: "性能",
                IconKey: "Speedometer",
                ModuleId: PerformanceMonitorPluginPackage.PluginId,
                CreateView: () => (fallback ??= new PerfDockPage(state.Recorder, state.DataRoot, remote, contextSource)).Content,
                DetachView: _ =>
                {
                    fallback?.Dispose();
                    fallback = null;
                }));
            scope.OnDispose(() =>
            {
                fallback?.Dispose();
                fallback = null;
            });
            return Task.CompletedTask;
        }

        PerfDockPage? page = null;
        Control CreateContent()
        {
            page ??= new PerfDockPage(state.Recorder, state.DataRoot, contextSource: contextSource);
            return page.Content;
        }

        var host = new PerfPageHost(state.Recorder, state.DataRoot, CreateContent);
        bridge.RegisterSettings(host);

        scope.AddPage(new PluginPageContribution(
            PageId: PerformanceMonitorPluginPackage.PageId,
            Title: "性能",
            IconKey: "Speedometer",
            ModuleId: PerformanceMonitorPluginPackage.PluginId,
            CreateView: CreateContent,
            DetachView: _ =>
            {
                page?.Dispose();
                page = null;
            }));

        scope.OnDispose(() =>
        {
            bridge.RegisterSettings(null);
            page?.Dispose();
            page = null;
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// 取宿主服务。宿主类型不可用（例如无界面测试环境缺少 Avalonia 程序集）时退化为 null。
    /// </summary>
    private static IPerfHostBridge? ResolveBridge(PluginPackageContext context)
    {
        try { return context.GetService<IPerfHostServices>()?.Bridge ?? PerfHostAccess.Bridge; }
        catch (Exception error) when (error is TypeLoadException or FileNotFoundException or FileLoadException
                                         or MissingMethodException)
        {
            return null;
        }
    }
}
