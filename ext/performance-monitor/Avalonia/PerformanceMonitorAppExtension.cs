using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Diagnostics.Perf;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.PerformanceMonitor;

/// <summary>性能监控的 App 部件：性能停靠页，并向宿主发布 <see cref="IPerfMonitor"/>（设置页、诊断动作、异常摘要）。</summary>
public sealed class PerformanceMonitorAppExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(IPerfContextSource)];

    public IReadOnlyList<Type> Provides => [typeof(IPerfMonitor)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var dataRoot = scope.Context.DataRoot;
        PerfRecorder recorder;
        if (PerfTracer.Sink is PerfRecorder existing)
        {
            recorder = existing;
        }
        else
        {
            // 桌面端仅加载 faces.app（fumo 无头部件已统一由 FumoHost 承载），
            // 本进程仍需独立采样 UI 线程与启动里程碑，写入独立前缀避免与宿主 JSONL 锁冲突。
            var perfDirectory = Path.Combine(dataRoot, "perf");
            recorder = new PerfRecorder(PerfSettings.Load(perfDirectory), perfDirectory, filePrefix: "perf-app");
            try { PerfTracer.Attach(recorder, recorder); }
            catch
            {
                recorder.Dispose();
                throw;
            }
            PerfHostSamples.Subscribe(new AppHostSampleSink(perfDirectory, recorder));
            scope.OnDispose(() =>
            {
                PerfHostSamples.Subscribe(null);
                PerfTracer.Detach(recorder);
                recorder.Dispose();
                return ValueTask.CompletedTask;
            });
        }

        var contextSource = scope.Get<IPerfContextSource>();
        scope.Provide<IPerfMonitor>(new PerfPageHost(recorder, dataRoot));
        scope.AddPage(new ExtensionPage("perf", "性能", "Speedometer", () => new PerfDockPage(recorder, dataRoot, contextSource)));
        return Task.CompletedTask;
    }

    private sealed class AppHostSampleSink(string directory, PerfRecorder recorder) : IPerfHostSampleSink
    {
        private readonly object _gate = new();

        public void Publish(PerfHostSample sample)
        {
            recorder.AddHostSample(sample);
            try
            {
                lock (_gate)
                {
                    Directory.CreateDirectory(directory);
                    File.AppendAllText(Path.Combine(directory, $"host-app-{DateTime.UtcNow:yyyyMMdd}.jsonl"),
                        System.Text.Json.JsonSerializer.Serialize(sample, PerfHostSampleJsonContext.Default.PerfHostSample) + "\n");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
