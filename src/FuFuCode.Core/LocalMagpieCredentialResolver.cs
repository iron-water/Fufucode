using System.Text.Json;

namespace FuFuCode.Core;

/// <summary>
/// Resolves provider keys from Windows Credential Manager / process environment.
/// When <c>settings.json</c> points at a same-machine loopback Magpie gateway and no
/// explicit <c>MAGPIE_API_KEY</c> is stored, falls back to Magpie's documented local
/// gateway key (<c>magpie-fufucode</c>) so Desktop App, FUI, and CLI all work out of
/// the box after selecting a model via the unified <c>fufu-magpie</c> agent plugin
/// without shell wrappers or environment injection. Remote endpoints never receive
/// the local fallback key.
/// </summary>
public sealed class LocalMagpieCredentialResolver : ICredentialResolver
{
    public const string MagpieEnvironmentVariable = "MAGPIE_API_KEY";
    public static readonly string LocalMagpieKey = string.Concat("magpie", "-", "fufucode");

    private readonly string _settingsPath;
    private readonly ICredentialResolver _primary;

    public LocalMagpieCredentialResolver(AppDataLayout layout, ICredentialResolver? primary = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _settingsPath = Path.Combine(layout.Root, "settings.json");
        _primary = primary ?? CreateDefaultPrimary();
    }

    public static ICredentialResolver CreateDefaultPrimary() =>
        OperatingSystem.IsWindows()
            ? new WindowsPasswordVaultCredentialResolver()
            : new EnvironmentCredentialResolver();

    public async ValueTask<string?> ResolveAsync(string environmentVariable, CancellationToken cancellationToken = default)
    {
        var explicitKey = await _primary.ResolveAsync(environmentVariable, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(explicitKey)) return explicitKey;
        if (!string.Equals(environmentVariable, MagpieEnvironmentVariable, StringComparison.Ordinal)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return IsLocalMagpieEndpoint(_settingsPath) ? LocalMagpieKey : null;
    }

    /// <summary>
    /// Resolves a credential for an in-progress endpoint draft (before it is persisted to
    /// <c>settings.json</c>), falling back to <see cref="LocalMagpieKey"/> only when the
    /// draft targets a same-machine loopback Magpie gateway with <see cref="MagpieEnvironmentVariable"/>.
    /// </summary>
    public static async ValueTask<string?> ResolveForEndpointAsync(
        string? providerName,
        string? baseUrl,
        string environmentVariable,
        ICredentialResolver? primary = null,
        CancellationToken cancellationToken = default)
    {
        var resolver = primary ?? CreateDefaultPrimary();
        var explicitKey = await resolver.ResolveAsync(environmentVariable, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(explicitKey)) return explicitKey;
        if (!string.Equals(environmentVariable, MagpieEnvironmentVariable, StringComparison.Ordinal)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return IsLocalMagpieEndpoint(providerName, baseUrl) ? LocalMagpieKey : null;
    }

    public static bool IsLocalMagpieEndpoint(string? providerName, string? baseUrl)
    {
        if (!string.Equals(providerName?.Trim(), "Magpie", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri))
            return false;
        return uri.IsLoopback && uri.Scheme is "http" or "https";
    }

    public static bool IsLocalMagpieEndpoint(string settingsPath)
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
                !endpoint.TryGetProperty("baseUrl", out var baseUrl) ||
                baseUrl.ValueKind != JsonValueKind.String)
                return false;
            return IsLocalMagpieEndpoint(provider.GetString(), baseUrl.GetString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
