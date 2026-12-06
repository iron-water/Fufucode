using System.Text.Json;

namespace Fufucode.Core.Backend;

[Flags]
public enum ToolEffect { None = 0, Read = 1, Write = 2, Execute = 4, Network = 8, Device = 16, Session = 32, Unknown = 64, All = 127 }
public enum TrustTier { Kernel, External }
public enum ToolSource { Meta, Primitive, Script, Extension }
public enum ResourceAccess { Read, Write, Exclusive, Barrier }
public sealed record ResourceClaim(string Key, ResourceAccess Access);

/// <summary>受保护的内核元工具与保留集合入口名（单一事实源）；动态脚本与外部插件均不得同名覆盖。</summary>
public static class CapabilityNames
{
    public static IReadOnlySet<string> Meta { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        KernelCapability.ToolName,
        ScriptCatalog.ToolName,
        WorkspaceTimeline.ToolName,
        WorkspaceTimeline.RecallToolName,
        "kernel_rollback",
        SkillRegistry.ToolName,
        McpGatewayDispatcher.ToolName,
        NativeSubagentContract.ToolName,
    };

    public static bool IsMeta(string? name) => !string.IsNullOrEmpty(name) && Meta.Contains(name);
}

/// <summary>名字只作路由键；授权、并发和检查点都读同一份元数据。</summary>
public sealed record CapabilityDescriptor(PureToolDefinition Definition, ToolEffect Effects, TrustTier Trust = TrustTier.Kernel,
    string? PathArgument = null, bool Detachable = false, bool LineSelector = false)
{
    public string Name => Definition.Name;
    public ToolSource Source { get; init; } = ToolSource.Primitive;
    public string? Origin { get; init; }
    /// <summary>集合入口工具（如 skill/mcp）按具体调用参数判断本次调用是否严格只读；null 表示仅按 <see cref="PlanSafe"/> 判断。</summary>
    public Func<PureToolCall, bool>? IsReadOnlyCall { get; init; }
    public bool PlanSafe => (Effects & ~(ToolEffect.Read | ToolEffect.Session)) == 0;
    public bool PlanSafeFor(PureToolCall call) => PlanSafe || (IsReadOnlyCall?.Invoke(call) == true);
    public bool ChangesWorkspace => (Effects & (ToolEffect.Write | ToolEffect.Execute | ToolEffect.Unknown)) != 0;
    public bool ExternalEffects => (Effects & (ToolEffect.Execute | ToolEffect.Network | ToolEffect.Device | ToolEffect.Unknown)) != 0;
    public IReadOnlyList<ResourceClaim> Resources { get; init; } = [];
    public IReadOnlyList<CapacityClaim> Pools { get; init; } = [];
    /// <summary>工具级结果字符上限；null 表示沿用内核全局 ToolHeadChars + ToolTailChars。</summary>
    public int? MaxResultChars { get; init; }
    /// <summary>按单次调用参数动态声明资源锁（如 subagent 仅对 shared_rw/apply 设屏障）。</summary>
    public Func<PureToolCall, string, ResourceClaim>? CustomClaim { get; init; }
    /// <summary>为 true 时表示能力内部自行编排父工作区检查点，外层 WorkspaceTimeline.Track 不重复套锁拍照。</summary>
    public bool TracksOwnCheckpoints { get; init; }
    public IReadOnlyList<ResourceClaim> Claims(PureToolCall call, string root) => Effects.HasFlag(ToolEffect.Unknown) || Resources.Count == 0 ? [Claim(call, root)] : Resources;
    public static CapabilityDescriptor External(PureToolDefinition definition, ToolSource source = ToolSource.Extension, string? origin = null) =>
        new(definition, ToolEffect.Unknown, TrustTier.External) { Source = source, Origin = origin };
    public static CapabilityDescriptor Meta(PureToolDefinition definition, ToolEffect effects, TrustTier trust = TrustTier.Kernel, string origin = "kernel") =>
        new(definition, effects, trust) { Source = ToolSource.Meta, Origin = origin };

    public ResourceClaim Claim(PureToolCall call, string root)
    {
        if (CustomClaim is { } custom && !Effects.HasFlag(ToolEffect.Unknown)) return custom(call, root);
        if (Effects == ToolEffect.Session) return new("session", ResourceAccess.Exclusive);
        if (ExternalEffects || (ChangesWorkspace && PathArgument is null)) return new("*", ResourceAccess.Barrier);
        if (PathArgument is null) return new(Name, ResourceAccess.Read);
        try
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var path = args.RootElement.TryGetProperty(PathArgument, out var value) ? value.GetString() ?? "." : ".";
            if (LineSelector) path = ProductionToolDispatcher.SplitReadSelector(path).Path;
            return new(ProductionToolDispatcher.ResolveRealPath(Path.GetFullPath(path, root)),
                ChangesWorkspace ? ResourceAccess.Write : ResourceAccess.Read);
        }
        catch (Exception e) when (e is IOException or ArgumentException or JsonException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        { return new("*", ResourceAccess.Barrier); }
    }
}

public sealed record Capability(CapabilityDescriptor Descriptor, Func<PureToolCall, CancellationToken, Task<PureToolResult>> Execute);
public interface ICapabilityProvider { IEnumerable<Capability> Capabilities { get; } }
public interface ICapabilityBus : IPureToolDispatcher { IReadOnlyList<CapabilityDescriptor> Catalog(); CapabilityDescriptor? Find(string name); }

/// <summary>实际执行时重新取路由，已撤回的工具不能靠旧 schema 继续使用。</summary>
public sealed class CapabilityBus(Func<IEnumerable<Capability>> routes, KernelHost host) : ICapabilityBus
{
    private IEnumerable<Capability> Available() => routes().Where(c => host.Allows(c.Descriptor)).DistinctBy(c => c.Descriptor.Name, StringComparer.Ordinal);
    public IReadOnlyList<CapabilityDescriptor> Catalog() => Available().Select(c => c.Descriptor).OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
    public CapabilityDescriptor? Find(string name) => Available().FirstOrDefault(c => c.Descriptor.Name == name)?.Descriptor;
    public Action<KernelEvent>? Observe { get; init; }
    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        var capability = Available().FirstOrDefault(c => c.Descriptor.Name == call.Name);
        if (capability is null) return new(call.Id, false, $"工具未注册或不在当前角色授权内：{call.Name}");
        Observe?.Invoke(new("dispatched", Call: call, ExternalEffects: capability.Descriptor.ExternalEffects) { Effects=capability.Descriptor.Effects });
        try
        {
            var result = await capability.Execute(call, cancellationToken).ConfigureAwait(false);
            Observe?.Invoke(new("executed", Call: call, Result: result, ExternalEffects: capability.Descriptor.ExternalEffects));
            return result;
        }
        catch
        {
            Observe?.Invoke(new("interrupted", Call: call, ExternalEffects: capability.Descriptor.ExternalEffects));
            throw;
        }
    }
}

public interface IToolScheduler { bool Conflicts(ResourceClaim left, ResourceClaim right); }

/// <summary>阶段 1 的保序批次仅合并相容的相邻资源；未知副作用是双向屏障。</summary>
public sealed class ResourceScheduler : IToolScheduler
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public bool Conflicts(ResourceClaim left, ResourceClaim right)
    {
        if (left.Access == ResourceAccess.Barrier || right.Access == ResourceAccess.Barrier) return true;
        if (left.Access == ResourceAccess.Read && right.Access == ResourceAccess.Read) return false;
        return string.Equals(left.Key, right.Key, Comparison) || Within(left.Key, right.Key) || Within(right.Key, left.Key);
    }
    private static bool Within(string path, string parent) => path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, Comparison);
}
