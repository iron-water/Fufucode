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
                {"version":1,"endpoint":{"providerName":"Magpie","baseUrl":"http://127.0.0.1:3425/v1","modelId":"auto/deepseek-v4.1-flash","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","api":"openai-completions"}}
                """);
            var resolver = new FuiCredentialResolver(layout, new StaticResolver(null));
            Check(await resolver.ResolveAsync(FuiCredentialResolver.MagpieEnvironmentVariable) ==
                  FuiCredentialResolver.LocalMagpieKey,
                "local Magpie endpoint did not resolve the local gateway key");

            var explicitResolver = new FuiCredentialResolver(layout, new StaticResolver("explicit"));
            Check(await explicitResolver.ResolveAsync(FuiCredentialResolver.MagpieEnvironmentVariable) == "explicit",
                "explicit credential did not win over the local fallback");

            await File.WriteAllTextAsync(settings, """
                {"version":1,"endpoint":{"providerName":"Magpie","baseUrl":"https://magpie.example.invalid/v1","modelId":"x","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","api":"openai-completions"}}
                """);
            Check(await resolver.ResolveAsync(FuiCredentialResolver.MagpieEnvironmentVariable) is null,
                "remote Magpie endpoint incorrectly received the local key");
            Check(!FuiCredentialResolver.IsLocalMagpieEndpoint(settings),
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
