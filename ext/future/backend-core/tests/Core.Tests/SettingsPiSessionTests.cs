// 隔离存档：M6 设置经 Pi 启动路径应用到 FakePi 会话的回归（原 SettingsAndDiagnosticsTests.RunAsync 前半段）。
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Pi;

internal static class SettingsPiSessionTests
{
    private sealed class FixtureCredential : ICredentialResolver
    {
        public ValueTask<string?> ResolveAsync(string name, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<string?>(name == "FUFUCODE_TEST_KEY" ? "private-fixture-key" : null);
    }
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }

    public static async Task RunAsync(string root, string fake, string dotnet)
    {
        var sessionLayout = new AppDataLayout(Path.Combine(root, "tmp", "m6-session-settings", Guid.NewGuid().ToString("N")));
        var projectPath = Path.Combine(sessionLayout.Root, "project");
        Directory.CreateDirectory(projectPath);
        var manager = new PersistentSessionManager(dotnet, fake, sessionLayout,
            requireApprovalBridge: false, credentialResolver: new FixtureCredential()) { Backends = TestBackends.All };
        manager.Settings.Update(s => s with { SelectedModel = "fixture/fixture-model", ThinkingLevel = "medium",
            ProxyUrl = "http://localhost:7890", Endpoint = new CompatibleEndpoint("fixture",
                "https://example.test/v1", "fixture-model", "FUFUCODE_TEST_KEY") });
        string sessionId;
        await using (var session = await manager.CreateAsync(projectPath, backend: BackendId.Pi))
        {
            sessionId = session.Session.Id;
            Check(session.Chat.CurrentModel == "fixture/fixture-model",
                "M6 new session adapter exposes the model selected after startup");
            var state = (await session.Coordinator.QueryStateAsync()).Data!.Value;
            Check(state.GetProperty("model").GetProperty("provider").GetString() == "fixture" &&
                state.GetProperty("model").GetProperty("id").GetString() == "fixture-model" &&
                state.GetProperty("thinkingLevel").GetString() == "medium" &&
                state.GetProperty("proxy").GetString() == "http://localhost:7890" &&
                state.GetProperty("fixtureKeyPresent").GetBoolean(),
                "M6 new session applies model, thinking, proxy and resolved endpoint key");
            var models = File.ReadAllText(Path.Combine(sessionLayout.LegacyPiAgentDirectory, "models.json"));
            Check(models.Contains("$FUFUCODE_TEST_KEY", StringComparison.Ordinal) &&
                !models.Contains("private-fixture-key", StringComparison.Ordinal),
                "M6 Pi models file references the process variable without writing its value");
        }
        manager.Settings.Update(s => s with { SelectedModel = "other/changed", ThinkingLevel = "high" });
        await using (var resumed = await manager.ResumeAsync(sessionId))
        {
            var state = (await resumed.Coordinator.QueryStateAsync()).Data!.Value;
            Check(!state.GetProperty("commandOrder").EnumerateArray().Any(x => x.GetString() == "set_model"),
                "M6 resume does not replace the session model from current app preferences");
        }
        manager.Settings.Update(s => s with { SelectedModel = null, ThinkingLevel = null, Endpoint = null });
        await using (var withoutEndpoint = await manager.CreateAsync(projectPath, backend: BackendId.Pi))
        {
            var models = File.ReadAllText(Path.Combine(sessionLayout.LegacyPiAgentDirectory, "models.json"));
            using var parsed = JsonDocument.Parse(models);
            Check(!parsed.RootElement.GetProperty("providers").TryGetProperty("fixture", out _) &&
                !File.Exists(Path.Combine(sessionLayout.AgentDirectory, "fufucode-provider.txt")),
                "M6 removing endpoint removes only its owned Pi provider");
        }

    }
}
