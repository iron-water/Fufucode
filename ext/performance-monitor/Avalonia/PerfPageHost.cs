using System;
using System.IO;
using System.Linq;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;

namespace Fufucode.Plugins.PerformanceMonitor;

/// <summary>
/// 插件交给宿主的对象：设置页视图、导出、打开数据目录、清空，以及停靠页内容与异常摘要。
/// 宿主只通过 Core 契约（<see cref="IPerfPageHost"/> / <see cref="IPerfPageViewSource"/> /
/// <see cref="IPerfAnomalySource"/>）使用它。
/// </summary>
public sealed class PerfPageHost : IPerfPageHost, IPerfPageViewSource, IPerfAnomalySource
{
    private readonly PerfRecorder _recorder;
    private readonly string _dataRoot;
    private PerfSettingsView? _settingsView;

    public PerfPageHost(PerfRecorder recorder, string dataRoot, Func<Avalonia.Controls.Control> pageContent)
    {
        _recorder = recorder;
        _dataRoot = dataRoot;
        _pageContent = pageContent;
    }

    private readonly Func<Avalonia.Controls.Control> _pageContent;

    public object PageContent => _pageContent();

    /// <summary>
    /// 设置视图。同一进程可有多个窗口各自挂设置页：已挂在别处的视图不能再交出去，否则第二个窗口挂接时抛异常。
    /// </summary>
    public object SettingsView
    {
        get
        {
            if (_settingsView is { Parent: not null }) return new PerfSettingsView(_recorder, ExportSafely, () => { });
            return _settingsView ??= new PerfSettingsView(_recorder, ExportSafely, () => { });
        }
    }

    public string? DataDirectory => _dataRoot;

    public int Count => _recorder.Anomalies().Count;

    public string Latest => _recorder.Anomalies().FirstOrDefault() is { } anomaly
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
        (_settingsView)?.RefreshStatus();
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
