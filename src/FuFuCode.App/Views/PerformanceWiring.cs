using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.App.Features.Performance;
using FuFuCode.App.Infrastructure;
using FuFuCode.Core.Diagnostics.Perf;

namespace FuFuCode.App.Views;

/// <summary>性能监控扩展与窗口诊断行的接线。</summary>
internal sealed class PerformanceWiring(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal PerfHostWiring? Wiring { get; set; }
    private string? _perfInitError;

    /// <summary>单行诊断（无头预览 / 自测使用）。</summary>
    public string PerfDiagnosticLine =>
        $"wiring={(Wiring is null ? "null" : "ok")}; monitor={(Wiring?.Monitor is null ? "-" : "ok")}; " +
        $"error={_perfInitError ?? "-"}; " +
        $"registered={_shell.WorkbenchPages.ContainsKey("perf")}; hint={_shell.ViewModel?.Settings.PerformanceHintText ?? "-"}; " +
        $"loadErrors={string.Join("; ", _shell.PluginPageHost?.LoadErrors.Select(pair => pair.Key + "=" + pair.Value) ?? [])}";

    internal void InitializePerformance(string dataRoot)
    {
        try
        {
            Wiring = PerfHostWiring.Create(dataRoot);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            Wiring = null;
            _perfInitError = "性能监控不可用（数据目录无法写入）：" + error.Message;
            System.Diagnostics.Trace.TraceWarning("Perf host collector unavailable: {0}", error.Message);
        }

        _shell.Register("perf", "性能监控", "诊断", "", "打开性能分析窗口：概览、启动、全链路 span、时间线与检查器", () =>
        {
            if (!_shell.WorkbenchPages.ContainsKey("perf")) return Task.CompletedTask;
            _shell.Dock.OpenDockPage("perf", DockZone.Right);
            _shell.FloatingDock.FloatDockPage("perf", preferredWidth: 1180, preferredHeight: 760);
            return Task.CompletedTask;
        }, () => _shell.WorkbenchPages.ContainsKey("perf") ? null : "未启用性能监控扩展");
    }

    /// <summary>扩展状态变化后刷新设置页“性能”分类的内容与可用性。</summary>
    internal void SyncPerformanceSettings()
    {
        if (_shell.ViewModel is null) return;
        var monitor = Wiring?.Monitor;
        var view = monitor?.CreateSettingsView() as Control;
        _shell.ViewModel.Settings.PerformanceContent = view;
        _shell.ViewModel.Settings.PerformancePluginAvailable = view is not null;
        _shell.ViewModel.Settings.PerformanceDiagnostic =
            _shell.WorkbenchPages.ContainsKey("perf") ? null
            : _perfInitError
              ?? (monitor is null ? "性能监控扩展未启用。" : "性能监控扩展已激活，但页面尚未注册。");
    }

    internal void DisposePerformance()
    {
        Wiring?.Dispose();
        Wiring = null;
    }
}
