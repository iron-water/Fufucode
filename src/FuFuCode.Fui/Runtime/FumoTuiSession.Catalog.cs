using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    public ExtensionRuntime Extensions => _runtime.Extensions;

    public void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _runtime.Interaction.Attach(sink);

    public void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _runtime.Interaction.Detach(sink);

    /// <summary>能力目录按宿主里这条会话的实际运行时事实构建（本轮声明的工具、技能、MCP、子代理与扩展）。</summary>
    public async Task<FuiRuntimeCatalog> ReadRuntimeCatalogAsync(CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var facts = await FuiHostCalls.Run(() => _remote.RuntimeAsync(operation.Token));
        return FuiRuntimeCatalogBuilder.Build(FuiRuntimeCatalogInput.From(facts, ExecutionMode == "plan"));
    }

    public async Task<string> ManageDynamicAsync(DynamicCapabilityEntry entry, DynamicCapabilityAction action, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => _remote.ManageDynamicAsync(entry.Kind, action, entry.Name, entry.Scope, operation.Token));
    }

    public async Task<ProjectTrustStatus> SetProjectTrustAsync(ProjectTrustDecision decision, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => _remote.SetProjectTrustAsync(decision, operation.Token));
    }
}
