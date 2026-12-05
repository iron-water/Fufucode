using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;

namespace Fufucode.Extensions.PerformanceMonitor;

/// <summary>页面统一的数据来源：把记录器快照转成 <see cref="SpanRecord"/>。</summary>
internal sealed class PerfSource(PerfRecorder recorder, IPerfContextSource? contextSource = null)
{
    private IPerfDataSource Data => recorder;

    public long TotalWritten => Data.TotalSpansWritten;

    public int ActiveSpanCount => Data.ActiveSpanCount;

    public PerfSessionContext? SessionContext => contextSource?.ReadSessionContext() ?? Data.SessionContext;

    public List<SpanRecord> SnapshotSpans() => Convert(Data.SnapshotSpans());

    public List<SpanRecord> ActiveSpans() => Convert(Data.ActiveSpans());

    public IReadOnlyList<PerfEventRecord> RecentEvents(int limit) =>
        Data.RecentEvents(limit).Select(item => new PerfEventRecord(
            item.TimestampTicks, item.TimestampUtc, item.Kind, item.Name, item.Value, item.Detail)).ToArray();

    public IReadOnlyList<PerfHostSample> HostSamples(int limit) => Data.HostSamples(limit);

    private static List<SpanRecord> Convert(IReadOnlyList<PerfSpanData> source)
    {
        var result = new List<SpanRecord>(source.Count);
        foreach (var item in source)
        {
            result.Add(new SpanRecord
            {
                TraceId = item.TraceId,
                SpanId = item.SpanId,
                ParentSpanId = item.ParentSpanId,
                Name = item.Name,
                StartTicks = item.StartTicks,
                EndTicks = item.EndTicks,
                EndUtc = item.EndUtc,
                Status = item.Status,
                Error = item.Error,
                Tags = item.Tags,
                SessionId = item.SessionId,
            });
        }
        return result;
    }
}
