namespace Fufucode.Core.Diagnostics.Perf;

/// <summary>性能监控扩展发布给 App 的能力：设置页内容、诊断动作与异常摘要。</summary>
public interface IPerfMonitor
{
    /// <summary>新建一份设置页内容控件（Avalonia Control），由调用方放置。</summary>
    object CreateSettingsView();

    string DataDirectory { get; }

    string Execute(PerfUiRequest request);

    int AnomalyCount { get; }

    string LatestAnomaly { get; }
}

public enum PerfUiRequest
{
    Export,
    OpenDataDirectory,
    Clear,
}

/// <summary>宿主提供的当前会话上下文（模型、上下文用量）；性能页优先读它。</summary>
public interface IPerfContextSource
{
    PerfSessionContext ReadSessionContext();
}
