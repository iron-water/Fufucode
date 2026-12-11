using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>
/// Pi 记录的用量语义：<c>usage.input</c> 是「未命中缓存的输入」，与 <c>cacheRead</c>/<c>cacheWrite</c> 并列相加。
/// FUMO 的 <see cref="PureUsage.InputTokens"/> 是含缓存的总量，写盘与实时 UI 都必须先减回去，
/// 否则下游按 <c>input + read + write</c> 算占比会把缓存重复计入。
/// </summary>
internal static class Case20CacheRecordTests
{
    public static Task RunAsync(Checks checks)
    {
        var reported = new PureUsage(InputTokens: 1000, OutputTokens: 200, TotalTokens: 1200,
            CacheReadTokens: 800, CacheWriteTokens: 100);
        var message = new PureAgentMessage(PureAgentRole.Assistant, "answer", Usage: reported);
        var usage = Entry(message).GetProperty("message").GetProperty("usage");

        checks.Equal(100L, usage.GetProperty("input").GetInt64(), "磁盘记录只写未命中缓存的输入");
        checks.Equal(800L, usage.GetProperty("cacheRead").GetInt64(), "缓存读取保持原值");
        checks.Equal(100L, usage.GetProperty("cacheWrite").GetInt64(), "缓存写入保持原值");
        checks.Equal(1200L, usage.GetProperty("totalTokens").GetInt64(), "总量字段保持含缓存口径");
        checks.Equal(1000L, usage.GetProperty("input").GetInt64() + usage.GetProperty("cacheRead").GetInt64()
            + usage.GetProperty("cacheWrite").GetInt64(), "三段相加等于模型报告的 prompt 总量");

        var plain = Entry(message with { Usage = new PureUsage(InputTokens: 640) })
            .GetProperty("message").GetProperty("usage");
        checks.Equal(640L, plain.GetProperty("input").GetInt64(), "没有缓存字段时输入原样保留");

        var contradictory = Entry(message with { Usage = new PureUsage(InputTokens: 10, CacheReadTokens: 40) })
            .GetProperty("message").GetProperty("usage");
        checks.Equal(0L, contradictory.GetProperty("input").GetInt64(), "缓存读超过总量时不写负数输入");

        var info = new UsageInfo { InputTokens = 100, OutputTokens = 20, CacheReadTokens = 800, CacheWriteTokens = 50 };
        checks.Check(info.PromptTokens == 950, "UsageInfo.PromptTokens 是含缓存的 prompt 总量");
        checks.Check(new UsageInfo { OutputTokens = 20 }.PromptTokens is null, "缺少输入时总量未知而不是零");
        checks.Check(new UsageInfo { InputTokens = 12 }.PromptTokens == 12, "没有缓存字段时总量等于输入");
        return Task.CompletedTask;
    }

    private static System.Text.Json.JsonElement Entry(PureAgentMessage message) =>
        InternalAccess.NativeEntriesBuild([message], stableIds: false)[0];
}
