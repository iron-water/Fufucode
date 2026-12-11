using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Diagnostics;
using static FuFuCode.PerformanceMonitor.Tests.TestUtil;

namespace FuFuCode.PerformanceMonitor.Tests;

internal static class RoundContextTests
{
    public static async Task RunAsync()
    {
        Check(!PerfTracer.Enabled, "round projection test starts without tracing");
        var model = new PausedModel();
        var engine = new PureCSharpAgentEngine(modelClient: model) { ContextLengthResolver = (_, _) => Task.FromResult<long?>(1000) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var turn = engine.RunTurnAsync(new([new(PureAgentRole.System, "system"), new(PureAgentRole.User, "hello")], ["read_file"], "fixture"), timeout.Token);
        await model.Started.Task.WaitAsync(timeout.Token);
        var pending = engine.InspectContext();
        Check(pending.State == ContextUsageState.AwaitingUsage && pending.HitRate == null && pending.Request?.CapacityTokens == 1000,
            "in-flight request carries its real capacity without a usage sample");
        var tools = pending.Request!.Parts.Single(p => p.Key == "tools");
        Check(tools.Tokens > tools.Name.Length && pending.Request.Parts.Count == 5, "implicit builtin schema included in five request categories");
        model.Finish.SetResult(new("ok", [], Usage: new(200, 3, CacheReadTokens: 150)));
        await turn;
        var sample = engine.InspectContext();
        Check(sample.HitRate == .75 && sample.WindowShare == .2 && sample.RemainingTokens == 800, "measured round without a performance sink");
        var authority = new ModelAuthority(() => ModelGrant.None, ModelGrant.None);
        var perms = new KernelPermissions();
        await using var catalog = new ScriptCatalog(Path.GetTempPath(), Path.GetTempPath(), authority, engine.Events, () => perms);
        var kernelTool = KernelCapability.For(engine.Events, perms, authority, scripts: catalog);
        var result = await kernelTool.Execute(new("inspect", "kernel", """{"action":"inspect"}"""), timeout.Token);
        using var json = JsonDocument.Parse(result.Content);
        var cache = json.RootElement.GetProperty("cache");
        Check(json.RootElement.GetProperty("prefix").GetString() == sample.Request?.Prefix && cache.GetProperty("hitRate").GetDouble() == .75 &&
            cache.GetProperty("sampleSequence").GetInt64() == sample.SampleSequence, "kernel(inspect) pulls the same sample");
    }

    private sealed class PausedModel : IPureModelClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<PureModelResponse> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        { Started.SetResult(); return Finish.Task.WaitAsync(cancellationToken); }
    }
}
