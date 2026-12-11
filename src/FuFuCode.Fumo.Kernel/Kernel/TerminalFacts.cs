namespace FuFuCode.Core.Backend;

/// <summary>从实际派发和进程事件投影，不把“模型提出调用”或“取消等待”当作已执行或已退出。</summary>
public sealed record TerminalFacts(bool Dispatched, IReadOnlyList<string> Completed, IReadOnlyList<string> External,
    IReadOnlyList<string> Unknown, IReadOnlyList<int> ProcessesWithoutObservedExit)
{
    public static TerminalFacts From(IEnumerable<KernelEvent> events)
    {
        HashSet<string> started = [], done = [], external = [], unknown = [];
        HashSet<int> processes = [];
        foreach (var e in events)
        {
            if (e.Kind == "turn-started") { started.Clear(); done.Clear(); external.Clear(); unknown.Clear(); }
            if (e.Call is not { } call) continue;
            if (e.Kind == "dispatched") { started.Add(call.Id); if (e.ExternalEffects) external.Add(call.Id); }
            if (e.Kind == "executed") { done.Add(call.Id); if (e.ExternalEffects && e.Result?.Success != true) unknown.Add(call.Id); }
            if (e.Kind is "effects-unknown" or "interrupted" && e.ExternalEffects) unknown.Add(call.Id);
            if (e.ProcessId is { } pid && e.Kind == "process-started") processes.Add(pid);
            if (e.ProcessId is { } ended && e.Kind == "process-exited") processes.Remove(ended);
        }
        unknown.UnionWith(external.Except(done));
        return new(started.Count > 0, [.. done], [.. external], [.. unknown], [.. processes]);
    }
}
