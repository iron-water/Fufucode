using System.Globalization;
using Fufucode.Core.Backend;

namespace Fufucode.Core.Security;

/// <summary>
/// App、FUI 与 CLI 共享的 <see cref="SecuritySettings"/> 键值解析与修改器（单一事实源）。
/// 所有变更都写入同一个 <c>&lt;dataRoot&gt;/security.json</c>。
/// </summary>
public static class SecurityPolicyKeys
{
    public const string WriteIsolation = "fumo.write-isolation";
    public const string DisableIsolationInFull = "fumo.disable-isolation-in-full";
    public const string WritableRoots = "fumo.writable-roots";
    public const string ModelGrants = "fumo.model-grants";
    public const string SubagentsEnabled = "fumo.subagents.enabled";
    public const string SubagentsWorkspaces = "fumo.subagents.workspaces";
    public const string SubagentsEffects = "fumo.subagents.effects";
    public const string SubagentsMaxConcurrency = "fumo.subagents.max-concurrency";
    public const string SubagentsMaxDepth = "fumo.subagents.max-depth";
    public const string SubagentsMaxBatchSize = "fumo.subagents.max-batch-size";
    public const string SubagentsAllowBackground = "fumo.subagents.allow-background";
    public const string SubagentsAllowFork = "fumo.subagents.allow-fork";
    public const string SubagentsAllowAdHoc = "fumo.subagents.allow-ad-hoc";
    public const string SubagentsAllowModelOverride = "fumo.subagents.allow-model-override";
    public const string SubagentsDefaultModel = "fumo.subagents.default-model";
    public const string SubagentsAllowedModels = "fumo.subagents.allowed-models";
    public const string SubagentsAllowSkills = "fumo.subagents.allow-skills";
    public const string SubagentsAllowMcp = "fumo.subagents.allow-mcp";
    public const string SubagentsAllowScripts = "fumo.subagents.allow-scripts";
    public const string SubagentsAllowExtensions = "fumo.subagents.allow-extensions";
    public const string SubagentsMaxTurns = "fumo.subagents.max-turns";
    public const string SubagentsTimeout = "fumo.subagents.timeout";

    public const string SecurityEnabled = "security.enabled";
    public const string SecurityHighRiskCommand = "security.high-risk-command";
    public const string SecurityInjectionProtection = "security.injection-protection";
    public const string SecuritySensitiveData = "security.sensitive-data";
    public const string SecurityAudit = "security.audit";
    public const string SecurityRemoteHttp = "security.remote-http";
    public const string SecurityLocalHttp = "security.local-http";

    public static readonly IReadOnlyList<string> AllKeys =
    [
        WriteIsolation, DisableIsolationInFull, WritableRoots, ModelGrants,
        SubagentsEnabled, SubagentsWorkspaces, SubagentsEffects, SubagentsMaxConcurrency, SubagentsMaxDepth,
        SubagentsMaxBatchSize, SubagentsAllowBackground, SubagentsAllowFork, SubagentsAllowAdHoc,
        SubagentsAllowModelOverride, SubagentsDefaultModel, SubagentsAllowedModels,
        SubagentsAllowSkills, SubagentsAllowMcp, SubagentsAllowScripts, SubagentsAllowExtensions,
        SubagentsMaxTurns, SubagentsTimeout,
        SecurityEnabled, SecurityHighRiskCommand, SecurityInjectionProtection,
        SecuritySensitiveData, SecurityAudit, SecurityRemoteHttp, SecurityLocalHttp
    ];

    private static readonly HashSet<string> KeySet = new(AllKeys, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string key) => !string.IsNullOrWhiteSpace(key) && KeySet.Contains(key.Trim());

    public static object? Read(SecuritySettings s, string key) => key.Trim().ToLowerInvariant() switch
    {
        WriteIsolation => s.WriteIsolation,
        DisableIsolationInFull => s.DisableIsolationInFullMode,
        WritableRoots => s.WritableRoots,
        ModelGrants => FormatModelGrants(s.ModelGrants),
        SubagentsEnabled => s.Subagents.Enabled,
        SubagentsWorkspaces => FormatWorkspaces(s.Subagents.AllowedWorkspaces),
        SubagentsEffects => FormatEffects(s.Subagents.AllowedEffects),
        SubagentsMaxConcurrency => s.Subagents.MaxConcurrency,
        SubagentsMaxDepth => s.Subagents.MaxDepth,
        SubagentsMaxBatchSize => s.Subagents.MaxBatchSize,
        SubagentsAllowBackground => s.Subagents.AllowBackground,
        SubagentsAllowFork => s.Subagents.AllowFork,
        SubagentsAllowAdHoc => s.Subagents.AllowAdHoc,
        SubagentsAllowModelOverride => s.Subagents.AllowModelOverride,
        SubagentsDefaultModel => s.Subagents.DefaultModel,
        SubagentsAllowedModels => s.Subagents.AllowedModels,
        SubagentsAllowSkills => s.Subagents.AllowSkills,
        SubagentsAllowMcp => s.Subagents.AllowMcp,
        SubagentsAllowScripts => s.Subagents.AllowScripts,
        SubagentsAllowExtensions => s.Subagents.AllowExtensions,
        SubagentsMaxTurns => s.Subagents.MaxTurnsCeiling,
        SubagentsTimeout => s.Subagents.TimeoutCeilingSeconds,
        SecurityEnabled => s.Enabled,
        SecurityHighRiskCommand => s.BehaviorReviewEnabled,
        SecurityInjectionProtection => s.InjectionProtectionEnabled,
        SecuritySensitiveData => s.SensitiveDataProtectionEnabled,
        SecurityAudit => s.AuditEnabled,
        SecurityRemoteHttp => s.RemoteHttpAction.ToString().ToLowerInvariant(),
        SecurityLocalHttp => s.LocalHttpAction.ToString().ToLowerInvariant(),
        _ => throw new ArgumentException($"未知策略键：{key}")
    };

    public static SecuritySettings Apply(SecuritySettings s, string key, string rawValue) => key.Trim().ToLowerInvariant() switch
    {
        WriteIsolation => s with { WriteIsolation = ParseBool(rawValue, key) },
        DisableIsolationInFull => s with { DisableIsolationInFullMode = ParseBool(rawValue, key) },
        WritableRoots => s with { WritableRoots = ParseWritableRoots(rawValue) },
        ModelGrants => s with { ModelGrants = ParseModelGrants(rawValue) },
        SubagentsEnabled => s with { Subagents = s.Subagents with { Enabled = ParseBool(rawValue, key) } },
        SubagentsWorkspaces => s with { Subagents = s.Subagents with { AllowedWorkspaces = ParseWorkspaces(rawValue) } },
        SubagentsEffects => s with { Subagents = s.Subagents with { AllowedEffects = ParseEffects(rawValue) } },
        SubagentsMaxConcurrency => s with { Subagents = s.Subagents with { MaxConcurrency = ParseOptionalPositiveInt(rawValue, key) } },
        SubagentsMaxDepth => s with { Subagents = s.Subagents with { MaxDepth = ParseOptionalNonNegativeInt(rawValue, key) } },
        SubagentsMaxBatchSize => s with { Subagents = s.Subagents with { MaxBatchSize = ParseOptionalPositiveInt(rawValue, key) } },
        SubagentsAllowBackground => s with { Subagents = s.Subagents with { AllowBackground = ParseBool(rawValue, key) } },
        SubagentsAllowFork => s with { Subagents = s.Subagents with { AllowFork = ParseBool(rawValue, key) } },
        SubagentsAllowAdHoc => s with { Subagents = s.Subagents with { AllowAdHoc = ParseBool(rawValue, key) } },
        SubagentsAllowModelOverride => s with { Subagents = s.Subagents with { AllowModelOverride = ParseBool(rawValue, key) } },
        SubagentsDefaultModel => s with { Subagents = s.Subagents with { DefaultModel = ParseOptionalString(rawValue) } },
        SubagentsAllowedModels => s with { Subagents = s.Subagents with { AllowedModels = ParseAllowedModels(rawValue) } },
        SubagentsAllowSkills => s with { Subagents = s.Subagents with { AllowSkills = ParseBool(rawValue, key) } },
        SubagentsAllowMcp => s with { Subagents = s.Subagents with { AllowMcp = ParseBool(rawValue, key) } },
        SubagentsAllowScripts => s with { Subagents = s.Subagents with { AllowScripts = ParseBool(rawValue, key) } },
        SubagentsAllowExtensions => s with { Subagents = s.Subagents with { AllowExtensions = ParseBool(rawValue, key) } },
        SubagentsMaxTurns => s with { Subagents = s.Subagents with { MaxTurnsCeiling = ParseOptionalPositiveInt(rawValue, key) } },
        SubagentsTimeout => s with { Subagents = s.Subagents with { TimeoutCeilingSeconds = ParseOptionalPositiveInt(rawValue, key, max: 3600) } },
        SecurityEnabled => s with { Enabled = ParseBool(rawValue, key) },
        SecurityHighRiskCommand => s with { BehaviorReviewEnabled = ParseBool(rawValue, key) },
        SecurityInjectionProtection => s with { InjectionProtectionEnabled = ParseBool(rawValue, key) },
        SecuritySensitiveData => s with { SensitiveDataProtectionEnabled = ParseBool(rawValue, key) },
        SecurityAudit => s with { AuditEnabled = ParseBool(rawValue, key) },
        SecurityRemoteHttp => s with { RemoteHttpAction = ParseAction(rawValue, key) },
        SecurityLocalHttp => s with { LocalHttpAction = ParseAction(rawValue, key) },
        _ => throw new ArgumentException($"未知策略键：{key}")
    };

    public static string FormatModelGrants(ModelGrant grants)
    {
        if (grants == ModelGrant.None) return "none";
        if (grants == ModelGrant.All) return "all";
        var names = ModelAuthority.Labels.Keys.Where(flag => grants.HasFlag(flag)).Select(flag => flag.ToString());
        return string.Join(',', names);
    }

    public static ModelGrant ParseModelGrants(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.None;
        if (trimmed.Equals("defaults", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.Defaults;
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.All;
        var result = ModelGrant.None;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<ModelGrant>(token, ignoreCase: true, out var parsed) && (parsed & ~ModelGrant.All) == 0)
            {
                result |= parsed;
                continue;
            }
            throw new ArgumentException($"未知模型授权项：{token}。可选：none、defaults、all 或 {string.Join("、", ModelAuthority.Labels.Keys)}。");
        }
        return result;
    }

    public static string FormatWorkspaces(SubagentWorkspaceFlags flags)
    {
        if (flags == SubagentWorkspaceFlags.Empty) return "empty";
        if (flags == SubagentWorkspaceFlags.All) return "all";
        return string.Join(',', flags.WireNames());
    }

    public static SubagentWorkspaceFlags ParseWorkspaces(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return SubagentWorkspaceFlags.All;
        if (trimmed.Length == 0 || trimmed.Equals("empty", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return SubagentWorkspaceFlags.Empty;
        var flags = SubagentWorkspaceFlags.Empty;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (SubagentWorkspaceExtensions.TryParse(token) is { } parsed)
            {
                flags |= parsed.ToFlag();
                continue;
            }
            throw new ArgumentException($"未知子代理工作区形态：{token}。可选：all、none、shared_ro、shared_rw、worktree。");
        }
        return flags;
    }

    public static readonly IReadOnlyList<(ToolEffect Flag, string Name)> OrderedEffects =
    [
        (ToolEffect.Read, "read"),
        (ToolEffect.Write, "write"),
        (ToolEffect.Execute, "execute"),
        (ToolEffect.Network, "network"),
        (ToolEffect.Device, "device"),
        (ToolEffect.Session, "session"),
        (ToolEffect.Unknown, "unknown"),
    ];

    public static string FormatEffects(ToolEffect effects)
    {
        if (effects == ToolEffect.None) return "none";
        if (effects == ToolEffect.All) return "all";
        return string.Join(',', OrderedEffects.Where(item => effects.HasFlag(item.Flag)).Select(item => item.Name));
    }

    public static ToolEffect ParseEffects(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return ToolEffect.All;
        if (trimmed.Length == 0 || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("empty", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return ToolEffect.None;
        var effects = ToolEffect.None;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<ToolEffect>(token, ignoreCase: true, out var parsed) && (parsed & ~ToolEffect.All) == 0)
            {
                effects |= parsed;
                continue;
            }
            throw new ArgumentException($"未知子代理工具效应：{token}。可选：all、none、read、write、execute、network、device、session、unknown。");
        }
        return effects;
    }

    public static string FormatAllowedModels(IReadOnlyList<string> models) =>
        models is { Count: > 0 } ? string.Join(", ", models) : "";

    public static IReadOnlyList<string> ParseAllowedModels(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed == "不限")
            return [];
        return trimmed.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> ParseWritableRoots(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return [];
        var list = trimmed.Split([';', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        return list;
    }

    public static bool ParseBool(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "true" or "on" or "1" or "yes" or "开" => true,
        "false" or "off" or "0" or "no" or "关" => false,
        _ => throw new ArgumentException($"{key} 必须为 true/false（或 on/off）。")
    };

    public static SecurityAction ParseAction(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "allow" or "允许" => SecurityAction.Allow,
        "ask" or "询问" => SecurityAction.Ask,
        "deny" or "拒绝" => SecurityAction.Deny,
        _ => throw new ArgumentException($"{key} 必须为 allow、ask 或 deny。")
    };

    public static int? ParseOptionalPositiveInt(string raw, string key, int? max = null)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || trimmed == "无限制")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0 || (max is { } limit && n > limit))
            throw new ArgumentException(max is { } upper ? $"{key} 必须为 1..{upper} 的正整数或 null。" : $"{key} 必须为正整数或 null。");
        return n;
    }

    public static int? ParseOptionalNonNegativeInt(string raw, string key)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || trimmed == "无限制")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0)
            throw new ArgumentException($"{key} 必须为非负整数或 null。");
        return n;
    }

    public static string? ParseOptionalString(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        return trimmed;
    }
}
