using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal enum FuiCapabilitySource
{
    Native,
    Extension,
    Skill,
    Mcp,
    Subagent
}

internal enum FuiCapabilityKind
{
    Tool,
    Skill,
    Agent,
    Gateway,
    Server,
    Script
}

internal sealed record FuiCapabilityEntry(
    string Name,
    string Description,
    FuiCapabilitySource Source,
    FuiCapabilityKind Kind,
    string? Owner = null)
{
    internal string ChoiceValue => Kind switch
    {
        FuiCapabilityKind.Skill => "skill:" + Name,
        FuiCapabilityKind.Agent => "subagent:" + Name,
        _ => Name
    };
}

internal sealed record FuiExtensionRuntime(
    string Id,
    string Name,
    string Version,
    string Category,
    int ToolCount,
    string Description,
    bool IsDesktopOnly = false);

internal sealed record FuiExtensionLoadFailure(string Id, string Name, string Reason);

internal sealed record FuiMcpServerFact(
    string Name,
    string Transport,
    string Target,
    string? Authentication,
    bool Enabled,
    bool Connected = false);

internal sealed record FuiRuntimeCatalog(
    IReadOnlyList<FuiCapabilityEntry> Capabilities,
    IReadOnlyList<FuiExtensionRuntime> LoadedExtensions,
    IReadOnlyList<FuiExtensionLoadFailure> ExtensionFailures,
    IReadOnlyList<FuiMcpServerFact> McpServers,
    bool HasMcpFactSource,
    string? McpUnavailableReason,
    bool PlanMode,
    IReadOnlyList<DynamicCapabilityEntry>? DynamicCapabilities = null,
    ProjectTrustStatus? Trust = null)
{
    internal static FuiRuntimeCatalog Unavailable(string reason, bool planMode = false) =>
        new([], [], [], [], false, reason, planMode);

    private IReadOnlyList<DynamicCapabilityEntry> DynamicEntries => DynamicCapabilities ?? [];

    internal IReadOnlyList<FuiChoice> CapabilityChoices(
        FuiCapabilitySource? source = null, FuiCapabilityKind? kind = null, bool canSetProjectTrust = false)
    {
        var entries = Capabilities
            .Where(entry => entry.Kind != FuiCapabilityKind.Skill || !HasActiveDynamicSkill(entry.Name))
            .Select(entry => (entry.Source, entry.Kind, entry.Name, Choice: new FuiChoice(
                entry.ChoiceValue,
                $"{FuiRuntimeCatalogWorkbench.KindGlyph(entry.Kind)} {entry.Name} · {FuiRuntimeCatalogWorkbench.KindLabel(entry.Kind)}",
                FuiRuntimeCatalogWorkbench.CapabilityDetail(entry),
                SearchText: $"{entry.Name}\n{entry.Description}\n{entry.Owner}")))
            .Concat(DynamicEntries.Select(entry => (
                Source: FuiRuntimeCatalogWorkbench.DynamicSource(entry.Kind), Kind: FuiRuntimeCatalogWorkbench.DynamicKind(entry.Kind),
                entry.Name, Choice: DynamicChoice(entry))));
        var choices = new List<FuiChoice>();
        if (source is null && kind is null && canSetProjectTrust && DynamicCapabilities is not null && Trust is { } trust)
        {
            choices.Add(FuiChoiceGroups.Header("项目信任 · " + FuiRuntimeCatalogWorkbench.TrustStatusLabel(trust.Decision)));
            foreach (var decision in Enum.GetValues<ProjectTrustDecision>().Where(decision => decision != trust.Decision))
                choices.Add(new FuiChoice("project-trust:" + decision, FuiRuntimeCatalogWorkbench.TrustChoiceLabel(decision),
                    FuiRuntimeCatalogWorkbench.TrustDetail(trust)) { ProjectTrustDecision = decision });
        }

        foreach (var group in entries
            .Where(entry => source is null || entry.Source == source)
            .Where(entry => kind is null || entry.Kind == kind)
            .OrderBy(entry => entry.Source)
            .ThenBy(entry => entry.Kind)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .GroupBy(entry => entry.Source))
        {
            choices.Add(GroupChoice(
                "capability-group:" + group.Key,
                $"{FuiRuntimeCatalogWorkbench.SourceLabel(group.Key)} · {group.Count()}"));
            choices.AddRange(group.Select(entry => entry.Choice));
        }
        return choices;
    }

    internal IReadOnlyList<FuiChoice> SkillChoices() => Capabilities
        .Where(entry => entry.Kind == FuiCapabilityKind.Skill && !HasActiveDynamicSkill(entry.Name))
        .Select(entry => (entry.Name, Choice: new FuiChoice(
            entry.ChoiceValue,
            entry.Name,
            FuiRuntimeCatalogWorkbench.CapabilityDetail(entry),
            SearchText: entry.Description)))
        .Concat(DynamicEntries.Where(entry => entry.Kind == DynamicCapabilityKind.Skill)
            .Select(entry => (entry.Name, Choice: DynamicChoice(entry))))
        .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
        .Select(entry => entry.Choice)
        .ToArray();

    private bool HasActiveDynamicSkill(string name) => DynamicEntries.Any(entry =>
        FuiRuntimeCatalogWorkbench.CanInvokeSkill(entry) &&
        string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));

    internal static string DynamicChoiceValue(DynamicCapabilityEntry entry) => $"dynamic:{entry.Kind}:{entry.Scope}:{entry.Name}";

    private static FuiChoice DynamicChoice(DynamicCapabilityEntry entry, string? runtimeDetail = null)
    {
        var kind = FuiRuntimeCatalogWorkbench.DynamicKind(entry.Kind);
        var heading = $"{FuiRuntimeCatalogWorkbench.KindLabel(kind)} · 来源 {FuiRuntimeCatalogWorkbench.ScopeLabel(entry.Scope)} · 状态 {FuiRuntimeCatalogWorkbench.StatusLabel(entry)}";
        var invocation = FuiRuntimeCatalogWorkbench.CanInvokeSkill(entry) ? $"调用 /skill:{entry.Name}" : null;
        var detail = string.Join('\n', new[] { heading, entry.Detail, runtimeDetail, invocation }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        return new FuiChoice(
            DynamicChoiceValue(entry),
            $"{FuiRuntimeCatalogWorkbench.KindGlyph(kind)} {entry.Name} · {heading}",
            detail,
            SearchText: $"{entry.Name}\n{entry.Scope}\n{entry.Status}\n{detail}") { DynamicCapability = entry };
    }

    internal IReadOnlyList<FuiChoice> ExtensionChoices()
    {
        var choices = new List<FuiChoice>();
        if (LoadedExtensions.Count == 0)
        {
            choices.Add(new FuiChoice(
                "extensions:empty:loaded",
                "已加载扩展 · 0",
                "FUMO 当前没有已加载的扩展。此视图为只读，启停请使用 /extensions。"));
        }
        else
        {
            choices.Add(GroupChoice("extension-group:loaded", $"已加载扩展 · {LoadedExtensions.Count}"));
            foreach (var extension in LoadedExtensions)
            {
                var statusLabel = extension.IsDesktopOnly ? "已启用 · 仅桌面端" : "已加载";
                var summary = extension.IsDesktopOnly
                    ? "仅桌面端视图部件（FUI 未加载）"
                    : $"能力 · 工具 {extension.ToolCount}";
                choices.Add(new FuiChoice(
                    "extension:item:" + extension.Id,
                    $"{StateGlyph(!extension.IsDesktopOnly)} {extension.Name} · {extension.Id}" +
                    (extension.IsDesktopOnly ? " · 仅桌面端" : ""),
                    $"{extension.Name}\n版本 {extension.Version} · {extension.Category} · 状态 {statusLabel}\n{summary}",
                    SearchText: $"{extension.Id}\n{extension.Name}\n{statusLabel}"));
            }
        }

        if (ExtensionFailures.Count != 0)
        {
            choices.Add(GroupChoice("extension-group:failed", $"加载失败 · {ExtensionFailures.Count}"));
            foreach (var failure in ExtensionFailures)
            {
                choices.Add(new FuiChoice(
                    "extension:failure:" + failure.Id,
                    $"× {failure.Name} · {failure.Id}",
                    $"{failure.Name}\n状态 加载失败\n{failure.Reason}",
                    SearchText: failure.Reason));
            }
        }

        choices.Add(GroupChoice("extension-group:sources", "工具来源"));
        foreach (var source in Enum.GetValues<FuiCapabilitySource>())
        {
            var entries = Capabilities.Where(entry => entry.Source == source).ToArray();
            var kindCounts = string.Join(" · ", entries.GroupBy(entry => entry.Kind)
                .OrderBy(group => group.Key)
                .Select(group => $"{FuiRuntimeCatalogWorkbench.KindLabel(group.Key)} {group.Count()}"));
            choices.Add(new FuiChoice(
                "extension:source:" + FuiRuntimeCatalogWorkbench.SourceKey(source),
                $"{FuiRuntimeCatalogWorkbench.SourceGlyph(source)} {FuiRuntimeCatalogWorkbench.SourceLabel(source)} · {entries.Length}",
                $"来源 {FuiRuntimeCatalogWorkbench.SourceKey(source)}\n能力 {entries.Length}" +
                (kindCounts.Length == 0 ? " · 无" : "\n" + kindCounts) +
                (PlanMode && source != FuiCapabilitySource.Native
                    ? "\nPlan 模式仅公开明确只读的原生工具。"
                    : ""),
                SearchText: FuiRuntimeCatalogWorkbench.SourceKey(source)));
        }
        return choices;
    }

    internal IReadOnlyList<FuiChoice> McpChoices()
    {
        var dynamicServers = DynamicEntries.Where(entry => entry.Kind == DynamicCapabilityKind.Mcp).ToArray();
        if (!HasMcpFactSource && dynamicServers.Length == 0) return [];
        var choices = new List<FuiChoice>();
        var serverChoices = new List<(string Name, FuiChoice Choice)>();
        var effectiveSources = new Dictionary<DynamicCapabilityEntry, FuiMcpServerFact>();
        foreach (var server in McpServers)
        {
            var status = !server.Enabled ? "disabled" : server.Connected ? "connected" : "idle";
            var matches = dynamicServers.Where(entry =>
                string.Equals(entry.Name, server.Name, StringComparison.OrdinalIgnoreCase) && entry.Status == status)
                .ToArray();
            if (matches.Length == 1)
            {
                effectiveSources[matches[0]] = server;
                continue;
            }

            serverChoices.Add((server.Name, new FuiChoice(
                "mcp:server:" + server.Name,
                $"{StateGlyph(server.Enabled)} {server.Name} · {server.Transport} · {McpStatusLabel(server)}",
                $"服务器 {server.Name}\n状态 {McpStatusLabel(server)}\n{McpServerDetail(server)}",
                SearchText: $"{server.Name}\n{server.Transport}\n{server.Target}")));
        }
        foreach (var entry in dynamicServers)
            serverChoices.Add((entry.Name, DynamicChoice(entry,
                effectiveSources.TryGetValue(entry, out var server) ? McpServerDetail(server) : null)));

        if (serverChoices.Count == 0)
        {
            choices.Add(new FuiChoice(
                "mcp:empty",
                "MCP 服务器 · 0",
                "FUMO 已加载 MCP 事实源，但当前会话没有 MCP 服务器。未扫描第三方配置，未联网。"));
        }
        else
        {
            choices.Add(GroupChoice("mcp-group:servers", $"MCP 服务器 · {serverChoices.Count}"));
            choices.AddRange(serverChoices.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Choice));
        }

        var gateway = Capabilities.Where(entry => entry.Source == FuiCapabilitySource.Mcp).ToArray();
        choices.Add(GroupChoice("mcp-group:capabilities", "MCP 能力"));
        if (gateway.Length == 0)
        {
            choices.Add(new FuiChoice(
                "mcp:gateway:hidden",
                PlanMode ? "MCP 网关 · Plan 模式隐藏" : "MCP 网关 · 未提供",
                PlanMode
                    ? "Plan 模式只声明明确只读的原生工具；MCP 网关不会出现在实际可调用能力中。"
                    : "FUMO 当前没有声明 MCP 网关；此视图没有为此制造能力。"));
        }
        else
        {
            foreach (var entry in gateway)
                choices.Add(new FuiChoice(
                    entry.ChoiceValue,
                    $"{FuiRuntimeCatalogWorkbench.KindGlyph(entry.Kind)} {entry.Name}",
                    FuiRuntimeCatalogWorkbench.CapabilityDetail(entry)));
        }
        return choices;
    }

    private static string McpStatusLabel(FuiMcpServerFact server) =>
        !server.Enabled ? "已停用" : server.Connected ? "已连接" : "已安装 · 待连接";

    private static string McpServerDetail(FuiMcpServerFact server) =>
        $"传输 {server.Transport}\n目标 {server.Target}\n认证 {server.Authentication ?? "未声明"}\n工具发现 未执行。";

    internal static bool IsGroupChoice(FuiChoice choice) =>
        choice.Value.StartsWith("capability-group:", StringComparison.Ordinal) ||
        choice.Value.StartsWith("extension-group:", StringComparison.Ordinal) ||
        choice.Value.StartsWith("mcp-group:", StringComparison.Ordinal);

    private static FuiChoice GroupChoice(string value, string label) =>
        new(value, label, SearchText: label);

    private static string StateGlyph(bool available) => available ? "●" : "○";
}

internal static class FuiRuntimeCatalogWorkbench
{
    internal const string CapabilitiesFooter = "Tab 来源 · Shift+Tab 类型 · ↑↓ 选择 · Enter 查看 · Esc 关闭";
    internal const string ExtensionsFooter = "只读 · ↑↓ 选择 · Enter 查看 · Esc 关闭";
    internal const string McpFooter = "↑↓ 选择 · Enter 查看 · Esc 关闭";
    internal const string EmptyCapabilities = "FUMO 未提供可证明的能力目录。";
    internal const string EmptyExtensions = "当前会话未提供扩展运行事实源。";
    internal const string EmptyMcp = "当前会话未提供 MCP 事实源；未扫描第三方配置文件，未联网。";

    internal static string SourceKey(FuiCapabilitySource source) => source switch
    {
        FuiCapabilitySource.Native => "native",
        FuiCapabilitySource.Extension => "extension",
        FuiCapabilitySource.Skill => "skill",
        FuiCapabilitySource.Mcp => "mcp",
        FuiCapabilitySource.Subagent => "subagent",
        _ => "unknown"
    };

    internal static string SourceLabel(FuiCapabilitySource source) => source switch
    {
        FuiCapabilitySource.Native => "原生",
        FuiCapabilitySource.Extension => "扩展",
        FuiCapabilitySource.Skill => "技能",
        FuiCapabilitySource.Mcp => "MCP",
        FuiCapabilitySource.Subagent => "子代理",
        _ => "未知"
    };

    internal static string SourceGlyph(FuiCapabilitySource source) => source switch
    {
        FuiCapabilitySource.Native => "◆",
        FuiCapabilitySource.Extension => "■",
        FuiCapabilitySource.Skill => "◇",
        FuiCapabilitySource.Mcp => "◇",
        FuiCapabilitySource.Subagent => "●",
        _ => "?"
    };

    internal static string KindLabel(FuiCapabilityKind kind) => kind switch
    {
        FuiCapabilityKind.Tool => "工具",
        FuiCapabilityKind.Skill => "技能",
        FuiCapabilityKind.Agent => "代理",
        FuiCapabilityKind.Gateway => "网关",
        FuiCapabilityKind.Server => "服务器",
        FuiCapabilityKind.Script => "脚本",
        _ => "能力"
    };

    internal static string KindGlyph(FuiCapabilityKind kind) => kind switch
    {
        FuiCapabilityKind.Tool => "▸",
        FuiCapabilityKind.Skill => "◇",
        FuiCapabilityKind.Agent => "●",
        FuiCapabilityKind.Gateway => "⇄",
        FuiCapabilityKind.Server => "◇",
        FuiCapabilityKind.Script => "▸",
        _ => "·"
    };

    internal static FuiCapabilitySource DynamicSource(DynamicCapabilityKind kind) => kind switch
    {
        DynamicCapabilityKind.Mcp => FuiCapabilitySource.Mcp,
        DynamicCapabilityKind.Skill => FuiCapabilitySource.Skill,
        _ => FuiCapabilitySource.Extension
    };

    internal static FuiCapabilityKind DynamicKind(DynamicCapabilityKind kind) => kind switch
    {
        DynamicCapabilityKind.Mcp => FuiCapabilityKind.Server,
        DynamicCapabilityKind.Skill => FuiCapabilityKind.Skill,
        _ => FuiCapabilityKind.Script
    };

    internal static string ScopeLabel(string scope) => scope switch
    {
        "session" => "会话",
        "project" => "项目",
        "global" => "全局",
        "builtin" => "内置",
        _ => scope
    };

    internal static string StatusLabel(DynamicCapabilityEntry entry) => entry.Status switch
    {
        "active" => "已启用",
        "manual" => "仅手动调用",
        "idle" when entry.Kind == DynamicCapabilityKind.Mcp => "已安装 · 待连接",
        "idle" => "已安装 · 待生效",
        "pending" => "待生效",
        "connected" => "已连接",
        "disabled" => "已停用",
        "shadowed" => "被覆盖",
        "blocked" => "已阻止",
        "error" => "错误",
        _ => entry.Status
    };

    internal static bool CanInvokeSkill(DynamicCapabilityEntry entry) =>
        entry.Kind == DynamicCapabilityKind.Skill && entry.Status is ("active" or "manual");

    internal static string TrustStatusLabel(ProjectTrustDecision? decision) => decision switch
    {
        ProjectTrustDecision.Trust => "已信任",
        ProjectTrustDecision.DoNotTrust => "不信任",
        _ => "待决定"
    };

    internal static string TrustChoiceLabel(ProjectTrustDecision decision) =>
        decision == ProjectTrustDecision.Trust ? "信任此项目" : "不信任此项目";

    internal static string TrustDetail(ProjectTrustStatus trust) =>
        $"项目 {trust.ProjectPath}\n当前状态 {TrustStatusLabel(trust.Decision)}\n" +
        "影响项目 MCP（.fumo/mcp.json）、脚本（.fumo/tools）、技能（.fumo/skills 及其他项目技能目录）和项目级保存。" +
        (trust.ProtectedResources.Count > 0 ? "\n" + string.Join('\n', trust.ProtectedResources) : "");

    internal static string CapabilityDetail(FuiCapabilityEntry entry)
    {
        var owner = string.IsNullOrWhiteSpace(entry.Owner) ? "" : $"\n归属 {entry.Owner}";
        var invocation = entry.Kind switch
        {
            FuiCapabilityKind.Skill => $"\n调用 /skill:{entry.Name}",
            FuiCapabilityKind.Agent => $"\n调用 subagent · {entry.Name}",
            _ => ""
        };
        return $"{SourceKey(entry.Source)} · {KindLabel(entry.Kind)} · {entry.Description}{owner}{invocation}";
    }

    internal static string CapabilityTitle(FuiCapabilitySource? source, FuiCapabilityKind? kind) =>
        "能力目录 · " +
        (source is { } selectedSource ? SourceLabel(selectedSource) : "全部来源") + " · " +
        (kind is { } selectedKind ? KindLabel(selectedKind) : "全部类型");

    internal static FuiCapabilitySource? NextSource(FuiCapabilitySource? source, bool backward = false)
    {
        var values = Enum.GetValues<FuiCapabilitySource>();
        if (source is null) return backward ? values[^1] : values[0];
        var index = Array.IndexOf(values, source.Value);
        index = backward ? index - 1 : index + 1;
        return index < 0 || index >= values.Length ? null : values[index];
    }

    internal static FuiCapabilityKind? NextKind(FuiCapabilityKind? kind, bool backward = false)
    {
        var values = Enum.GetValues<FuiCapabilityKind>();
        if (kind is null) return backward ? values[^1] : values[0];
        var index = Array.IndexOf(values, kind.Value);
        index = backward ? index - 1 : index + 1;
        return index < 0 || index >= values.Length ? null : values[index];
    }

}
