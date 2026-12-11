using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;

namespace FuFuCode.Cli;

/// <summary>Settings commands never start Pi. Optional settings accept the literal null to clear them.</summary>
public static class CliSettingsCommands
{
    public const string CredentialStatusKey = "endpointCredentialConfigured";
    public const string CredentialKey = "endpointCredential";
    public const string FumoShellKey = "fumo.shell";
    public const string FumoShellProfileKey = "fumo.shell-profile";
    public const string FumoCommandTimeoutKey = "fumo.command-timeout";
    public const string FumoNativeWebSearchKey = "fumo.native-web-search";
    public const string SecurityResetKey = "security.reset";
    public const string ClearAlwaysAllowKey = "security.clear-always-allow";

    public const string SupportedKeys =
        "selectedModel, thinkingLevel, theme, proxyUrl, endpoint, endpointCredential, " +
        "fumo.checkpoints, fumo.shell, fumo.shell-profile, fumo.command-timeout, fumo.native-web-search, " +
        "fumo.write-isolation, fumo.disable-isolation-in-full, fumo.writable-roots, fumo.model-grants, " +
        "fumo.subagents.*, security.enabled, security.high-risk-command, security.injection-protection, " +
        "security.sensitive-data, security.audit, security.remote-http, security.local-http; " +
        "endpointCredentialConfigured is read-only";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="arguments">Command arguments after settings: get [key] or set key value.</param>
    public static async Task RunAsync(IReadOnlyList<string> arguments, AppSettingsStore settings,
        ICredentialResolver credentials, bool json, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        if (arguments.Count is 1 or 2 && arguments[0] == "get")
        {
            var values = await ReadAsync(settings, arguments.Count == 2 ? arguments[1] : null,
                credentials, cancellationToken);
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(values, JsonOptions));
            else foreach (var pair in values)
                await output.WriteLineAsync($"{pair.Key}={Format(pair.Value)}");
            return;
        }
        if (arguments.Count == 3 && arguments[0] == "set")
        {
            var key = arguments[1];
            var value = arguments[2];
            if (key == CredentialKey)
            {
                if (settings.Current.Endpoint is not { } endpoint)
                    throw new ArgumentException("Configure endpoint before its credential.");
                if (credentials is not ICredentialStore store)
                    throw new InvalidOperationException("Credential storage is unavailable on this platform; configure the endpoint environment variable externally.");
                if (value == "null") store.Delete(endpoint.ApiKeyEnvironmentVariable);
                else store.Save(endpoint.ApiKeyEnvironmentVariable, value);
                var configured = !string.IsNullOrWhiteSpace(await credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, cancellationToken));
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { key, updated = true, configured })
                    : $"{CredentialStatusKey}={(configured ? "true" : "false")}");
                return;
            }
            if (string.Equals(key, SecurityResetKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!SecurityPolicyKeys.ParseBool(value, key))
                    throw new ArgumentException($"{key} requires true.");
                new SecurityPolicyStore(settings.DataRoot).Update(_ => new SecuritySettings());
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { key, updated = true }) : $"{key}=true");
                return;
            }
            if (string.Equals(key, ClearAlwaysAllowKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!SecurityPolicyKeys.ParseBool(value, key))
                    throw new ArgumentException($"{key} requires true.");
                ApprovalRuleStore.Clear(settings.DataRoot);
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { key, updated = true }) : $"{key}=true");
                return;
            }
            if (SecurityPolicyKeys.IsKnown(key))
            {
                var policyStore = new SecurityPolicyStore(settings.DataRoot);
                var updatedPolicy = policyStore.Update(current => SecurityPolicyKeys.Apply(current, key, value));
                if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key, updated = true }));
                else await output.WriteLineAsync($"{key}={Format(SecurityPolicyKeys.Read(updatedPolicy, key))}");
                return;
            }
            ValidateWritableKey(key);
            // Validation and persistence are atomic in AppSettingsStore.Update.
            var updated = settings.Update(current => Change(current, key, value));
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key, updated = true }));
            else await output.WriteLineAsync($"{key}={Format(Value(updated, key))}");
            return;
        }
        throw new ArgumentException("Usage: settings get [key] | settings set <key> <value>.");
    }

    public static async Task SetModelAsync(PersistentSession session, AppSettingsStore settings, string providerModel,
        bool json, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        var model = await SessionModelPreference.ApplyAsync(session, settings, providerModel, cancellationToken);
        if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { model, saved = true }));
        else await output.WriteLineAsync($"{model} (saved as application default)");
    }

    public static async Task SetModelAsync(RemoteAppSession session, AppSettingsStore settings, string providerModel,
        bool json, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(output);
        var state = await session.Remote.SetModelAsync(providerModel, null, cancellationToken).ConfigureAwait(false);
        var confirmed = state.Model ?? providerModel;
        settings.Update(current => current with { SelectedModel = confirmed });
        if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { model = confirmed, saved = true }));
        else await output.WriteLineAsync($"{confirmed} (saved as application default)");
    }

    private static async Task<Dictionary<string, object?>> ReadAsync(AppSettingsStore store, string? key,
        ICredentialResolver credentials, CancellationToken cancellationToken)
    {
        var settings = store.Current;
        if (key is not null && key is not (CredentialStatusKey or CredentialKey) && !SecurityPolicyKeys.IsKnown(key))
            ValidateWritableKey(key);
        var values = new Dictionary<string, object?>();
        if (key is not null && SecurityPolicyKeys.IsKnown(key))
        {
            var policy = new SecurityPolicyStore(store.DataRoot).Current;
            values.Add(key, SecurityPolicyKeys.Read(policy, key));
            return values;
        }
        var keys = key is null
            ? new[]
            {
                SettingKeys.Model, SettingKeys.ThinkingLevel, SettingKeys.Theme,
                SettingKeys.ProxyUrl, SettingKeys.Endpoint,
                SettingKeys.FumoCheckpoints, FumoShellKey, FumoShellProfileKey, FumoCommandTimeoutKey, FumoNativeWebSearchKey,
                CredentialStatusKey
            }.Concat(SecurityPolicyKeys.AllKeys).ToArray()
            : new[] { key };
        SecuritySettings? loadedPolicy = null;
        foreach (var name in keys)
        {
            if (name is CredentialStatusKey or CredentialKey)
            {
                var resolved = settings.Endpoint is { } endpoint
                    ? await credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, cancellationToken) : null;
                values.Add(name, !string.IsNullOrWhiteSpace(resolved));
            }
            else if (SecurityPolicyKeys.IsKnown(name))
            {
                loadedPolicy ??= new SecurityPolicyStore(store.DataRoot).Current;
                values.Add(name, SecurityPolicyKeys.Read(loadedPolicy, name));
            }
            else values.Add(name, Value(settings, name));
        }
        return values;
    }

    private static object? Value(AppSettings settings, string key) => key switch
    {
        SettingKeys.Model => settings.SelectedModel,
        SettingKeys.ThinkingLevel => settings.ThinkingLevel,
        SettingKeys.Theme => settings.Theme,
        SettingKeys.ProxyUrl => settings.ProxyUrl,
        SettingKeys.Endpoint => settings.Endpoint,
        SettingKeys.FumoCheckpoints => (settings.Fumo ?? new FumoSettings()).EffectiveCheckpoints,
        FumoShellKey => (settings.Fumo ?? new FumoSettings()).Shell ?? "auto",
        FumoShellProfileKey => (settings.Fumo ?? new FumoSettings()).LoadShellProfile,
        FumoCommandTimeoutKey => (settings.Fumo ?? new FumoSettings()).CommandTimeoutSeconds,
        FumoNativeWebSearchKey => (settings.Fumo ?? new FumoSettings()).NativeWebSearch,
        _ => throw new ArgumentException("Unsupported setting key. Supported: " + SupportedKeys)
    };

    private static void ValidateWritableKey(string key)
    {
        if (key is not (SettingKeys.Model or SettingKeys.ThinkingLevel or SettingKeys.Theme or SettingKeys.ProxyUrl or SettingKeys.Endpoint
            or SettingKeys.FumoCheckpoints or FumoShellKey or FumoShellProfileKey or FumoCommandTimeoutKey or FumoNativeWebSearchKey))
            throw new ArgumentException("Unsupported or read-only setting key. Supported: " + SupportedKeys);
    }

    private static AppSettings Change(AppSettings current, string key, string value)
    {
        var optional = value == "null" ? null : value;
        return key switch
        {
            SettingKeys.Model => current with { SelectedModel = ValidateModel(optional) },
            SettingKeys.ThinkingLevel => current with { ThinkingLevel = optional },
            SettingKeys.Theme => current with { Theme = value },
            SettingKeys.ProxyUrl => current with { ProxyUrl = optional },
            SettingKeys.Endpoint => current with { Endpoint = ParseEndpoint(optional) },
            SettingKeys.FumoCheckpoints => UpdateFumo(current, f => f with { Checkpoints = optional is null ? FumoSettings.CheckpointsAuto : FumoSettings.NormalizeCheckpointsMode(optional) }),
            FumoShellKey => UpdateFumo(current, f => f with { Shell = ParseShell(optional) }),
            FumoShellProfileKey => UpdateFumo(current, f => f with { LoadShellProfile = SecurityPolicyKeys.ParseBool(value, key) }),
            FumoCommandTimeoutKey => UpdateFumo(current, f => f with { CommandTimeoutSeconds = SecurityPolicyKeys.ParseOptionalPositiveInt(value, key, FumoSettings.MaxCommandTimeoutSeconds) ?? new FumoSettings().CommandTimeoutSeconds }),
            FumoNativeWebSearchKey => UpdateFumo(current, f => f with { NativeWebSearch = SecurityPolicyKeys.ParseBool(value, key) }),
            _ => throw new ArgumentException("Unsupported setting key.")
        };
    }

    private static AppSettings UpdateFumo(AppSettings current, Func<FumoSettings, FumoSettings> change)
    {
        var next = change(current.Fumo ?? new FumoSettings());
        return current with { Fumo = next == new FumoSettings() ? null : next };
    }

    private static string? ParseShell(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        return CommandShells.Find(raw.Trim())?.Id
            ?? throw new ArgumentException($"未知命令解释器：{raw}。");
    }

    private static string? ValidateModel(string? value)
    {
        if (value is not null) SessionModelPreference.Parse(value);
        return value;
    }

    private static CompatibleEndpoint? ParseEndpoint(string? value)
    {
        if (value is null) return null;
        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            // 可选 api：openai-completions / openai-responses / anthropic-messages（缺省为 Chat Completions）。
            var hasApi = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("api", out _);
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != (hasApi ? 5 : 4))
                throw new ArgumentException("endpoint requires providerName, baseUrl, modelId and apiKeyEnvironmentVariable (api optional).");
            string Field(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! :
                throw new ArgumentException("endpoint requires providerName, baseUrl, modelId and apiKeyEnvironmentVariable.");
            return new CompatibleEndpoint(Field("providerName"), Field("baseUrl"), Field("modelId"), Field("apiKeyEnvironmentVariable"),
                Api: hasApi ? Field("api") : null);
        }
        catch (JsonException) { throw new ArgumentException("endpoint must be a valid JSON object or null."); }
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        string text => text,
        bool flag => flag ? "true" : "false",
        _ => JsonSerializer.Serialize(value, JsonOptions)
    };
}
