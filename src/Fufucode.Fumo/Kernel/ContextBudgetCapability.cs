using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

/// <summary>向模型只读暴露当前代的上下文窗口容量、已用/剩余 token 与自动压缩距离（对齐 Codex <c>get_context_remaining</c>）。</summary>
public static class ContextBudgetCapability
{
    public const string ToolName = "context_remaining";
    private const int MaxResultChars = 4 * 1024;

    public static Capability For(KernelEventLog log, Func<double>? compactionThreshold = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        return new(CapabilityDescriptor.Meta(new(
                ToolName,
                "查看当前代的上下文窗口容量、已用与剩余 token、缓存命中率、自动压缩门槛及各段 token 构成。",
                """{"type":"object","properties":{}}"""),
                ToolEffect.Read) with { MaxResultChars = MaxResultChars },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var sample = log.InspectContext(live: true);
                var threshold = compactionThreshold?.Invoke() ?? 0.85;
                var capacity = sample.Request?.CapacityTokens;
                long? compactionTarget = capacity is > 0 ? (long)Math.Floor(capacity.Value * threshold) : null;
                long? tokensUntilCompaction = compactionTarget is { } target && sample.PromptTokens is { } used
                    ? Math.Max(0, target - used)
                    : null;
                var parts = sample.Request?.Parts?.Select(p => new
                {
                    key = p.Key,
                    name = p.Name,
                    tokens = p.Tokens,
                }).ToArray();

                var payload = JsonSerializer.Serialize(new
                {
                    generation = sample.Generation ?? log.CurrentGeneration,
                    state = sample.State.ToString(),
                    capacityTokens = capacity,
                    promptTokens = sample.PromptTokens,
                    cachedTokens = sample.CachedTokens,
                    uncachedTokens = sample.UncachedTokens,
                    remainingTokens = sample.RemainingTokens,
                    windowShare = sample.WindowShare,
                    cacheHitRate = sample.HitRate,
                    compactionThreshold = threshold,
                    compactionTargetTokens = compactionTarget,
                    tokensUntilCompaction,
                    eventCount = log.Count,
                    sampleSequence = sample.SampleSequence,
                    reason = sample.State == ContextUsageState.Measured ? null : sample.Reason,
                    parts,
                });
                return Task.FromResult(new PureToolResult(call.Id, true, payload));
            });
    }
}
