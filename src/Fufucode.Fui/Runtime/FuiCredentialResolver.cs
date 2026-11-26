using System.Text.Json;
using Fufucode.Core;

namespace Fufucode.Fui;

/// <summary>
/// Resolves normal provider keys from the Windows vault/environment.
/// A same-machine Magpie gateway also accepts its documented local key, so an
/// agent-plugin selection works after starting <c>fui</c> normally instead of
/// requiring a special environment-injected launcher.
/// </summary>
internal sealed class FuiCredentialResolver : ICredentialResolver
{
    internal const string MagpieEnvironmentVariable = "MAGPIE_API_KEY";
    internal static readonly string LocalMagpieKey = string.Concat("magpie", "-", "fui");

    private readonly string _settingsPath;
    private readonly ICredentialResolver _primary;

    internal FuiCredentialResolver(AppDataLayout layout, ICredentialResolver? primary = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _settingsPath = Path.Combine(layout.Root, "settings.json");
        _primary = primary ?? (OperatingSystem.IsWindows()
            ? new WindowsPasswordVaultCredentialResolver()
            : new EnvironmentCredentialResolver());
    }

    public async ValueTask<string?> ResolveAsync(string environmentVariable, CancellationToken cancellationToken = default)
    {
        var explicitKey = await _primary.ResolveAsync(environmentVariable, cancellationToken);
        if (!string.IsNullOrWhiteSpace(explicitKey)) return explicitKey;
        if (!string.Equals(environmentVariable, MagpieEnvironmentVariable, StringComparison.Ordinal)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return IsLocalMagpieEndpoint(_settingsPath) ? LocalMagpieKey : null;
    }

    internal static bool IsLocalMagpieEndpoint(string settingsPath)
    {
        try
        {
            if (!File.Exists(settingsPath)) return false;
            using var stream = new FileStream(settingsPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("endpoint", out var endpoint) ||
                endpoint.ValueKind != JsonValueKind.Object ||
                !endpoint.TryGetProperty("providerName", out var provider) ||
                provider.ValueKind != JsonValueKind.String ||
                !string.Equals(provider.GetString(), "Magpie", StringComparison.OrdinalIgnoreCase) ||
                !endpoint.TryGetProperty("baseUrl", out var baseUrl) ||
                baseUrl.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(baseUrl.GetString(), UriKind.Absolute, out var uri))
                return false;
            return uri.IsLoopback && uri.Scheme is "http" or "https";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
