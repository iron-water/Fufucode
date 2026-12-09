using Fufucode.Core.Backend;
using Fufucode.Core.Security;

namespace Fufucode.Fui;

internal sealed record FuiSecuritySettingDefinition(
    string Key,
    string Section,
    string Label,
    FuiSettingKind Kind,
    IReadOnlyList<FuiSettingOption> Options,
    Func<SecuritySettings, string> Read,
    Func<SecuritySettings, string, SecuritySettings> Apply,
    Func<SecuritySettings, string> FormatValue,
    string? InputHint = null);

/// <summary>
/// FUI /settings 对全局 security.json（写入隔离、模型授权、子代理策略与安全策略）的直连代理目录。
/// 所有读写均直接落到全局 security.json，绝不复制到 fui/settings.json。
/// </summary>
internal static class FuiSecuritySettingsCatalog
{
    internal const string SecurityCategoryId = "security";
    internal const string SecurityCategoryTitle = "安全策略";
    internal const string ActionPrefix = "sec-action:";

    internal static readonly IReadOnlyList<FuiSecuritySettingDefinition> KernelDefinitions = BuildKernel();
    internal static readonly IReadOnlyList<FuiSecuritySettingDefinition> SecurityDefinitions = BuildSecurity();
    internal static readonly IReadOnlyList<FuiSecuritySettingDefinition> AllDefinitions =
        KernelDefinitions.Concat(SecurityDefinitions).ToArray();

    private static readonly IReadOnlyDictionary<string, string> Aliases = BuildAliases();

    internal static bool IsSecurityCategoryAlias(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return false;
        return idOrAlias.Trim().ToLowerInvariant() switch
        {
            "security" or "safety" or "安全" or "安全中心" or "安全策略" => true,
            _ => false
        };
    }

    internal static FuiSecuritySettingDefinition? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var trimmed = key.Trim();
        var canonical = Aliases.TryGetValue(trimmed, out var mapped) ? mapped : trimmed;
        return AllDefinitions.FirstOrDefault(d => string.Equals(d.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    internal static string SecurityCategoryPreview(SecuritySettings s, int alwaysAllowCount)
    {
        var state = s.Enabled ? "开" : "关";
        return $"总开关 {state} · 规则 {s.FileRules.Count + s.CommandRules.Count + s.NetworkRules.Count} · 放行表 {alwaysAllowCount}";
    }

    internal static string KernelExtrasPreview(SecuritySettings s)
    {
        var iso = s.WriteIsolation ? "写入隔离开" : "写入隔离关";
        var sub = s.Subagents.Enabled ? "子代理开" : "子代理关";
        return $"{iso} · {sub}";
    }

    internal static FuiChoice BuildChoice(SecuritySettings current, FuiSecuritySettingDefinition def)
    {
        var value = def.FormatValue(current);
        var editable = def.Kind is FuiSettingKind.Number or FuiSettingKind.Text ? " ✎" : "";
        return new FuiChoice(
            def.Key,
            $"{def.Label}  {value}{editable}",
            SearchText: $"{def.Key} {def.Section} {def.Label} {value}")
        {
            Control = BuildControl(current, def)
        };
    }

    internal static FuiChoiceControl? BuildControl(SecuritySettings current, FuiSecuritySettingDefinition def) =>
        def.Kind switch
        {
            FuiSettingKind.Toggle => new(FuiChoiceControlKind.Toggle,
                BoolValue: string.Equals(def.Read(current), "true", StringComparison.Ordinal),
                SettingKey: def.Key),
            FuiSettingKind.Choice => new(FuiChoiceControlKind.Choice,
                ValueLabel: def.FormatValue(current),
                SettingKey: def.Key),
            _ => null
        };

    internal static SecuritySettings Cycle(SecuritySettings current, FuiSecuritySettingDefinition def)
    {
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var now = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                return def.Apply(current, now ? "false" : "true");
            case FuiSettingKind.Choice when def.Options.Count > 0:
                var cur = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, cur, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                return def.Apply(current, def.Options[(idx + 1) % def.Options.Count].Value);
            default:
                return current;
        }
    }

    private static IReadOnlyList<FuiSecuritySettingDefinition> BuildKernel()
    {
        var list = new List<FuiSecuritySettingDefinition>
        {
            Toggle(SecurityPolicyKeys.WriteIsolation, "写入隔离", "Windows 写入隔离",
                s => s.WriteIsolation, (s, v) => s with { WriteIsolation = v }),
            Toggle(SecurityPolicyKeys.DisableIsolationInFull, "写入隔离", "完全权限时关闭隔离",
                s => s.DisableIsolationInFullMode, (s, v) => s with { DisableIsolationInFullMode = v }),
            new(SecurityPolicyKeys.WritableRoots, "写入隔离", "额外可写目录", FuiSettingKind.Text, [],
                s => string.Join("; ", s.WritableRoots),
                (s, raw) => s with { WritableRoots = SecurityPolicyKeys.ParseWritableRoots(raw) },
                s => s.WritableRoots.Count == 0 ? "仅工作区" : $"{s.WritableRoots.Count} 项",
                InputHint: "分号分隔完整路径；清空输入 null"),
        };

        foreach (var pair in ModelAuthority.Labels)
        {
            var flag = pair.Key;
            var key = "fumo.model-grant." + flag.ToString().ToLowerInvariant();
            list.Add(Toggle(key, "模型授权", pair.Value,
                s => s.ModelGrants.HasFlag(flag),
                (s, v) => s with { ModelGrants = v ? s.ModelGrants | flag : s.ModelGrants & ~flag }));
        }

        list.AddRange(
        [
            Toggle(SecurityPolicyKeys.SubagentsEnabled, "子代理策略", "启用子代理",
                s => s.Subagents.Enabled, (s, v) => s with { Subagents = s.Subagents with { Enabled = v } }),
            new(SecurityPolicyKeys.SubagentsWorkspaces, "子代理策略", "允许工作区形态", FuiSettingKind.Text, [],
                s => SecurityPolicyKeys.FormatWorkspaces(s.Subagents.AllowedWorkspaces),
                (s, raw) => s with { Subagents = s.Subagents with { AllowedWorkspaces = SecurityPolicyKeys.ParseWorkspaces(raw) } },
                s => SecurityPolicyKeys.FormatWorkspaces(s.Subagents.AllowedWorkspaces),
                InputHint: "all 或逗号分隔 none,shared_ro,shared_rw,worktree"),
            new(SecurityPolicyKeys.SubagentsEffects, "子代理策略", "允许工具效应", FuiSettingKind.Text, [],
                s => SecurityPolicyKeys.FormatEffects(s.Subagents.AllowedEffects),
                (s, raw) => s with { Subagents = s.Subagents with { AllowedEffects = SecurityPolicyKeys.ParseEffects(raw) } },
                s => SecurityPolicyKeys.FormatEffects(s.Subagents.AllowedEffects),
                InputHint: "all 或逗号分隔 read,write,execute,network,device,session,unknown"),
            OptionalInt(SecurityPolicyKeys.SubagentsMaxConcurrency, "子代理策略", "最大并发数",
                s => s.Subagents.MaxConcurrency, (s, v) => s with { Subagents = s.Subagents with { MaxConcurrency = v } }, allowZero: false),
            OptionalInt(SecurityPolicyKeys.SubagentsMaxDepth, "子代理策略", "最大嵌套深度",
                s => s.Subagents.MaxDepth, (s, v) => s with { Subagents = s.Subagents with { MaxDepth = v } }, allowZero: true),
            OptionalInt(SecurityPolicyKeys.SubagentsMaxBatchSize, "子代理策略", "单批最大任务数",
                s => s.Subagents.MaxBatchSize, (s, v) => s with { Subagents = s.Subagents with { MaxBatchSize = v } }, allowZero: false),
            Toggle(SecurityPolicyKeys.SubagentsAllowBackground, "子代理策略", "允许后台运行",
                s => s.Subagents.AllowBackground, (s, v) => s with { Subagents = s.Subagents with { AllowBackground = v } }),
            Toggle(SecurityPolicyKeys.SubagentsAllowFork, "子代理策略", "允许上下文复用 (Fork)",
                s => s.Subagents.AllowFork, (s, v) => s with { Subagents = s.Subagents with { AllowFork = v } }),
            Toggle(SecurityPolicyKeys.SubagentsAllowAdHoc, "子代理策略", "允许临时定制",
                s => s.Subagents.AllowAdHoc, (s, v) => s with { Subagents = s.Subagents with { AllowAdHoc = v } }),
            Toggle(SecurityPolicyKeys.SubagentsAllowModelOverride, "子代理策略", "允许覆盖模型",
                s => s.Subagents.AllowModelOverride, (s, v) => s with { Subagents = s.Subagents with { AllowModelOverride = v } }),
            new(SecurityPolicyKeys.SubagentsDefaultModel, "子代理策略", "默认子代理模型", FuiSettingKind.Text, [],
                s => s.Subagents.DefaultModel ?? "",
                (s, raw) => s with { Subagents = s.Subagents with { DefaultModel = SecurityPolicyKeys.ParseOptionalString(raw) } },
                s => s.Subagents.DefaultModel ?? "跟随主模型",
                InputHint: "模型 ID；清空输入 null"),
            new(SecurityPolicyKeys.SubagentsDefaultEffort, "子代理策略", "默认推理强度", FuiSettingKind.Choice,
                [
                    new("null", "跟随预设/主模型"),
                    new("off", "关"),
                    new("low", "低"),
                    new("medium", "中"),
                    new("high", "高"),
                    new("xhigh", "很高"),
                    new("max", "最高")
                ],
                s => s.Subagents.DefaultEffort ?? "null",
                (s, raw) => s with { Subagents = s.Subagents with { DefaultEffort = SecurityPolicyKeys.ParseOptionalEffort(raw, SecurityPolicyKeys.SubagentsDefaultEffort) } },
                s => FormatEffort(s.Subagents.DefaultEffort)),
            new(SecurityPolicyKeys.SubagentsAllowedModels, "子代理策略", "允许模型白名单", FuiSettingKind.Text, [],
                s => SecurityPolicyKeys.FormatAllowedModels(s.Subagents.AllowedModels),
                (s, raw) => s with { Subagents = s.Subagents with { AllowedModels = SecurityPolicyKeys.ParseAllowedModels(raw) } },
                s => s.Subagents.AllowedModels.Count == 0 ? "不限" : $"{s.Subagents.AllowedModels.Count} 项",
                InputHint: "逗号分隔模型 ID 或 * 通配；清空输入 null"),
            Toggle(SecurityPolicyKeys.SubagentsAllowSkills, "子代理策略", "允许继承技能 (Skills)",
                s => s.Subagents.AllowSkills, (s, v) => s with { Subagents = s.Subagents with { AllowSkills = v } }),
            Toggle(SecurityPolicyKeys.SubagentsAllowMcp, "子代理策略", "允许继承 MCP",
                s => s.Subagents.AllowMcp, (s, v) => s with { Subagents = s.Subagents with { AllowMcp = v } }),
            Toggle(SecurityPolicyKeys.SubagentsAllowScripts, "子代理策略", "允许继承动态脚本",
                s => s.Subagents.AllowScripts, (s, v) => s with { Subagents = s.Subagents with { AllowScripts = v } }),
            Toggle(SecurityPolicyKeys.SubagentsAllowExtensions, "子代理策略", "允许继承扩展工具",
                s => s.Subagents.AllowExtensions, (s, v) => s with { Subagents = s.Subagents with { AllowExtensions = v } }),
            OptionalInt(SecurityPolicyKeys.SubagentsMaxTurns, "子代理策略", "单次最大回合",
                s => s.Subagents.MaxTurnsCeiling, (s, v) => s with { Subagents = s.Subagents with { MaxTurnsCeiling = v } }, allowZero: false),
            OptionalInt(SecurityPolicyKeys.SubagentsTimeout, "子代理策略", "超时上限（秒）",
                s => s.Subagents.TimeoutCeilingSeconds, (s, v) => s with { Subagents = s.Subagents with { TimeoutCeilingSeconds = v } }, allowZero: false, max: 3600),
            BoundedInt(SecurityPolicyKeys.SubagentsInlineResultChars, "子代理策略", "内联结果上限（字符）",
                s => s.Subagents.InlineResultChars, (s, v) => s with { Subagents = s.Subagents with { InlineResultChars = v } },
                SubagentPolicy.MinInlineResultChars, SubagentPolicy.MaxInlineResultChars, SubagentPolicy.DefaultInlineResultChars),
            BoundedInt(SecurityPolicyKeys.SubagentsMaxRetainedJobs, "子代理策略", "保留作业数上限",
                s => s.Subagents.MaxRetainedJobs, (s, v) => s with { Subagents = s.Subagents with { MaxRetainedJobs = v } },
                SubagentPolicy.MinMaxRetainedJobs, SubagentPolicy.MaxMaxRetainedJobs, SubagentPolicy.DefaultMaxRetainedJobs),
        ]);
        return list;
    }

    private static IReadOnlyList<FuiSecuritySettingDefinition> BuildSecurity()
    {
        IReadOnlyList<FuiSettingOption> actionOptions =
        [
            new("allow", "允许"),
            new("ask", "询问"),
            new("deny", "拒绝")
        ];
        return
        [
            Toggle(SecurityPolicyKeys.SecurityEnabled, "总控", "启用安全策略",
                s => s.Enabled, (s, v) => s with { Enabled = v }),
            Toggle(SecurityPolicyKeys.SecurityHighRiskCommand, "访问拦截", "高危命令风险检测",
                s => s.BehaviorReviewEnabled, (s, v) => s with { BehaviorReviewEnabled = v }),
            new(SecurityPolicyKeys.SecurityRemoteHttp, "访问拦截", "明文 HTTP 远程连接", FuiSettingKind.Choice, actionOptions,
                s => s.RemoteHttpAction.ToString().ToLowerInvariant(),
                (s, raw) => s with { RemoteHttpAction = SecurityPolicyKeys.ParseAction(raw, SecurityPolicyKeys.SecurityRemoteHttp) },
                s => FormatAction(s.RemoteHttpAction)),
            new(SecurityPolicyKeys.SecurityLocalHttp, "访问拦截", "明文 HTTP 本地连接", FuiSettingKind.Choice, actionOptions,
                s => s.LocalHttpAction.ToString().ToLowerInvariant(),
                (s, raw) => s with { LocalHttpAction = SecurityPolicyKeys.ParseAction(raw, SecurityPolicyKeys.SecurityLocalHttp) },
                s => FormatAction(s.LocalHttpAction)),
            Toggle(SecurityPolicyKeys.SecuritySensitiveData, "内容防护", "敏感信息保护",
                s => s.SensitiveDataProtectionEnabled, (s, v) => s with { SensitiveDataProtectionEnabled = v }),
            Toggle(SecurityPolicyKeys.SecurityInjectionProtection, "内容防护", "注入特征拦截",
                s => s.InjectionProtectionEnabled, (s, v) => s with { InjectionProtectionEnabled = v }),
            Toggle(SecurityPolicyKeys.SecurityAudit, "审计", "记录安全事件",
                s => s.AuditEnabled, (s, v) => s with { AuditEnabled = v })
        ];
    }

    private static FuiSecuritySettingDefinition Toggle(string key, string section, string label,
        Func<SecuritySettings, bool> read, Func<SecuritySettings, bool, SecuritySettings> apply) =>
        new(key, section, label, FuiSettingKind.Toggle,
            [new("false", "关"), new("true", "开")],
            s => read(s) ? "true" : "false",
            (s, raw) => apply(s, SecurityPolicyKeys.ParseBool(raw, key)),
            s => read(s) ? "开" : "关");

    private static FuiSecuritySettingDefinition OptionalInt(string key, string section, string label,
        Func<SecuritySettings, int?> read, Func<SecuritySettings, int?, SecuritySettings> apply,
        bool allowZero, int? max = null) =>
        new(key, section, label, FuiSettingKind.Number, [],
            s => read(s)?.ToString() ?? "",
            (s, raw) => apply(s, allowZero
                ? SecurityPolicyKeys.ParseOptionalNonNegativeInt(raw, key)
                : SecurityPolicyKeys.ParseOptionalPositiveInt(raw, key, max)),
            s => read(s) is { } v ? v.ToString() : "无限制",
            InputHint: allowZero ? "非负整数（0 禁嵌套）；无限制输入 null" : max is { } m ? $"1..{m}；无限制输入 null" : "正整数；无限制输入 null");

    private static FuiSecuritySettingDefinition BoundedInt(string key, string section, string label,
        Func<SecuritySettings, int?> read, Func<SecuritySettings, int?, SecuritySettings> apply,
        int min, int max, int defaultValue) =>
        new(key, section, label, FuiSettingKind.Number, [],
            s => read(s)?.ToString() ?? "",
            (s, raw) => apply(s, SecurityPolicyKeys.ParseOptionalBoundedInt(raw, key, min, max)),
            s => read(s) is { } v ? v.ToString() : $"默认 ({defaultValue})",
            InputHint: $"{min}..{max}；恢复默认输入 null");

    private static string FormatEffort(string? effort) => effort?.ToLowerInvariant() switch
    {
        "off" => "关",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "xhigh" => "很高",
        "max" => "最高",
        _ => "跟随预设/主模型"
    };

    private static string FormatAction(SecurityAction action) => action switch
    {
        SecurityAction.Allow => "允许",
        SecurityAction.Ask => "询问",
        _ => "拒绝"
    };

    private static IReadOnlyDictionary<string, string> BuildAliases() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["write-isolation"] = SecurityPolicyKeys.WriteIsolation,
            ["sandbox"] = SecurityPolicyKeys.WriteIsolation,
            ["writable-roots"] = SecurityPolicyKeys.WritableRoots,
            ["subagents"] = SecurityPolicyKeys.SubagentsEnabled,
            ["security"] = SecurityPolicyKeys.SecurityEnabled,
            ["high-risk-command"] = SecurityPolicyKeys.SecurityHighRiskCommand,
            ["behavior-review"] = SecurityPolicyKeys.SecurityHighRiskCommand,
            ["injection"] = SecurityPolicyKeys.SecurityInjectionProtection,
            ["sensitive"] = SecurityPolicyKeys.SecuritySensitiveData,
            ["audit"] = SecurityPolicyKeys.SecurityAudit
        };
}
