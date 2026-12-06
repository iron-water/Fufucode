using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

internal static class KernelContractTests
{
    public static async Task RunAsync(Checks check)
    {
        var scheduler = new ResourceScheduler();
        var dir = Path.Combine(Path.GetTempPath(), "parent");
        var file = Path.Combine(dir, "f");
        check.Check(!scheduler.Conflicts(new(dir, ResourceAccess.Read), new(file, ResourceAccess.Read)) &&
            scheduler.Conflicts(new(dir, ResourceAccess.Read), new(file, ResourceAccess.Write)) &&
            !scheduler.Conflicts(new(file, ResourceAccess.Write), new(file + "2", ResourceAccess.Write)), "资源读写按路径与目录层次冲突");
        var gate = new KernelPermissions(ApprovalLevel.Automatic);
        check.Check(gate.Tighten(ApprovalLevel.Human) && !gate.Tighten(ApprovalLevel.Full) && gate.Level == ApprovalLevel.Human, "模型只能调严审批");
        check.Throws<UnauthorizedAccessException>(() => gate.SetByHost(ApprovalLevel.Full), "审批不能穿透宿主上限");
        var authority = new ModelAuthority(() => ModelGrant.All, ModelGrant.Timeout);
        check.Throws<UnauthorizedAccessException>(() => authority.Demand(ModelGrant.SessionCSharp), "用户授权仍不能穿透宿主上限");
        var kernelTool = KernelCapability.For(new(), authority: authority, engine: () => throw new Exception("未授权请求不得进入实现"));
        var denied = await kernelTool.Execute(new("x", "kernel", """{"action":"configure","setting":"permissions","value":"All"}"""), default);
        check.Check(!denied.Success && authority.Effective == ModelGrant.Timeout, "模型不能修改权限表本身");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new PureToolCall[] { new("a", "read_file", "{}"), new("b", "read_file", "{}"), new("c", "run_command", "{}"), new("d", "read_file", "{}") };
        var dispatcher = new Dispatch(async (c, ct) =>
        {
            if (c.Id == "a") await release.Task.WaitAsync(ct);
            if (c.Id == "b") laterFinished.SetResult();
            if (c.Id == "c") { barrier.SetResult(); await Task.Delay(Timeout.Infinite, ct); }
            if (c.Id == "d") throw new InvalidOperationException("调用越过了屏障");
            return new(c.Id, true, c.Id);
        });
        var history = new List<PureAgentMessage>();
        var run = new NativeAgentLoop(new Script(calls), dispatcher).ExecuteLoopAsync(history,
            ["read_file", "run_command"], "offline", cancellationToken: stop.Token);
        await laterFinished.Task.WaitAsync(stop.Token);
        check.Check(!barrier.Task.IsCompleted, "屏障等待此前所有读取结束");
        release.SetResult();
        await barrier.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await check.ThrowsAsync<OperationCanceledException>(() => run, "取消传回调用方");
        var results = history.Where(m => m.Role == PureAgentRole.Tool).ToArray();
        check.Check(results.Select(m => m.ToolCallId).SequenceEqual(calls.Select(c => c.Id)) &&
            results[0].Content == "a" && results[1].Content == "b" && results.Skip(2).All(m => m.Content.Contains("canceled")),
            "乱序完成与取消都按调用顺序恰好回填一次");
    }
    private sealed class Dispatch(Func<PureToolCall, CancellationToken, Task<PureToolResult>> execute) : IPureToolDispatcher
    { public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken ct = default) => execute(call, ct); }
    private sealed class Script(IReadOnlyList<PureToolCall> calls) : IPureModelClient
    { public Task<PureModelResponse> GenerateAsync(PureModelRequest r, CancellationToken ct = default) => Task.FromResult(PureModelResponse.FromToolCalls(calls)); }
}
