namespace FuFuCode.Core.Backend;

/// <summary>Composition-root capability restriction, applied after all optional tool wrappers.</summary>
public sealed class HostToolBoundary(IPureToolDispatcher inner, Func<string, bool> allowed, Action<PureToolCall>? beforeDispatch) : IPureToolDispatcher
{
    public HostToolBoundary(IPureToolDispatcher inner, Func<string, bool> allowed) : this(inner, allowed, null) { }

    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        if (!allowed(call.Name))
            return Task.FromResult(new PureToolResult(call.Id, false, "The host execution role does not permit this tool."));
        beforeDispatch?.Invoke(call);
        return inner.DispatchAsync(call, cancellationToken);
    }

    public CapabilityDescriptor? DescribeTool(string name) => allowed(name) ? inner.DescribeTool(name) : null;
}
