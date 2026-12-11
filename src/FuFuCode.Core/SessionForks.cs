using FuFuCode.App.Abstractions;

namespace FuFuCode.Core;

/// <summary>可分叉的位置：当前分支上的一条用户消息，<see cref="EntryId"/> 直接交给 <see cref="PersistentSessionManager.ForkAsync"/>。</summary>
public sealed record SessionForkPoint(string EntryId, string Text);

/// <summary>分叉的端无关规则，FUI 与 FumoHost 共用这一份。</summary>
public static class SessionForks
{
    /// <summary>当前分支上的用户消息，新的在前。</summary>
    public static async Task<IReadOnlyList<SessionForkPoint>> PointsAsync(PersistentSession session,
        CancellationToken cancellationToken = default)
    {
        // 只在显式动作时枚举；条目存储区分 null 与 0，与 Coordinator.GetUsage 不同。
        var response = await session.Coordinator.QueryEntriesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        Require(response);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(response.Data ?? throw new InvalidDataException("FUMO 未返回会话历史。"), replace: true);
        return history.Entries.Where(e => e.OnCurrentBranch && e.Message?.Role == "user")
            .Select(e =>
            {
                var raw = string.Join(" ", e.Message!.Content.OfType<PiTextBlock>().Select(t => t.Text));
                return (e.Id, Raw: raw);
            })
            .Where(x => !x.Raw.StartsWith("[预算提示]", StringComparison.Ordinal) &&
                        !Backend.NativeCSharpChatSession.IsBackgroundNotificationNote(x.Raw) &&
                        !Backend.NativeCSharpChatSession.IsContextDeltaNote(x.Raw))
            .Select(x => new SessionForkPoint(x.Id, x.Raw.Length > 0 ? x.Raw : x.Id))
            .Reverse()
            .ToArray();
    }

    /// <summary>
    /// 分叉只复制历史与模型。思考级别照搬父会话；权限模式只在父会话处于只读的 plan 时沿用，
    /// 绝不把父会话提升过的执行模式带进新会话。失败时调用方负责释放子会话。
    /// </summary>
    public static async Task CarryOverAsync(PersistentSession parent, PersistentSession child,
        CancellationToken cancellationToken = default)
    {
        var thinking = await parent.Coordinator.QueryThinkingLevelsAsync(cancellationToken).ConfigureAwait(false);
        if (thinking.CurrentLevel is { } level)
            Require(await child.Coordinator.SetThinkingLevelAsync(level, cancellationToken).ConfigureAwait(false));
        if (child.Chat is not IExecutionModeSession childModes)
            throw new InvalidOperationException("分叉无法确认原生权限模式。");
        var mode = (parent.Chat as IExecutionModeSession)?.ExecutionMode == "plan" ? "plan" : childModes.ExecutionMode;
        await childModes.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
    }

    private static void Require(RpcResponse response)
    {
        if (!response.Success) throw new InvalidOperationException(response.Error ?? $"FUMO 拒绝了 {response.Command}。");
    }
}
