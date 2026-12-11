using System;
using System.IO;
using System.Linq;
using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Diagnostics.Perf;

namespace FuFuCode.Extensions.PerformanceMonitor;

/// <summary>扩展发布给宿主的 <see cref="IPerfMonitor"/>：设置页、导出、打开数据目录、清空与异常摘要。</summary>
internal sealed class PerfPageHost(PerfRecorder recorder, string dataRoot) : IPerfMonitor
{
    private readonly PerfRecorder _recorder = recorder;
    private readonly string _dataRoot = dataRoot;
    private PerfSettingsView? _settingsView;

    public object CreateSettingsView() => _settingsView = new PerfSettingsView(_recorder, ExportSafely, () => { });

    public string DataDirectory => _dataRoot;

    public int AnomalyCount => _recorder.Anomalies().Count;

    public string LatestAnomaly => _recorder.Anomalies().FirstOrDefault() is { } anomaly
        ? $"{anomaly.Rule}：{anomaly.Detail}"
        : "暂无异常。";

    public string Execute(PerfUiRequest request) => request switch
    {
        PerfUiRequest.Export => Export(),
        PerfUiRequest.OpenDataDirectory => OpenDirectory(),
        PerfUiRequest.Clear => Clear(),
        _ => "未识别的动作。",
    };

    private string ExportSafely()
    {
        try { return "已导出：" + Export(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return "导出失败：" + error.Message;
        }
    }

    private string Clear()
    {
        _recorder.Clear();
        _settingsView?.RefreshStatus();
        return "已清空内存缓冲、聚合与异常列表。";
    }

    private string OpenDirectory()
    {
        Directory.CreateDirectory(_dataRoot);
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_dataRoot)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"无法打开资源管理器：{error.Message}（路径：{_dataRoot}）";
        }
        return "已在资源管理器中打开：" + _dataRoot;
    }

    /// <summary>导出：汇总 + 脱敏后的 JSONL 原文，打包为 zip。</summary>
    public string Export() => PerfDiagnosticExporter.Export(_recorder, _dataRoot);
}
