using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

public interface IKernelInspector
{
    Task<string> InspectJsonAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 统一内核元工具（<c>kernel</c>）：合并状态巡检、上下文预算、策略配置与审批收紧，
/// 通过 <see cref="IsReadOnlyCall"/> 区分只读（<c>inspect</c>/<c>context</c>）与会话变更。
/// </summary>
public static class KernelCapability
{
    public const string ToolName = CapabilityNames.Kernel;
    private const int MaxResultChars = 32 * 1024;

    public static PureToolDefinition Definition { get; } = new(
        ToolName,
        "查看或调整内核状态：inspect 查代/前缀/缓存/授权/脚本；context 查窗口容量与剩余 token；configure 按授权改 timeout/skip_writes_after_failure/compaction_threshold/renderer；tighten_approval 收紧审批（不可放宽）。",
        """{"type":"object","required":["action"],"properties":{"action":{"type":"string","enum":["inspect","context","configure","tighten_approval"]},"setting":{"type":"string","enum":["timeout","skip_writes_after_failure","compaction_threshold","renderer"]},"id":{"type":"string"},"value":{},"level":{"type":"string","enum":["Automatic","Rules","Human"]}}}""");

    public static bool IsReadOnlyCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            return doc.RootElement.TryGetProperty("action", out var action) &&
                   action.ValueKind == JsonValueKind.String &&
                   action.GetString() is "inspect" or "context";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static Capability For(
        KernelEventLog log,
        IKernelPermissions? permissions = null,
        ModelAuthority? authority = null,
        Func<PureCSharpAgentEngine>? engine = null,
        IKernelInspector? scripts = null,
        Func<double>? compactionThreshold = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        return new(
            CapabilityDescriptor.Meta(Definition, ToolEffect.Session) with
            {
                MaxResultChars = MaxResultChars,
                IsReadOnlyCall = IsReadOnlyCall
            },
            async (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
                if (!args.TryGetProperty("action", out var actionElem) || actionElem.ValueKind != JsonValueKind.String)
                    return new PureToolResult(call.Id, false, "缺少必需字符串参数 'action'（inspect / context / configure / tighten_approval）。");

                switch (actionElem.GetString())
                {
                    case "inspect":
                    {
                        if (scripts is not null)
                            return new PureToolResult(call.Id, true, await scripts.InspectJsonAsync(ct).ConfigureAwait(false));
                        var sample = log.InspectContext();
                        var payload = JsonSerializer.Serialize(new
                        {
                            generation = log.CurrentGeneration,
                            approval = permissions?.Level.ToString(),
                            prefix = sample.Request?.Prefix,
                            cache = new
                            {
                                state = sample.State.ToString(),
                                generation = sample.Generation,
                                sampleSequence = sample.SampleSequence,
                                promptTokens = sample.PromptTokens,
                                cachedTokens = sample.CachedTokens,
                                hitRate = sample.HitRate,
                                reason = sample.CacheUnknownReason
                            },
                            context = new
                            {
                                capacityTokens = sample.Request?.CapacityTokens,
                                remainingTokens = sample.RemainingTokens,
                                windowShare = sample.WindowShare,
                                eventCount = log.Count
                            },
                            grants = authority?.Effective.ToString()
                        });
                        return new PureToolResult(call.Id, true, payload);
                    }
                    case "context":
                    {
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
                        return new PureToolResult(call.Id, true, payload);
                    }
                    case "configure":
                    {
                        if (authority is null || engine is null)
                            return new PureToolResult(call.Id, false, "当前会话未配置内核策略修改入口。");
                        return authority.ApplyConfigure(call.Id, args, engine);
                    }
                    case "tighten_approval":
                    {
                        if (permissions is null)
                            return new PureToolResult(call.Id, false, "当前会话未配置审批控制器。");
                        if (!args.TryGetProperty("level", out var value) || value.ValueKind != JsonValueKind.String ||
                            !Enum.TryParse<ApprovalLevel>(value.GetString(), out var level) || !Enum.IsDefined(level))
                            return new PureToolResult(call.Id, false, "参数 'level' 必须是 Automatic、Rules 或 Human。");
                        var ok = permissions.Tighten(level);
                        return new PureToolResult(call.Id, ok, ok ? $"当前审批强度：{permissions.Level}" : "模型不能放宽审批。");
                    }
                    default:
                        return new PureToolResult(call.Id, false,
                            $"未知 action '{actionElem.GetString()}'；支持 inspect / context / configure / tighten_approval。");
                }
            });
    }
}
