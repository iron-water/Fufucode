using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession
{
    public ExtensionRuntime Extensions => _project.Extensions;

    public void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _project.Interaction.Attach(sink);

    public void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _project.Interaction.Detach(sink);

    public async Task<FuiRuntimeCatalog> ReadRuntimeCatalogAsync(CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _operations.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return BuildRuntimeCatalog();
        }
        finally { _operations.Release(); }
    }

    private FuiRuntimeCatalog BuildRuntimeCatalog()
    {
        var native = _session.Chat as NativeCSharpChatSession;
        var extensionTools = _project.Extensions.Tools.ByExtension;
        var skills = native?.Skills?.All ?? [];
        var subagents = native?.Subagents is { IsActive: true } runtime ? runtime.Agents : [];
        var mcp = native?.Mcp;
        return FuiRuntimeCatalogBuilder.Build(new(
            ExecutionMode == "plan",
            ProductionToolDispatcher.GetBuiltinToolDefinitions(),
            extensionTools,
            skills,
            mcp is not null,
            mcp?.HasServers == true,
            mcp?.Servers ?? [],
            native?.Subagents is { IsActive: true },
            subagents,
            _project.Extensions.List(),
            _project.Extensions.Catalog.Errors,
            native is null ? null : native.DeclaredTools.Select(d => d.Name).ToHashSet(StringComparer.Ordinal).Contains));
    }
}
