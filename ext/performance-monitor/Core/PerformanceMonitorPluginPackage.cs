using System.Globalization;
using System.Runtime.CompilerServices;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.PerformanceMonitor;

/// <summary>
/// 性能监控无头核心插件包：
/// 安装进程级 <see cref="PerfRecorder"/> 与宿主采样接收端、注册声明式设置与数据面板，
/// 并在作用域释放时按引用计数安全卸载接收端（不含任何 Avalonia 依赖）。
/// </summary>
public sealed class PerformanceMonitorPluginPackage : IPluginPackage, IPerfPluginPackage
{
    public const string PluginId = "performance.monitor";
    public const string PageId = "perf";

    internal sealed record ActivationState(PerfRecorder Recorder, bool OwnsSink, string DataRoot);

    private static readonly object s_gate = new();
    private static readonly ConditionalWeakTable<IPluginScope, ActivationState> s_states = new();
    private static PerfRecorder? s_ownedRecorder;
    private static int s_instances;

    public string Id => PluginId;
    public string Version => "1.0.0";

    internal static bool TryGetActivationState(IPluginScope scope, out ActivationState state) =>
        s_states.TryGetValue(scope, out state!);

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var dataRoot = string.IsNullOrEmpty(scope.Context.DataRoot)
            ? Path.GetDirectoryName(scope.Context.PackageDirectory) ?? scope.Context.PackageDirectory
            : scope.Context.DataRoot;

        var settings = PerfSettings.Load(dataRoot);
        var perfDirectory = Path.Combine(dataRoot, "perf");
        var recorder = new PerfRecorder(settings, perfDirectory);

        if (PerfOwnership.TryInstall(recorder, recorder) is { } failure)
        {
            recorder.Dispose();
            throw new InvalidOperationException(failure);
        }

        var ownsSink = ReferenceEquals(PerfTracer.Sink, recorder);
        if (!ownsSink) recorder.Dispose();

        PerfRecorder activeRecorder;
        bool hasLiveLocalRecorder;
        lock (s_gate)
        {
            s_instances++;
            if (ownsSink)
            {
                s_ownedRecorder = recorder;
                PerfHostSamples.Subscribe(new HostSampleSink(perfDirectory, recorder));
            }
            activeRecorder = s_ownedRecorder ?? (PerfTracer.Sink as PerfRecorder) ?? recorder;
            hasLiveLocalRecorder = ownsSink || s_ownedRecorder is not null || PerfTracer.Sink is PerfRecorder;
        }

        var state = new ActivationState(activeRecorder, ownsSink, dataRoot);
        s_states.AddOrUpdate(scope, state);

        // 先入作用域清理栈，使后入栈的页面/适配器先于接收端卸载（LIFO）。
        scope.OnDispose(() =>
        {
            s_states.Remove(scope);
            PerfRecorder? toDispose = null;
            lock (s_gate)
            {
                if (s_instances > 0) s_instances--;
                if (s_instances > 0) return;
                if (s_ownedRecorder is not null)
                {
                    PerfHostSamples.Subscribe(null);
                    toDispose = s_ownedRecorder;
                    s_ownedRecorder = null;
                }
            }
            if (toDispose is not null)
            {
                PerfOwnership.TryUninstall(toDispose);
                toDispose.Dispose();
            }
        });

        PerfSettings ReadSettings() =>
            hasLiveLocalRecorder ? activeRecorder.Settings : PerfSettings.Load(dataRoot);

        void UpdateSettings(Func<PerfSettings, PerfSettings> transform)
        {
            var next = transform(ReadSettings()).Normalize();
            if (hasLiveLocalRecorder) activeRecorder.ApplySettings(next);
            else next.Save(dataRoot);
        }

        scope.AddSettingsSection(new PluginSettingsSection(
            PluginId,
            "performance.monitor",
            "性能监控",
            [
                new PluginSettingField(
                    Key: "mode",
                    Label: "采集模式",
                    Kind: PluginSettingFieldKind.Choice,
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
                new PluginSettingField(
                    Key: "captureCommandText",
                    Label: "记录命令文本",
                    Kind: PluginSettingFieldKind.Toggle,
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
                new PluginSettingField(
                    Key: "retentionDays",
                    Label: "数据保留天数",
                    Kind: PluginSettingFieldKind.Number,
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

        scope.AddDataPanel(new PluginDataPanel(
            PluginId,
            "performance.overview",
            "性能监控",
            () =>
            {
                var currentSettings = ReadSettings();
                var remote = !hasLiveLocalRecorder ? PerfTracer.Sink as IPerfDataSource : null;
                var sampleCount = remote?.TotalSpansWritten ?? activeRecorder.Ring.TotalWritten;
                var anomalies = activeRecorder.Anomalies();
                var rows = anomalies
                    .Take(8)
                    .Select(a => $"{a.TimestampUtc.ToLocalTime():HH:mm:ss} [{a.Rule}] {a.SpanName} {a.ValueMs:0.#}ms {Redactor.Text(a.Detail)}")
                    .ToArray();
                return new PluginDataPanelSnapshot(
                    "性能监控",
                    [
                        new PluginPanelMetric("采样数", sampleCount.ToString("N0", CultureInfo.InvariantCulture)),
                        new PluginPanelMetric("异常数", anomalies.Count.ToString("N0", CultureInfo.InvariantCulture)),
                        new PluginPanelMetric("模式", currentSettings.Mode),
                        new PluginPanelMetric("命令捕获", currentSettings.CaptureCommandText ? "开启" : "关闭"),
                    ],
                    rows,
                    [
                        new PluginPanelAction("export", "导出诊断包", _ =>
                        {
                            var exported = PerfDiagnosticExporter.Export(activeRecorder, dataRoot);
                            return ValueTask.FromResult("已导出：" + exported);
                        }),
                        new PluginPanelAction("clear", "清空记录", _ =>
                        {
                            activeRecorder.Clear();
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
