using Fufucode.Core;

namespace Fufucode.Fui.Tests;

internal static class CredentialResolverTests
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(
            Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath(),
            "fui-credentials-" + Guid.NewGuid().ToString("N")));
        var layout = new AppDataLayout(root.FullName);
        layout.EnsureCreated();
        var settings = Path.Combine(root.FullName, "settings.json");
        try
        {
            await File.WriteAllTextAsync(settings, """
                {"version":1,"selectedModel":"auto/deepseek-v4.1-flash","endpoint":{"providerName":"Magpie","baseUrl":"http://127.0.0.1:3425/v1","modelId":"auto/deepseek-v4.1-flash","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","api":"openai-completions"}}
                """);
            var resolver = new LocalMagpieCredentialResolver(layout, new StaticResolver(null));
            Check(await resolver.ResolveAsync(LocalMagpieCredentialResolver.MagpieEnvironmentVariable) ==
                  LocalMagpieCredentialResolver.LocalMagpieKey,
                "local Magpie endpoint did not resolve the unified local gateway key");
            Check(LocalMagpieCredentialResolver.LocalMagpieKey == "magpie-fufucode",
                "local Magpie key should match unified fufu-magpie agent id 'fufucode'");

            var explicitResolver = new LocalMagpieCredentialResolver(layout, new StaticResolver("explicit"));
            Check(await explicitResolver.ResolveAsync(LocalMagpieCredentialResolver.MagpieEnvironmentVariable) == "explicit",
                "explicit credential did not win over the local fallback");

            Check(await LocalMagpieCredentialResolver.ResolveForEndpointAsync(
                    "Magpie", "http://127.0.0.1:3425/v1", LocalMagpieCredentialResolver.MagpieEnvironmentVariable,
                    new StaticResolver(null)) == LocalMagpieCredentialResolver.LocalMagpieKey,
                "draft local Magpie endpoint did not resolve the unified local gateway key");
            Check(await LocalMagpieCredentialResolver.ResolveForEndpointAsync(
                    "Magpie", "https://magpie.example.invalid/v1", LocalMagpieCredentialResolver.MagpieEnvironmentVariable,
                    new StaticResolver(null)) is null,
                "draft remote Magpie endpoint incorrectly received the local key");

            // External settings update (e.g. Magpie changing selectedModel) must survive an unrelated in-process Update.
            var store = new AppSettingsStore(layout);
            Check(store.Current.SelectedModel == "auto/deepseek-v4.1-flash", "initial model loaded");
            await File.WriteAllTextAsync(settings, """
                {"version":1,"selectedModel":"codex/gpt-6.2-astra","thinkingLevel":"high","endpoint":{"providerName":"Magpie","baseUrl":"http://127.0.0.1:3425/v1","modelId":"codex/gpt-6.2-astra","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","api":"openai-completions"}}
                """);
            var updated = store.Update(s => s with { Theme = "dark" });
            Check(updated.Theme == "dark", "in-process theme change applied");
            Check(updated.SelectedModel == "codex/gpt-6.2-astra" &&
                  updated.ThinkingLevel == "high" &&
                  updated.Endpoint?.ModelId == "codex/gpt-6.2-astra",
                "external Magpie settings update was overwritten by stale in-memory snapshot");

            await File.WriteAllTextAsync(settings, """
                {"version":1,"endpoint":{"providerName":"Magpie","baseUrl":"https://magpie.example.invalid/v1","modelId":"x","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","api":"openai-completions"}}
                """);
            Check(await resolver.ResolveAsync(LocalMagpieCredentialResolver.MagpieEnvironmentVariable) is null,
                "remote Magpie endpoint incorrectly received the local key");
            Check(!LocalMagpieCredentialResolver.IsLocalMagpieEndpoint(settings),
                "remote Magpie endpoint was classified as local");
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class StaticResolver(string? value) : ICredentialResolver
    {
        public ValueTask<string?> ResolveAsync(string environmentVariable, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(value);
    }
}
