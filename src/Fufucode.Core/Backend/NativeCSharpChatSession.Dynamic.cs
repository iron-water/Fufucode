namespace Fufucode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    public async Task<IReadOnlyList<DynamicCapabilityEntry>> ListDynamicAsync(CancellationToken ct)
    {
        var entries = new List<DynamicCapabilityEntry>();
        if (_mcp is not null) entries.AddRange(await _mcp.ListDynamicAsync(ct).ConfigureAwait(false));
        if (_scripts is not null) entries.AddRange(await _scripts.ListDynamicAsync(ct).ConfigureAwait(false));
        if (_skills is not null) entries.AddRange(await _skills.ListDynamicAsync(ct).ConfigureAwait(false));
        return entries;
    }

    public Task<string> ManageDynamicAsync(DynamicCapabilityKind kind, DynamicCapabilityAction action,
        string name, string scope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        return kind switch
        {
            DynamicCapabilityKind.Mcp when _mcp is not null => _mcp.ManageDynamicAsync(action, name, scope, ct),
            DynamicCapabilityKind.Script when _scripts is not null => _scripts.ManageDynamicAsync(action, name, scope, ct),
            DynamicCapabilityKind.Skill when _skills is not null => _skills.ManageDynamicAsync(action, name, scope, ct),
            _ => throw new NotSupportedException("当前会话未提供该能力来源。"),
        };
    }
}
