using System;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Automation;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;
using Fufucode.Core.Features.LocalReview;

namespace Fufucode.App.Features.LocalReview;

/// <summary>
/// 桌面本地审查的执行所有者：在 FumoHost 新建一条禁用全部工具的 FUMO 会话，
/// 以只读计划模式跑一轮冻结快照提示词，取最后一条助手文本交给审查解析器。
/// </summary>
internal sealed class FumoReviewExecutionOwner(AppDataLayout layout, string projectPath, bool startHost)
    : IExecutionOwner
{
    public string OwnerId => "app.local-review";

    public bool SupportsHarness(string harness) =>
        string.Equals(harness, LocalReviewHarnessExecutor.Harness, StringComparison.Ordinal);

    public async Task<ExecutionOutcome> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var runId = "review-" + Guid.NewGuid().ToString("N");
        var options = new RemoteSessionOptions(layout, "local-review")
        {
            ClientId = runId,
            StartHost = startHost,
        };
        var create = new HostCreateArgs(
            ProjectPath: projectPath,
            Name: "本地审查 · " + runId[7..15],
            ExecutionMode: "plan",
            Model: request.Model,
            MaxIterations: 1,
            Execution: new HostExecutionSpec(
                Identity: "local-review",
                AllowedEffects: ToolEffect.None,
                GrantCeiling: ModelGrant.None,
                BlockAllTools: true));

        var remote = await RemoteSession.CreateAsync(options, create, cancellationToken).ConfigureAwait(false);
        await using var chat = new RemoteChatSession(remote);
        var settled = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? _, SessionEvent e)
        {
            if (e is SessionEvent.TurnSettled turn) settled.TrySetResult(turn);
        }
        chat.Event += Observe;
        try
        {
            await chat.SendAsync(request.Prompt, cancellationToken).ConfigureAwait(false);
            var turn = await settled.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (turn.Outcome != SessionOutcome.Completed)
                return new(runId, remote.Id, null, ExecutionStatus.Failed, null,
                    turn.Summary ?? "审查回合未完成：" + turn.Outcome, null);
            var summary = await remote.RunSummaryAsync(cancellationToken).ConfigureAwait(false);
            if (!summary.NoSideEffectsDispatched)
                return new(runId, remote.Id, null, ExecutionStatus.Failed, null, "审查回合派发了带副作用的工具调用，结果不予采信。", null);
            return new(runId, remote.Id, null, ExecutionStatus.Completed, summary.LastAssistantText ?? string.Empty, null, null);
        }
        catch (OperationCanceledException)
        {
            try { await chat.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
            return new(runId, remote.Id, null, ExecutionStatus.Interrupted, null, "审查已取消。", null);
        }
        finally
        {
            chat.Event -= Observe;
        }
    }
}
