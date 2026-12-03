using System.Diagnostics;
using System.Text.Json;
using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

internal static class ExecutionSchedulerTests
{
    public static async Task RunAsync(Checks checks)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = watchdog.Token;
        var root = TestTemp.Create("scheduler");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            var engine = new PureCSharpAgentEngine(dispatcher, new Model()) { Primitives = dispatcher };
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.HostExecutionAudit = (_, state, _) => { if (state == "process-started") started.TrySetResult(); };
            var turn = engine.RunTurnAsync(new([new(PureAgentRole.User, "test")], ["run_command"], "offline"), ct);
            await started.Task.WaitAsync(ct);
            checks.Check(engine.Scheduler.ResetTimeout("shell", TimeSpan.FromSeconds(35)), "可在真实 shell 执行期间延长其超时");
            var childFile = Path.Combine(root, "child.txt");
            if (OperatingSystem.IsWindows())
            {
                while (!File.Exists(childFile) || new FileInfo(childFile).Length == 0)
                {
                    if (turn.IsCompleted) throw new InvalidOperationException("子进程未启动：" + (await turn).ToolResults.Single().Content);
                    await Task.Delay(20, ct);
                }
            }
            await Task.Delay(1200, ct);
            checks.Check(!turn.IsCompleted && engine.Scheduler.ResetTimeout("shell", TimeSpan.FromMilliseconds(10)), "原超时已被替换，随后可立即缩短");
            var result = await turn.WaitAsync(ct);
            checks.Check(result.ToolResults.Single() is { Success: false } timeout && timeout.Content.Contains("超时"), "超时回填失败结果而不是取消整场会话");
            if (OperatingSystem.IsWindows())
            {
                var pid = int.Parse(await File.ReadAllTextAsync(childFile, ct));
                bool exited;
                try { using var child = Process.GetProcessById(pid); exited = child.HasExited || child.WaitForExit(3000); }
                catch (ArgumentException) { exited = true; }
                checks.Check(exited, "Windows Job Object 已终止 shell 启动的子进程");
            }
            var first = new KernelScheduler(); var second = new KernelScheduler();
            var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CapabilityDescriptor Descriptor(PureToolCall c) => new(new(c.Name, "", "{}"), ToolEffect.Read) { Pools = [new("test:cross-session", 1)] };
            var a = first.RunAsync([new("first", "read", "{}")], Descriptor, root, async (c, t) =>
                { busy.SetResult(); await release.Task.WaitAsync(t); return new(c.Id, true, "first"); }, new(), ct);
            await busy.Task.WaitAsync(ct);
            var b = second.RunAsync([new("next", "read", "{}")], Descriptor, root, (c, t) =>
                { seen.SetResult(); return Task.FromResult(new PureToolResult(c.Id, true, "next")); }, new(), ct);
            checks.Check(!seen.Task.IsCompleted, "两个独立会话共享同一容量池，第二个尚未派发");
            release.SetResult(); await Task.WhenAll(a, b).WaitAsync(ct);
            checks.Check(seen.Task.IsCompletedSuccessfully, "前一会话结束后第二个调用放行");
        }
        finally { TestTemp.Delete(root); }
    }
    private sealed class Model : IPureModelClient
    {
        private int _requests;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken token = default) => Task.FromResult(++_requests == 1
            ? PureModelResponse.FromToolCalls([new("shell", "run_command", JsonSerializer.Serialize(new
            {
                shell = OperatingSystem.IsWindows() ? "powershell" : "sh", timeout_seconds = 1,
                command = OperatingSystem.IsWindows() ? "$p=Start-Process ping -ArgumentList '127.0.0.1 -n 60' -WindowStyle Hidden -PassThru; $p.Id | Set-Content child.txt; Start-Sleep 60" : "sleep 60"
            }))]) : PureModelResponse.FromText("done"));
    }
}
