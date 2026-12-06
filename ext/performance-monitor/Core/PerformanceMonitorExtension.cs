using System.Globalization;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.PerformanceMonitor;

/// <summary>
/// 性能监控无头部件：把 <see cref="PerfRecorder"/> 装为进程追踪接收端并订阅宿主采样，
/// 登记声明式设置与数据面板；停用时卸下接收端。端部件经 <see cref="PerfTracer.Sink"/> 取同一个记录器。
/// </summary>
public sealed class PerformanceMonitorExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var dataRoot = scope.Context.DataRoot;
        var perfDirectory = Path.Combine(dataRoot, "perf");
        var recorder = new PerfRecorder(PerfSettings.Load(perfDirectory), perfDirectory);
        try { PerfTracer.Attach(recorder, recorder); }
        catch
        {
            recorder.Dispose();
            throw;
        }
        PerfHostSamples.Subscribe(new HostSampleSink(perfDirectory, recorder));
        scope.OnDispose(() =>
        {
            PerfHostSamples.Subscribe(null);
            PerfTracer.Detach(recorder);
            recorder.Dispose();
            return ValueTask.CompletedTask;
        });

        PerfSettings ReadSettings() => recorder.Settings;

        void UpdateSettings(Func<PerfSettings, PerfSettings> transform) =>
            recorder.ApplySettings(transform(ReadSettings()).Normalize());

        scope.AddSettings(new ExtensionSettingsSection(
            "performance.monitor",
            "性能监控",
            [
                new ExtensionSettingField(
                    Key: "mode",
                    Label: "采集模式",
                    Kind: ExtensionSettingKind.Choice,
                    ReadValue: () => ReadSettings().Mode,
                    WriteValueAsync: (value, _) =>
                    {
                        var mode = value?.Trim().ToLowerInvariant() switch
                        {
                            "off" => "off",
                            "detailed" or "verbose" => "detailed",
                            _ => "standard",
                        };
                        UpdateSettings(current => current with { Mode = mode });
                        return ValueTask.CompletedTask;
                    },
                    Choices: ["off", "standard", "detailed"]),
                new ExtensionSettingField(
                    Key: "captureCommandText",
                    Label: "记录命令文本",
                    Kind: ExtensionSettingKind.Toggle,
                    ReadValue: () => ReadSettings().CaptureCommandText ? "true" : "false",
                    WriteValueAsync: (value, _) =>
                    {
                        var capture = bool.TryParse(value, out var parsed)
                            ? parsed
                            : string.Equals(value?.Trim(), "on", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(value?.Trim(), "1", StringComparison.Ordinal);
                        UpdateSettings(current => current with { CaptureCommandText = capture });
                        return ValueTask.CompletedTask;
                    }),
                new ExtensionSettingField(
                    Key: "retentionDays",
                    Label: "数据保留天数",
                    Kind: ExtensionSettingKind.Number,
                    ReadValue: () => ReadSettings().RetentionDays.ToString(CultureInfo.InvariantCulture),
                    WriteValueAsync: (value, _) =>
                    {
                        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var days))
                            throw new ArgumentException("保留天数必须是有效数字。");
                        UpdateSettings(current => current with { RetentionDays = (int)Math.Round(days) });
                        return ValueTask.CompletedTask;
                    },
                    Min: 0,
                    Max: 365,
                    Step: 1),
            ]));

        scope.AddPanel(new ExtensionPanel(
            "performance.overview",
            "性能监控",
            () =>
            {
                var currentSettings = ReadSettings();
                var sampleCount = recorder.Ring.TotalWritten;
                var anomalies = recorder.Anomalies();
                var rows = anomalies
                    .Take(8)
                    .Select(a => $"{a.TimestampUtc.ToLocalTime():HH:mm:ss} [{a.Rule}] {a.SpanName} {a.ValueMs:0.#}ms {Redactor.Text(a.Detail)}")
                    .ToArray();
                return new ExtensionPanelSnapshot(
                    "性能监控",
                    [
                        new ExtensionPanelMetric("采样数", sampleCount.ToString("N0", CultureInfo.InvariantCulture)),
                        new ExtensionPanelMetric("异常数", anomalies.Count.ToString("N0", CultureInfo.InvariantCulture)),
                        new ExtensionPanelMetric("模式", currentSettings.Mode),
                        new ExtensionPanelMetric("命令捕获", currentSettings.CaptureCommandText ? "开启" : "关闭"),
                    ],
                    rows,
                    [
                        new ExtensionPanelAction("export", "导出诊断包", _ =>
                        {
                            var exported = PerfDiagnosticExporter.Export(recorder, dataRoot);
                            return ValueTask.FromResult("已导出：" + exported);
                        }),
                        new ExtensionPanelAction("clear", "清空记录", _ =>
                        {
                            recorder.Clear();
                            return ValueTask.FromResult("已清空性能记录。");
                        }),
                    ]);
            }));

        return Task.CompletedTask;
    }

    /// <summary>宿主样本 → JSONL：每 2 秒若干行，直接同步追加；与页面和异步写入器解耦。</summary>
    private sealed class HostSampleSink(string directory, PerfRecorder recorder) : IPerfHostSampleSink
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
                    File.AppendAllText(Path.Combine(directory, $"host-{DateTime.UtcNow:yyyyMMdd}.jsonl"),
                        System.Text.Json.JsonSerializer.Serialize(sample, PerfHostSampleJsonContext.Default.PerfHostSample) + "\n");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 磁盘不可写：放弃本样本，不影响运行。
            }
        }
    }
}
