using FuFuCode.Core.Diagnostics.Perf;
using Avalonia.Controls;

namespace FuFuCode.Extensions.PerformanceMonitor;

/// <summary>
/// 性能停靠页。实际界面在 <see cref="PerfCenterView"/>：
/// 左侧“概览 / 分析”两视图，概览只讲用户指标，分析覆盖启动、span 树、时间线与检查器。
/// </summary>
public sealed class PerfDockPage : ContentControl, IDisposable
{
    private readonly PerfCenterView _view;

    public PerfDockPage(PerfRecorder recorder, string dataRoot, IPerfContextSource? contextSource = null)
    {
        DataRoot = dataRoot;
        _view = new PerfCenterView(new PerfSource(recorder, contextSource));
        Content = _view;
    }

    public string DataRoot { get; }

    public void NotifySettingsChanged() => _view.NotifySettingsChanged();

    public void Refresh(bool force) => _view.Refresh(force);

    public void Dispose() => _view.Dispose();
}
