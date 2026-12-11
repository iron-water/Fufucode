using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Daemon;
using static FuFuCode.Fui.Tests.RuntimeTests;

namespace FuFuCode.Fui.Tests;

internal static class ProviderRuntimeTests
{
    internal static async Task RunAsync()
    {
        var previousRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var root = Directory.CreateTempSubdirectory("fui-provider-runtime-");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var firstCredential = "FUI_HOT_FIRST_" + Guid.NewGuid().ToString("N");
        var secondCredential = "FUI_HOT_SECOND_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(firstCredential, "loopback-fixture");
        Environment.SetEnvironmentVariable(secondCredential, "loopback-fixture");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var project = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
            await using var first = new Loopback
            {
                Models = """{"data":[{"id":"first-model","context_length":64000}]}"""
            };
            await using var second = new Loopback
            {
                Models = """{"data":[{"id":"second-model","context_length":128000}]}"""
            };
            new AppSettingsStore(layout).Update(settings => settings with
            {
                Endpoint = new("first", first.Url, "first-model", firstCredential)
            });

            await using var host = await HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] }, ct);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            Check(session.Model == "first-model", "hot-swap fixture did not start on the first endpoint");
            second.When("hot-swap", false, Frame(new { content = "HOT-SWAP-OK" }, "stop"));
            var replacement = await session.ReconnectWithEndpointAsync(new CompatibleEndpoint(
                "second", second.Url, "second-model", secondCredential), ct);
            Check(ReferenceEquals(session, replacement),
                "endpoint replacement rebuilt the session and reacquired its live lease");
            Check(session.Model == "second-model", "hot swap did not publish the new model");

            await session.SendAsync("hot-swap", ct);
            var events = await Until(session,
                ev => ev is TuiEvent.Status { Text: "已完成", Busy: false }, ct, second);
            Check(events.OfType<TuiEvent.Message>().Any(message =>
                    message.Kind == "assistant" && message.Text.Contains("HOT-SWAP-OK", StringComparison.Ordinal)),
                "hot-swapped endpoint never produced an assistant response");
            Check(second.Choices.Any(choice => choice is { Prompt: "hot-swap", Model: "second-model" }),
                "request did not reach the replacement endpoint with the selected model");
            Check(first.Choices.IsEmpty, "old endpoint received a request after the hot swap");
        }
        finally
        {
            Environment.SetEnvironmentVariable(firstCredential, null);
            Environment.SetEnvironmentVariable(secondCredential, null);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, previousRoot);
            if (root.Exists) ScratchDirectory.Release(root);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
