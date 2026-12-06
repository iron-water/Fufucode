using Fufucode.Core.Diagnostics;

namespace Fufucode.Core.Backend;

public enum ContextUsageState { Unavailable, AwaitingUsage, Measured }

public sealed record RequestContext(string ResponseId, string Prefix, long? CapacityTokens, IReadOnlyList<PerfContextPart> Parts);

public sealed record ContextSnapshot(long? Generation, RequestContext? Request, PureUsage? Usage,
    ContextUsageState State, long SampleSequence, string? Reason = null)
{
    public static readonly ContextSnapshot Empty = new(null, null, null, ContextUsageState.Unavailable, 0, "运行一个回合后自动采集");
    public long? PromptTokens => Usage?.InputTokens is >= 0 ? Usage.InputTokens : null;
    public long? CachedTokens => Usage?.CacheReadTokens is >= 0 ? Usage.CacheReadTokens : null;
    public long? UncachedTokens => CachedTokens <= PromptTokens ? PromptTokens - CachedTokens : null;
    public static double? CacheHitRate(long? prompt, long? cached) => prompt is > 0 && cached is >= 0 && cached <= prompt ? cached / (double?)prompt : null;
    public double? HitRate => CacheHitRate(PromptTokens, CachedTokens);
    public string? CacheUnknownReason => HitRate.HasValue ? null : Reason ?? (Usage?.CacheReadTokens is null ? "供应商未回报缓存用量" :
        PromptTokens is null ? "供应商未回报有效的输入用量" : PromptTokens == 0 ? "输入用量为零" : "供应商回报的缓存用量与输入用量矛盾");
    public double? WindowShare => Request?.CapacityTokens is > 0 ? PromptTokens / (double?)Request.CapacityTokens : null;
    public long? RemainingTokens => PromptTokens <= Request?.CapacityTokens ? Request?.CapacityTokens - PromptTokens : null;

    public static ContextSnapshot From(IReadOnlyList<KernelEvent> events, bool live = false)
    {
        KernelEvent? response = null;
        for (int i = events.Count - 1; i >= 0; --i)
        {
            var e = events[i];
            if (e.Request is { } request)
            {
                for (int j = i + 1; j < events.Count; ++j)
                    if (events[j].Message?.EntryId == request.ResponseId || events[j].Kind == "request-failed")
                        return Completed(events[j], request);
                return new(e.Generation, request, null, live ? ContextUsageState.AwaitingUsage : ContextUsageState.Unavailable,
                    e.Sequence, live ? "本次请求尚在生成" : "本次请求没有结束记录");
            }
            if (e.Kind == "generation") break;
            if (e.Kind == "message" && e.Message?.Role == PureAgentRole.Assistant) response ??= e;
        }
        return response is null ? Empty : Completed(response, null);
    }

    private static ContextSnapshot Completed(KernelEvent e, RequestContext? request) => e.Usage is { IsEmpty: false } usage
        ? new(e.Generation, request, usage, ContextUsageState.Measured, e.Sequence)
        : new(e.Generation, request, null, ContextUsageState.Unavailable, e.Sequence,
            e.Kind == "request-failed" ? e.Detail : "本次响应未回报用量");
}

public sealed partial class KernelEventLog
{
    public ContextSnapshot InspectContext(bool live = false) { lock (_gate) return ContextSnapshot.From(_events, live); }
}
