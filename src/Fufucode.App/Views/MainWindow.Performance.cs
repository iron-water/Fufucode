using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Fufucode.App.Features.Performance;
using Fufucode.App.Infrastructure;
using Fufucode.Core.Diagnostics.Perf;

namespace Fufucode.App;

/// <summary>
/// 性能监控接线：宿主采集器、停靠页动作、设置页内容与命令面板入口。
/// 扩展未启用时“性能”动作给出真实原因，设置页显示提示；宿主采集器仍记录每回合聚合。
/// </summary>
public partial class MainWindow
{
    private PerfHostWiring? _perfWiring;
    private string? _perfInitError;

    /// <summary>单行诊断（无头预览 / 自测使用）。</summary>
    public string PerfDiagnosticLine =>
        $"wiring={(_perfWiring is null ? "null" : "ok")}; monitor={(_perfWiring?.Monitor is null ? "-" : "ok")}; " +
        $"error={_perfInitError ?? "-"}; " +
        $"registered={_workbenchPages.ContainsKey("perf")}; hint={_vm?.Settings.PerformanceHintText ?? "-"}; " +
        $"loadErrors={string.Join("; ", _pluginPageHost?.LoadErrors.Select(pair => pair.Key + "=" + pair.Value) ?? [])}";

    private void InitializePerformance(string dataRoot)
    {
        try
        {
            _perfWiring = PerfHostWiring.Create(dataRoot);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            _perfWiring = null;
            _perfInitError = "性能监控不可用（数据目录无法写入）：" + error.Message;
            System.Diagnostics.Trace.TraceWarning("Perf host collector unavailable: {0}", error.Message);
        }

        Register("perf", "性能监控", "诊断", "", "打开性能分析窗口：概览、启动、全链路 span、时间线与检查器", () =>
        {
            if (!_workbenchPages.ContainsKey("perf")) return Task.CompletedTask;
            Dock.OpenDockPage("perf", DockZone.Right);
            FloatingDock.FloatDockPage("perf", preferredWidth: 1180, preferredHeight: 760);
            return Task.CompletedTask;
        }, () => _workbenchPages.ContainsKey("perf") ? null : "未启用性能监控扩展");
    }

    /// <summary>扩展状态变化后刷新设置页“性能”分类的内容与可用性。</summary>
    private void SyncPerformanceSettings()
    {
        if (_vm is null) return;
        var monitor = _perfWiring?.Monitor;
        var view = monitor?.CreateSettingsView() as Control;
        _vm.Settings.PerformanceContent = view;
        _vm.Settings.PerformancePluginAvailable = view is not null;
        _vm.Settings.PerformanceDiagnostic =
            _workbenchPages.ContainsKey("perf") ? null
            : _perfInitError
              ?? (monitor is null ? "性能监控扩展未启用。" : "性能监控扩展已激活，但页面尚未注册。");
    }

    private void DisposePerformance()
    {
        _perfWiring?.Dispose();
        _perfWiring = null;
    }
}
