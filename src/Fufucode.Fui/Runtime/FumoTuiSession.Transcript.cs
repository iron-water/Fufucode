using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession
{
    /// <summary>思考等级、附件、上下文窗口与本轮上下文由宿主回答；用量读已落盘的历史，计数来自本窗口的投影。</summary>
    public async Task<FuiSessionInfo> InspectAsync(CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var inspection = await FuiHostCalls.Run(() => _remote.InspectAsync(operation.Token));

        FuiUsageInfo? usage = null;
        var partial = false;
        try
        {
            var report = await Task.Run(() => ReadOnlySessionReport.Load(_runtime.Layout, Project, Id), operation.Token);
            partial = report.PartialTail;
            var totals = SessionUsageQuery.Query(report.History.CurrentBranchMessages).Session;
            usage = new(totals.Input.Value, totals.Output.Value, totals.TotalTokens.Value, totals.CacheRead.Value,
                totals.CacheWrite.Value);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            partial = true;
        }

        var state = _remote.State;
        return new(
            Project,
            Id,
            state.Model,
            inspection.ThinkingLevel,
            _projection.MessageCount,
            _projection.ToolCount,
            _projection.ErrorCount,
            inspection.Attachments,
            state.QueuedCount,
            usage,
            partial,
            Thinking: _projection.ThinkingCount,
            ContextWindow: inspection.ContextWindow,
            ContextWindowSource: inspection.ContextWindowSource,
            ContextWindowUnknownReason: inspection.ContextWindowUnknownReason,
            ExecutionMode: ExecutionMode,
            QueueEntries: state.Queue.Select(q => new FuiQueueEntry(q.Text, q.Steering)).ToArray(),
            RecoverableQueue: state.RecoverableQueue,
            Round: inspection.Round);
    }

    /// <summary>重发当前分支最后一条有文字的用户消息；历史不改。</summary>
    public async Task<string> RetryLastUserAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            ThrowIfClosing();
            ct.ThrowIfCancellationRequested();
            if (_workerPending || _remote.State.Busy)
                throw new InvalidOperationException("当前回合仍在运行；请等待结束或先停止，历史未修改。");
            _inflight++;
            _workerPending = true;
        }
        try { return await FuiHostCalls.Run(() => _remote.RetryLastAsync(ct)); }
        catch
        {
            lock (_gate) _workerPending = _remote.State.Busy;
            throw;
        }
        finally { lock (_gate) _inflight--; }
    }
}
