using Fufucode.App.Features.Extensions;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.PerformanceMonitor;

/// <summary>性能监控的 App 部件：性能停靠页，并向宿主发布 <see cref="IPerfMonitor"/>（设置页、诊断动作、异常摘要）。</summary>
public sealed class PerformanceMonitorAppExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(IPerfContextSource)];

    public IReadOnlyList<Type> Provides => [typeof(IPerfMonitor)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var recorder = PerfTracer.Sink as PerfRecorder
            ?? throw new InvalidOperationException("性能记录器未就绪。");
        var dataRoot = scope.Context.DataRoot;
        var contextSource = scope.Get<IPerfContextSource>();
        scope.Provide<IPerfMonitor>(new PerfPageHost(recorder, dataRoot));
        scope.AddPage(new ExtensionPage("perf", "性能", "Speedometer", () => new PerfDockPage(recorder, dataRoot, contextSource)));
        return Task.CompletedTask;
    }
}
