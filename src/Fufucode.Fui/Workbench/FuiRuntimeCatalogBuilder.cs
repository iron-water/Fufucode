using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

internal sealed record FuiRuntimeCatalogInput(
    bool PlanMode,
    IReadOnlyList<PureToolDefinition> NativeTools,
    IReadOnlyList<(string ExtensionId, Capability Capability)> ExtensionTools,
    IReadOnlyList<SkillDefinition> Skills,
    bool HasMcpFactSource,
    bool McpAvailable,
    IReadOnlyList<McpServerConfig> McpServers,
    bool SubagentsActive,
    IReadOnlyList<NativeSubagentDescriptor> Subagents,
    IReadOnlyList<ExtensionStatus> Extensions,
    IReadOnlyList<ExtensionScanError>? ScanErrors = null,
    Func<string, bool>? HostToolAllowed = null);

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
            foreach (var (extensionId, capability) in input.ExtensionTools)
            {
                var tool = capability.Descriptor.Definition;
                if (input.HostToolAllowed?.Invoke(tool.Name) == false) continue;
                capabilities.Add(new(tool.Name, tool.Description, FuiCapabilitySource.Extension, FuiCapabilityKind.Tool, extensionId));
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
            var manifest = status.Manifest;
            if (status.Phase == ExtensionPhase.Failed)
            {
                failures.Add(new(status.Id, manifest.Name, status.Error ?? "未知错误"));
                continue;
            }
            if (status.Phase == ExtensionPhase.Active)
            {
                loaded.Add(new(
                    status.Id,
                    manifest.Name,
                    manifest.Version,
                    manifest.Category,
                    toolCounts.GetValueOrDefault(status.Id),
                    manifest.Description,
                    IsDesktopOnly: false));
            }
            else if (!status.Offered && status.Enabled)
            {
                loaded.Add(new(
                    status.Id,
                    manifest.Name,
                    manifest.Version,
                    manifest.Category,
                    0,
                    manifest.Description,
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
            SafeTarget(server),
            server.Auth?.Type,
            server.Enabled)).ToArray();

        return new FuiRuntimeCatalog(
            capabilities,
            loaded,
            failures,
            servers,
            input.HasMcpFactSource,
            input.HasMcpFactSource ? null : FuiRuntimeCatalogWorkbench.EmptyMcp,
            input.PlanMode);
    }

    private static string SafeTarget(McpServerConfig server)
    {
        if (server.Transport == "stdio")
        {
            var command = string.IsNullOrWhiteSpace(server.Command) ? "未提供命令" : Path.GetFileName(server.Command);
            var count = server.Args?.Count ?? 0;
            return command + (count == 0 ? "" : $" · 参数 {count} 项");
        }

        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri))
            return string.IsNullOrWhiteSpace(server.Url) ? "未提供 URL" : "URL 无法显示";
        var path = string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/" ? "" : uri.AbsolutePath;
        return uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port) + path;
    }
}
