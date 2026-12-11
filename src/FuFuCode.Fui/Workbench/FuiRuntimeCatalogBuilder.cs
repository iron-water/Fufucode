using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed record FuiRuntimeCatalogInput(
    bool PlanMode,
    IReadOnlyList<PureToolDefinition> NativeTools,
    IReadOnlyList<HostExtensionTool> ExtensionTools,
    IReadOnlyList<HostSkill> Skills,
    bool HasMcpFactSource,
    bool McpAvailable,
    IReadOnlyList<HostMcpServer> McpServers,
    bool SubagentsActive,
    IReadOnlyList<NativeSubagentDescriptor> Subagents,
    IReadOnlyList<HostExtension> Extensions,
    IReadOnlyList<ExtensionScanError>? ScanErrors = null,
    Func<string, bool>? HostToolAllowed = null,
    IReadOnlyList<DynamicCapabilityEntry>? DynamicCapabilities = null,
    ProjectTrustStatus? Trust = null)
{
    /// <summary>宿主报告的运行时事实；内置工具定义两端相同，取本进程的。</summary>
    public static FuiRuntimeCatalogInput From(HostRuntimeFacts facts, bool planMode) => new(
        planMode,
        ProductionToolDispatcher.GetBuiltinToolDefinitions(),
        facts.ExtensionTools,
        facts.Skills,
        facts.Mcp is not null,
        facts.Mcp?.Servers.Any(server => server.Enabled) == true,
        facts.Mcp?.Servers ?? [],
        facts.SubagentsActive,
        facts.Subagents,
        facts.Extensions,
        facts.ScanErrors,
        facts.DeclaredTools is { } declared ? declared.ToHashSet(StringComparer.Ordinal).Contains : null,
        facts.DynamicCapabilities,
        facts.Trust);
}

internal static class FuiRuntimeCatalogBuilder
{
    internal static FuiRuntimeCatalog Build(FuiRuntimeCatalogInput input)
    {
        var capabilities = new List<FuiCapabilityEntry>();
        foreach (var tool in input.NativeTools)
        {
            if (input.HostToolAllowed?.Invoke(tool.Name) == false) continue;
            if (input.PlanMode && !ProductionToolDispatcher.Describe(tool.Name).PlanSafe) continue;
            capabilities.Add(new(tool.Name, tool.Description, FuiCapabilitySource.Native, FuiCapabilityKind.Tool));
        }

        if (!input.PlanMode)
        {
            foreach (var tool in input.ExtensionTools)
            {
                if (input.HostToolAllowed?.Invoke(tool.Name) == false) continue;
                capabilities.Add(new(tool.Name, tool.Description, FuiCapabilitySource.Extension, FuiCapabilityKind.Tool, tool.ExtensionId));
            }

            if (input.HostToolAllowed?.Invoke(SkillRegistry.ToolName) != false)
                foreach (var skill in input.Skills.Where(skill => !skill.DisableModelInvocation))
                    capabilities.Add(new(skill.Name, skill.Description, FuiCapabilitySource.Skill, FuiCapabilityKind.Skill));

            if (input.McpAvailable && input.HostToolAllowed?.Invoke(McpGatewayDispatcher.ToolName) != false)
                capabilities.Add(new(McpGatewayDispatcher.ToolName, McpGatewayDispatcher.Definition.Description,
                    FuiCapabilitySource.Mcp, FuiCapabilityKind.Gateway));

            if (input.SubagentsActive && input.HostToolAllowed?.Invoke(NativeSubagentContract.ToolName) != false)
                foreach (var agent in input.Subagents)
                    capabilities.Add(new(agent.Name,
                        $"[{agent.Mode}] {agent.Description}",
                        FuiCapabilitySource.Subagent,
                        FuiCapabilityKind.Agent));
        }

        var toolCounts = input.ExtensionTools
            .GroupBy(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var loaded = new List<FuiExtensionRuntime>();
        var failures = new List<FuiExtensionLoadFailure>();
        foreach (var status in input.Extensions)
        {
            if (status.Phase == ExtensionPhase.Failed)
            {
                failures.Add(new(status.Id, status.Name, status.Error ?? "未知错误"));
                continue;
            }
            if (status.Phase == ExtensionPhase.Active)
            {
                loaded.Add(new(
                    status.Id,
                    status.Name,
                    status.Version,
                    status.Category,
                    toolCounts.GetValueOrDefault(status.Id),
                    status.Description,
                    IsDesktopOnly: false));
            }
            else if (!status.Offered && status.Enabled)
            {
                loaded.Add(new(
                    status.Id,
                    status.Name,
                    status.Version,
                    status.Category,
                    0,
                    status.Description,
                    IsDesktopOnly: true));
            }
        }
        if (input.ScanErrors is { Count: > 0 })
        {
            foreach (var scanError in input.ScanErrors)
            {
                var name = Path.GetFileName(scanError.Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                failures.Add(new(name, name, scanError.Error));
            }
        }
        failures.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));

        var servers = input.McpServers.Select(server => new FuiMcpServerFact(
            server.Name,
            server.Transport,
            server.Target,
            server.AuthType,
            server.Enabled,
            server.Connected)).ToArray();

        return new FuiRuntimeCatalog(
            capabilities,
            loaded,
            failures,
            servers,
            input.HasMcpFactSource,
            input.HasMcpFactSource ? null : FuiRuntimeCatalogWorkbench.EmptyMcp,
            input.PlanMode,
            input.DynamicCapabilities,
            input.Trust);
    }
}
