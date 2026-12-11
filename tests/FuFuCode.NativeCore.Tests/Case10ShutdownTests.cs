using System.Reflection;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>Case 10: kernel SubagentRuntime shutdown revokes active state, cancels in-flight calls, and cleans session artifacts.</summary>
internal static class Case10ShutdownTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("10");
        try
        {
            await RunGenerationAsync();
            await RunRuntimeLifecycleAsync();
            await RunInflightRunnerAsync();
            await RunInflightRuntimeAsync();
            await RunIntegrationAsync();
        }
        finally
        {
            TestTemp.Delete(root);
        }

        async Task RunGenerationAsync()
        {
            var generation = InternalAccess.NewGeneration();
            var entered = InternalAccess.GenerationTryEnter(generation, out var token);
            checks.Check(InternalAccess.GenerationActive(generation) && entered,
                "generation accepts a lease while active");
            InternalAccess.GenerationRevoke(generation);
            checks.Check(!InternalAccess.GenerationActive(generation) && token.IsCancellationRequested,
                "revoke flips active state and cancels the issued token");

            var drain = InternalAccess.GenerationDrain(generation, CancellationToken.None);
            await Task.Delay(100);
            checks.Check(!drain.IsCompleted && !InternalAccess.GenerationDisposed(generation),
                "drain waits for the in-flight lease and does not dispose early");
            InternalAccess.GenerationExit(generation);
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(InternalAccess.GenerationDisposed(generation), "drain disposes the CTS only after the last lease exits");
            checks.Check(!InternalAccess.GenerationTryEnter(generation, out _),
                "revoked generation rejects new leases without touching the disposed CTS");
            InternalAccess.GenerationRevoke(generation);
            await InternalAccess.GenerationDrain(generation, CancellationToken.None);
            checks.Check(InternalAccess.GenerationDisposed(generation), "repeat revoke/drain is idempotent and safe");

            var retry = InternalAccess.NewGeneration();
            checks.Check(InternalAccess.GenerationTryEnter(retry, out _), "retry generation accepts a lease");
            InternalAccess.GenerationRevoke(retry);
            using var shutdownCts = new CancellationTokenSource();
            var cancelledDrain = InternalAccess.GenerationDrain(retry, shutdownCts.Token);
            shutdownCts.Cancel();
            try { await cancelledDrain; } catch (OperationCanceledException) { }
            checks.Check(!InternalAccess.GenerationDisposed(retry),
                "cancelled shutdown wait keeps the CTS alive for a later retry");
            InternalAccess.GenerationExit(retry);
            await InternalAccess.GenerationDrain(retry, CancellationToken.None);
            checks.Check(InternalAccess.GenerationDisposed(retry),
                "retried drain releases the CTS after the lease exits");
        }

        async Task RunRuntimeLifecycleAsync()
        {
            var artifactDir = Path.Combine(root, "artifacts-lifecycle");
            Directory.CreateDirectory(artifactDir);
            await File.WriteAllTextAsync(Path.Combine(artifactDir, "patch-stale.patch"), "diff");

            var runtime = new SubagentRuntime(new NoNetworkClient(), new NullDispatcher(), "m", root, root,
                artifactDirectory: artifactDir, userHome: root);

            checks.Check(runtime.IsActive, "runtime reports active before dispose");
            checks.Check(runtime.BuildPromptSection().Contains("可用子代理"), "prompt section present before dispose");
            var listBefore = await runtime.DispatchAsync(new PureToolCall("l1", "subagent", "{\"action\":\"list\"}"));
            checks.Check(listBefore.Success && listBefore.Content.Contains("explore"), "runtime lists agents before dispose");

            await runtime.DisposeAsync();
            checks.Check(!runtime.IsActive, "runtime reports inactive after dispose");
            checks.Check(!Directory.Exists(artifactDir), "dispose cleans session subagent artifact directory");

            var listAfter = await runtime.DispatchAsync(new PureToolCall("l2", "subagent", "{\"action\":\"list\"}"));
            checks.Check(!listAfter.Success && listAfter.Content.Contains("关闭"), "runtime rejects list after dispose");
            var runAfter = await runtime.DispatchAsync(new PureToolCall("r1", "subagent", "{\"agent\":\"explore\",\"prompt\":\"x\"}"));
            checks.Check(!runAfter.Success && runAfter.Content.Contains("关闭"), "runtime rejects run after dispose");
            checks.Check(runtime.BuildPromptSection().Length == 0, "prompt section is empty after dispose");
            checks.Check(await runtime.RunUtilityAsync("x", CancellationToken.None) is null, "utility run falls back to null after dispose");

            await runtime.DisposeAsync();
            await runtime.DisposeAsync();
            checks.Check(true, "repeated dispose is idempotent");
        }

        async Task RunInflightRunnerAsync()
        {
            var generation = InternalAccess.NewGeneration();
            var blocking = new BlockingClient();
            using var runner = new SubagentRunner(AgentRegistry.Discover(root, root), blocking,
                new NullDispatcher(), "m", root, projectRoot: root, userHome: root);
            InternalAccess.SetLifetime(runner, generation);

            var run = runner.RunAsync(new SubagentTaskSpec("等待撤销", Agent: "explore"), CancellationToken.None);
            await blocking.Started.WaitAsync(TimeSpan.FromSeconds(5));
            InternalAccess.GenerationRevoke(generation);
            var drain = InternalAccess.GenerationDrain(generation, CancellationToken.None);

            var completed = false;
            try
            {
                var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
                completed = true;
                checks.Check(!result.Success, "in-flight run returns a failed result after cancellation");
            }
            catch (OperationCanceledException)
            {
                completed = true;
                checks.Check(true, "in-flight run observes shutdown cancellation");
            }
            checks.Check(completed, "in-flight run completed after shutdown");
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(InternalAccess.GenerationDisposed(generation), "generation disposes after the in-flight run exits");
        }

        async Task RunInflightRuntimeAsync()
        {
            var blocking = new BlockingClient();
            var runtime = new SubagentRuntime(blocking, new NullDispatcher(), "m", root, root, userHome: root);
            var dispatch = runtime.DispatchAsync(new PureToolCall("d1", "subagent", "{\"agent\":\"explore\",\"prompt\":\"等待关闭\"}"));
            await blocking.Started.WaitAsync(TimeSpan.FromSeconds(5));

            var shutdown = runtime.DisposeAsync().AsTask();
            checks.Check(!runtime.IsActive, "dispose revokes runtime immediately before draining");
            try { await dispatch.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(!runtime.IsActive, "runtime stays revoked after dispose completes");
        }

        async Task RunIntegrationAsync()
        {
            var enabled = true;
            var runtime = new SubagentRuntime(new NoNetworkClient(), new NullDispatcher(), "m", root, root,
                policyProvider: () => SubagentPolicy.Default with { Enabled = enabled }, userHome: root);
            var engine = new PureCSharpAgentEngine(new NullDispatcher(), new NoNetworkClient());
            var session = new NativeCSharpChatSession(engine, "subagent-session", "m", subagents: runtime);

            checks.Check(ToolNames(session).Contains(NativeSubagentContract.ToolName),
                "session declares subagent tool while enabled");
            checks.Check(ToolDefinitions(session).Any(definition => definition.Name == NativeSubagentContract.ToolName),
                "session declares subagent schema while enabled");
            checks.Check(PromptMessages(session).Any(m => m.Role == PureAgentRole.System && m.Content.Contains("# 可用子代理")),
                "session prompt contains subagent section while enabled");

            enabled = false;
            checks.Check(!ToolNames(session).Contains(NativeSubagentContract.ToolName),
                "session stops declaring subagent tool when user policy disables it");
            checks.Check(PromptMessages(session).Any(m => m.Role == PureAgentRole.User && m.Content.Contains("【子代理已更新】\n（已移除）")),
                "session appends tail update when subagent is disabled without breaking prefix");

            await session.DisposeAsync();
            checks.Check(!runtime.IsActive, "session DisposeAsync also disposes owned subagent runtime");
        }
    }

    private static IReadOnlyList<string> ToolNames(NativeCSharpChatSession session) =>
        (IReadOnlyList<string>)typeof(NativeCSharpChatSession)
            .GetMethod("BuildToolNames", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, null)!;

    private static IReadOnlyList<PureToolDefinition> ToolDefinitions(NativeCSharpChatSession session) =>
        (IReadOnlyList<PureToolDefinition>)typeof(NativeCSharpChatSession)
            .GetMethod("BuildToolDefinitions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, null)!;

    private static IReadOnlyList<PureAgentMessage> PromptMessages(NativeCSharpChatSession session)
    {
        var method = typeof(NativeCSharpChatSession).GetMethod("BuildTurnMessages",
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(string), typeof(IReadOnlyList<PureImageAttachment>) }, null)!;
        return (IReadOnlyList<PureAgentMessage>)method.Invoke(session, new object?[] { "check", null })!;
    }

    private sealed class NullDispatcher : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PureToolResult(call.Id, true, "{}"));
    }

    private sealed class NoNetworkClient : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Model/API access prohibited in shutdown tests");
    }

    private sealed class BlockingClient : IPureModelClient
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;
        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        }
    }
}
