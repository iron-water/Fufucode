using System;
using System.Collections.Generic;
using FuFuCode.App.Integration;
using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Diagnostics.Perf;

namespace FuFuCode.App.Features.Performance;

/// <summary>
/// 性能监控宿主侧接线：创建本窗口采集器并把 <see cref="IPerfContextSource"/> 接到进程扩展宿主；
/// 页面内容、设置视图、导出动作与异常摘要均由扩展发布的 <see cref="IPerfMonitor"/> 提供。
/// </summary>
internal sealed class PerfHostWiring : IDisposable
{
    internal static PerfHostWiring? Current { get; private set; }

    public PerfHostCollector Collector { get; }

    /// <summary>本窗口实测的 UI 批处理耗时（毫秒）；扩展停用时也保留。</summary>
    public double LastUiBatchMs { get; private set; }

    private AppExtensionHost? _extensionHost;
    private IDisposable? _contextAttachment;
    private bool _disposed;

    public IPerfMonitor? Monitor => _extensionHost?.PerfMonitor;

    private PerfHostWiring(PerfHostCollector collector)
    {
        Collector = collector;
    }

    public static PerfHostWiring Create(string dataRoot)
    {
        var collector = new PerfHostCollector(dataRoot);
        if (Current is null) collector.InstallExceptionHandlers();
        var wiring = new PerfHostWiring(collector);
        Current = wiring;
        return wiring;
    }

    public void Attach(AppExtensionHost? extensionHost)
    {
        _contextAttachment?.Dispose();
        _contextAttachment = null;
        _extensionHost = extensionHost;
        if (extensionHost is not null)
            _contextAttachment = extensionHost.AttachPerfContextSource(Collector);
    }

    public void AttachSession(FuFuCode.App.Abstractions.IChatSession? session,
        string? sessionName = null, string? model = null,
        IReadOnlyList<FuFuCode.App.Abstractions.ChatMessage>? history = null, string? sessionId = null)
        => Collector.AttachSession(session, sessionName, model, history, sessionId);

    /// <summary>扩展启停后：同步接收端状态；扩展刚启用时补发启动阶段的里程碑。</summary>
    public void OnExtensionsSynced()
    {
        var active = PerfTracer.Sink is not null;
        Collector.SetSinkActive(active);
        if (active) Program.Startup?.ReplayToSink();
    }

    /// <summary>时间线批处理耗时（由 TimelineViewModel 在每批结束时调用）。</summary>
    public void RecordUiBatch(double milliseconds)
    {
        LastUiBatchMs = milliseconds;
        Collector.RecordUiBatch(milliseconds);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(Current, this)) Current = null;
        _contextAttachment?.Dispose();
        _contextAttachment = null;
        _extensionHost = null;
        Collector.Dispose();
    }
}
