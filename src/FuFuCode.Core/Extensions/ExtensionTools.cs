using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Extensions;

/// <summary>
/// 扩展工具挂载点：扩展直接贡献内核 <see cref="Capability"/>（自报效应，默认 <see cref="ToolEffect.Unknown"/>）。
/// 门禁只有一条：扩展处于激活状态。工具集可以是动态的（例如 MCP 子进程启动后才有清单），
/// 因此每次读取都重新向提供方取当前工具。
/// </summary>
public sealed class ExtensionTools : ICapabilityProvider
{
    private readonly Contributions<ICapabilityProvider> _providers = new();

    public event Action? Changed
    {
        add => _providers.Changed += value;
        remove => _providers.Changed -= value;
    }

    public IDisposable Add(string extensionId, ICapabilityProvider provider)
    {
        foreach (var capability in provider.Capabilities) Validate(capability.Descriptor.Name);
        return _providers.Add(extensionId, provider);
    }

    /// <summary>当前全部扩展工具；同名时先登记者生效，与内置工具同名者丢弃。</summary>
    public IEnumerable<Capability> Capabilities =>
        _providers.Items.SelectMany(p => p.Capabilities)
            .Where(c => !ProductionToolDispatcher.IsBuiltinToolName(c.Descriptor.Name))
            .DistinctBy(c => c.Descriptor.Name, StringComparer.Ordinal)
            .ToArray();

    public IReadOnlyList<(string ExtensionId, Capability Capability)> ByExtension =>
        _providers.Entries.SelectMany(e => e.Item.Capabilities.Select(c => (e.ExtensionId, c))).ToArray();

    private void Validate(string name)
    {
        if (ProductionToolDispatcher.IsBuiltinToolName(name))
            throw new InvalidOperationException($"扩展工具 '{name}' 与内置工具同名。");
        if (_providers.Items.SelectMany(p => p.Capabilities).Any(c => c.Descriptor.Name == name))
            throw new InvalidOperationException($"扩展工具 '{name}' 已由其他扩展提供。");
    }
}

/// <summary>固定工具集的便捷提供方。</summary>
public sealed class StaticCapabilities(IReadOnlyList<Capability> capabilities) : ICapabilityProvider
{
    public IEnumerable<Capability> Capabilities => capabilities;
}

public static class ExtensionToolScopeExtensions
{
    public static void AddTools(this IExtensionScope scope, ICapabilityProvider provider) =>
        scope.Add(scope.Require<ExtensionTools>().Add(scope.Context.Id, provider));

    public static void AddTools(this IExtensionScope scope, params Capability[] capabilities) =>
        scope.AddTools(new StaticCapabilities(capabilities));

    /// <summary>外部效应未知的工具：内核按双向屏障调度。</summary>
    public static Capability Tool(string name, string description, string parametersJsonSchema,
        Func<PureToolCall, CancellationToken, Task<PureToolResult>> execute, ToolEffect effects = ToolEffect.Unknown, string? origin = null) =>
        new(new CapabilityDescriptor(new PureToolDefinition(name, description, parametersJsonSchema), effects, TrustTier.External)
        {
            Source = ToolSource.Extension,
            Origin = origin
        }, execute);
}
