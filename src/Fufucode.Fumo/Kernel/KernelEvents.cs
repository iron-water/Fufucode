using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Fufucode.Core.Backend;

public sealed record KernelEvent(string Kind, PureAgentMessage? Message = null, PureToolCall? Call = null,
    PureToolResult? Result = null, string? Detail = null, int? ProcessId = null, bool ExternalEffects = false)
{
    public long Sequence { get; init; }
    public long Generation { get; init; } = 1;
    public string? Checkpoint { get; init; }
    public string RulesVersion { get; init; } = "1";
    public string ToolsVersion { get; init; } = "1";
    public PureUsage? Usage { get; init; }
    public decimal? Cost { get; init; }
}

public interface IKernelEventLog
{
    KernelEvent Append(KernelEvent entry);
    IReadOnlyList<KernelEvent> Read(long after = 0);
    IAsyncEnumerable<KernelEvent> Subscribe(long after = 0, CancellationToken token = default);
}
public interface IContextRenderer { IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events); }

/// <summary>订阅从指定序号无缝追到实时尾部；不依赖宿主拉取进度才允许内核继续。</summary>
public sealed partial class KernelEventLog : IKernelEventLog
{
    private readonly Lock _gate = new();
    private readonly List<KernelEvent> _events = [];
    private readonly HashSet<ChannelWriter<KernelEvent>> _listeners = [];
    public KernelEvent Append(KernelEvent entry)
    {
        lock (_gate)
        {
            entry = entry with { Sequence = _events.Count + 1L };
            _events.Add(entry);
            foreach (var listener in _listeners) listener.TryWrite(entry);
            return entry;
        }
    }
    public IReadOnlyList<KernelEvent> Read(long after = 0)
    { lock (_gate) return _events.Skip((int)Math.Clamp(after, 0, _events.Count)).ToArray(); }
    public async IAsyncEnumerable<KernelEvent> Subscribe(long after = 0, [EnumeratorCancellation] CancellationToken token = default)
    {
        var channel = Channel.CreateUnbounded<KernelEvent>(new() { SingleReader = true });
        lock (_gate)
        {
            foreach (var entry in Read(after)) channel.Writer.TryWrite(entry);
            _listeners.Add(channel.Writer);
        }
        try { await foreach (var entry in channel.Reader.ReadAllAsync(token)) yield return entry; }
        finally { lock (_gate) _listeners.Remove(channel.Writer); }
    }
}
