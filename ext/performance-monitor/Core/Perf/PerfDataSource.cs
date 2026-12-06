using System;
using System.Collections.Generic;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;

namespace Fufucode.Extensions.PerformanceMonitor;

/// <summary>
/// 记录器对页面暴露的只读数据快照。
/// </summary>
internal sealed record PerfSpanData(
    long TraceId,
    long SpanId,
    long ParentSpanId,
    string Name,
    long StartTicks,
    long EndTicks,
    DateTimeOffset EndUtc,
    string Status,
    string? Error,
    IReadOnlyList<KeyValuePair<string, string>> Tags,
    string? SessionId);

internal sealed record PerfEventData(
    long TimestampTicks,
    DateTimeOffset TimestampUtc,
    string Kind,
    string Name,
    double Value,
    string? Detail);

internal interface IPerfDataSource
{
    long TotalSpansWritten { get; }
    int ActiveSpanCount { get; }
    PerfSessionContext? SessionContext { get; }
    IReadOnlyList<PerfSpanData> SnapshotSpans();
    IReadOnlyList<PerfSpanData> ActiveSpans();
    IReadOnlyList<PerfEventData> RecentEvents(int limit);
    IReadOnlyList<PerfHostSample> HostSamples(int limit);
}
