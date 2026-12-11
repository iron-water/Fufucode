using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

/// <summary>子代理工作区形态：从零文件系统到隔离副本与直写父工作区。</summary>
public enum SubagentWorkspace
{
    None,
    SharedRo,
    SharedRw,
    Worktree,
}

[Flags]
public enum SubagentWorkspaceFlags
{
    Empty = 0,
    None = 1,
    SharedRo = 2,
    SharedRw = 4,
    Worktree = 8,
    All = None | SharedRo | SharedRw | Worktree,
}

/// <summary>结构化输出校验严格度：permissive 保留原文并附警告（默认），strict 校验失败即判失败。</summary>
public enum SubagentSchemaMode
{
    Permissive,
    Strict,
}

public static class SubagentWorkspaceExtensions
{
    public static string ToWireName(this SubagentWorkspace workspace) => workspace switch
    {
        SubagentWorkspace.None => "none",
        SubagentWorkspace.SharedRo => "shared_ro",
        SubagentWorkspace.SharedRw => "shared_rw",
        SubagentWorkspace.Worktree => "worktree",
        _ => "shared_ro",
    };

    public static SubagentWorkspaceFlags ToFlag(this SubagentWorkspace workspace) => workspace switch
    {
        SubagentWorkspace.None => SubagentWorkspaceFlags.None,
        SubagentWorkspace.SharedRo => SubagentWorkspaceFlags.SharedRo,
        SubagentWorkspace.SharedRw => SubagentWorkspaceFlags.SharedRw,
        SubagentWorkspace.Worktree => SubagentWorkspaceFlags.Worktree,
        _ => SubagentWorkspaceFlags.Empty,
    };

    public static bool Allows(this SubagentWorkspaceFlags flags, SubagentWorkspace workspace) =>
        (flags & workspace.ToFlag()) != 0;

    /// <summary>解析 workspace（或 .md frontmatter 里的 mode 别名 read/patch）。</summary>
    public static SubagentWorkspace? TryParse(string? raw, bool acceptModeAliases = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "none" => SubagentWorkspace.None,
            "shared_ro" or "ro" or "readonly" => SubagentWorkspace.SharedRo,
            "shared_rw" or "rw" => SubagentWorkspace.SharedRw,
            "worktree" or "isolated" => SubagentWorkspace.Worktree,
            "read" when acceptModeAliases => SubagentWorkspace.SharedRo,
            "patch" when acceptModeAliases => SubagentWorkspace.Worktree,
            _ => null,
        };
    }

    public static IReadOnlyList<string> WireNames(this SubagentWorkspaceFlags flags)
    {
        var list = new List<string>(4);
        if (flags.HasFlag(SubagentWorkspaceFlags.None)) list.Add("none");
        if (flags.HasFlag(SubagentWorkspaceFlags.SharedRo)) list.Add("shared_ro");
        if (flags.HasFlag(SubagentWorkspaceFlags.SharedRw)) list.Add("shared_rw");
        if (flags.HasFlag(SubagentWorkspaceFlags.Worktree)) list.Add("worktree");
        return list;
    }
}

/// <summary>
/// 用户与宿主可单向收紧的子代理策略上限；模型永远只能在其内使用或进一步收紧，不能放宽。
/// 默认贴合 FUMO 极客定位：并发、嵌套深度与批跑任务数均无限制（null = 无上限），按需由用户或宿主收紧。
/// </summary>
public sealed record SubagentPolicy
{
    public const int DefaultInlineResultChars = 16_384;
    public const int MinInlineResultChars = 1_024;
    public const int MaxInlineResultChars = 64 * 1024;
    public const int DefaultMaxRetainedJobs = 64;
    public const int MinMaxRetainedJobs = 1;
    public const int MaxMaxRetainedJobs = 1_024;
    public static readonly IReadOnlyList<string> ValidEfforts = ["off", "low", "medium", "high", "xhigh", "max"];

    public static SubagentPolicy Default { get; } = new();

    public bool Enabled { get; init; } = true;
    public SubagentWorkspaceFlags AllowedWorkspaces { get; init; } = SubagentWorkspaceFlags.All;
    public ToolEffect AllowedEffects { get; init; } = ToolEffect.All;
    /// <summary>最大并发数；null 表示无限制。</summary>
    public int? MaxConcurrency { get; init; }
    /// <summary>最大嵌套深度；null 表示无限制，0 表示禁止嵌套。</summary>
    public int? MaxDepth { get; init; }
    /// <summary>单次 tasks[] 批跑最大任务数；null 表示无限制。</summary>
    public int? MaxBatchSize { get; init; }
    public bool AllowAdHoc { get; init; } = true;
    public bool AllowFork { get; init; } = true;
    /// <summary>是否允许 background=true 后台异步子代理及 status/wait/stop 控制；默认 true。</summary>
    public bool AllowBackground { get; init; } = true;
    public bool AllowModelOverride { get; init; } = true;
    /// <summary>可选默认子代理模型（如快模型）；调用与预设未指定时生效，fork 模式忽略以保前缀缓存。</summary>
    public string? DefaultModel { get; init; }
    /// <summary>可选默认子代理推理强度（off/low/medium/high/xhigh/max）；调用与预设未指定时生效，fork 模式忽略以保前缀缓存。</summary>
    public string? DefaultEffort { get; init; }
    /// <summary>非空时仅允许匹配这些精确 ID 或 * 通配符的模型；不可用时直接拒绝，不静默替换。</summary>
    public IReadOnlyList<string> AllowedModels { get; init; } = [];
    public bool AllowSkills { get; init; } = true;
    public bool AllowMcp { get; init; } = true;
    public bool AllowScripts { get; init; } = true;
    public bool AllowExtensions { get; init; } = true;
    public int? MaxTurnsCeiling { get; init; }
    public int? TimeoutCeilingSeconds { get; init; }
    /// <summary>交付卡与后台通知单次内联直出字符上限（1024–65536）；null 使用默认 16384。</summary>
    public int? InlineResultChars { get; init; }
    /// <summary>单会话内保留的近期结果句柄与空闲线程上限（1–1024）；null 使用默认 64。</summary>
    public int? MaxRetainedJobs { get; init; }

    public int EffectiveInlineResultChars => InlineResultChars ?? DefaultInlineResultChars;
    public int EffectiveMaxRetainedJobs => MaxRetainedJobs ?? DefaultMaxRetainedJobs;

    public SubagentPolicy Validate()
    {
        if ((AllowedWorkspaces & ~SubagentWorkspaceFlags.All) != 0)
            throw new ArgumentException("子代理允许的工作区形态无效。");
        if ((AllowedEffects & ~ToolEffect.All) != 0)
            throw new ArgumentException("子代理允许的工具效应上限无效。");
        if (MaxConcurrency is <= 0)
            throw new ArgumentException("子代理最大并发数必须大于 0。");
        if (MaxDepth is < 0)
            throw new ArgumentException("子代理最大嵌套深度不能小于 0。");
        if (MaxBatchSize is <= 0)
            throw new ArgumentException("子代理单批最大任务数必须大于 0。");
        if (MaxTurnsCeiling is <= 0)
            throw new ArgumentException("子代理轮次上限必须大于 0。");
        if (TimeoutCeilingSeconds is < 1 or > 3600)
            throw new ArgumentException("子代理超时上限必须在 1–3600 秒之间。");
        if (InlineResultChars is < MinInlineResultChars or > MaxInlineResultChars)
            throw new ArgumentException($"子代理内联结果上限必须在 {MinInlineResultChars}–{MaxInlineResultChars} 字符之间。");
        if (MaxRetainedJobs is < MinMaxRetainedJobs or > MaxMaxRetainedJobs)
            throw new ArgumentException($"子代理保留作业上限必须在 {MinMaxRetainedJobs}–{MaxMaxRetainedJobs} 之间。");
        if (AllowedModels is null || AllowedModels.Count > 64 ||
            AllowedModels.Any(m => string.IsNullOrWhiteSpace(m) || m.Length > 200))
            throw new ArgumentException("子代理模型白名单无效（最多 64 项，每项不超过 200 字符）。");
        var defaultModel = string.IsNullOrWhiteSpace(DefaultModel) ? null : DefaultModel.Trim();
        if (defaultModel is { Length: > 200 })
            throw new ArgumentException("默认子代理模型 ID 过长。");
        var defaultEffort = string.IsNullOrWhiteSpace(DefaultEffort) ? null : DefaultEffort.Trim().ToLowerInvariant();
        if (defaultEffort is not null && !ValidEfforts.Contains(defaultEffort, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("默认子代理推理强度必须是 off / low / medium / high / xhigh / max。");
        return this with
        {
            DefaultModel = defaultModel,
            DefaultEffort = defaultEffort,
            AllowedModels = Array.AsReadOnly(AllowedModels.Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
        };
    }

    /// <summary>与另一策略求交集：所有布尔与数值只收紧、不放宽。</summary>
    public SubagentPolicy Intersect(SubagentPolicy? ceiling)
    {
        if (ceiling is null) return this;
        IReadOnlyList<string> models;
        if (AllowedModels.Count == 0) models = ceiling.AllowedModels;
        else if (ceiling.AllowedModels.Count == 0) models = AllowedModels;
        else models = AllowedModels.Where(m => ceiling.IsModelAllowed(m)).ToArray();

        return new SubagentPolicy
        {
            Enabled = Enabled && ceiling.Enabled && (AllowedWorkspaces & ceiling.AllowedWorkspaces) != SubagentWorkspaceFlags.Empty,
            AllowedWorkspaces = AllowedWorkspaces & ceiling.AllowedWorkspaces,
            AllowedEffects = AllowedEffects & ceiling.AllowedEffects,
            MaxConcurrency = MinNullable(MaxConcurrency, ceiling.MaxConcurrency),
            MaxDepth = MinNullable(MaxDepth, ceiling.MaxDepth),
            MaxBatchSize = MinNullable(MaxBatchSize, ceiling.MaxBatchSize),
            AllowAdHoc = AllowAdHoc && ceiling.AllowAdHoc,
            AllowFork = AllowFork && ceiling.AllowFork,
            AllowBackground = AllowBackground && ceiling.AllowBackground,
            AllowModelOverride = AllowModelOverride && ceiling.AllowModelOverride,
            DefaultModel = DefaultModel ?? ceiling.DefaultModel,
            DefaultEffort = DefaultEffort ?? ceiling.DefaultEffort,
            AllowedModels = models,
            AllowSkills = AllowSkills && ceiling.AllowSkills,
            AllowMcp = AllowMcp && ceiling.AllowMcp,
            AllowScripts = AllowScripts && ceiling.AllowScripts,
            AllowExtensions = AllowExtensions && ceiling.AllowExtensions,
            MaxTurnsCeiling = MinNullable(MaxTurnsCeiling, ceiling.MaxTurnsCeiling),
            TimeoutCeilingSeconds = MinNullable(TimeoutCeilingSeconds, ceiling.TimeoutCeilingSeconds),
            InlineResultChars = MinNullable(InlineResultChars, ceiling.InlineResultChars),
            MaxRetainedJobs = MinNullable(MaxRetainedJobs, ceiling.MaxRetainedJobs),
        };
    }

    public bool IsModelAllowed(string modelId)
    {
        if (AllowedModels.Count == 0) return true;
        foreach (var pattern in AllowedModels)
        {
            if (MatchesGlob(modelId, pattern)) return true;
        }
        return false;
    }

    public string SchemaStamp() =>
        $"{Enabled}:{(int)AllowedWorkspaces}:{(int)AllowedEffects}:{MaxDepth}:{MaxBatchSize}:{AllowAdHoc}:{AllowFork}:{AllowBackground}:{AllowModelOverride}:{DefaultModel}:{DefaultEffort}:{InlineResultChars}:{string.Join(',', AllowedModels)}";

    private static int? MinNullable(int? a, int? b) => (a, b) switch
    {
        (null, null) => null,
        ({ } x, null) => x,
        (null, { } y) => y,
        ({ } x, { } y) => Math.Min(x, y),
    };

    private static bool MatchesGlob(string value, string pattern)
    {
        if (!pattern.Contains('*'))
            return string.Equals(value, pattern, StringComparison.OrdinalIgnoreCase);
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    }
}
