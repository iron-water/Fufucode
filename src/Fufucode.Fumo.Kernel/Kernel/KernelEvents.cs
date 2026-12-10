using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Fufucode.Core.Backend;

public sealed record KernelEvent(string Kind, PureAgentMessage? Message = null, PureToolCall? Call = null,
    PureToolResult? Result = null, string? Detail = null, int? ProcessId = null, bool ExternalEffects = false)
{
    public long Sequence { get; init; }
    public long Generation { get; init; }
    public string? Checkpoint { get; init; }
    public ToolEffect? Effects { get; init; }
    public string RulesVersion { get; init; } = "1";
    public string ToolsVersion { get; init; } = "1";
    public PureUsage? Usage { get; init; }
    public RequestContext? Request { get; init; }
    public decimal? Cost { get; init; }
    public GenerationFrame? Frame { get; init; }
    public SessionSelection? Selection { get; init; }
    public IReadOnlyList<PureAgentMessage>? View { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Timestamp { get; init; }
}

public sealed record GenerationFrame(string? Model, string? Reasoning, IReadOnlyList<string> Names,
    IReadOnlyList<PureToolDefinition>? Tools, bool NativeWebSearch = false);
public sealed record SessionSelection(string? Model, string Thinking, string Mode, ApprovalLevel Approval);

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
    public Services.KernelEventBus Notifications { get; } = new();
    public IDisposable Observe(Services.KernelServices services)
    {
        void Save(Type type, object value) => Append(new("notification", Detail: System.Text.Json.JsonSerializer.Serialize(new
            { Contract = type.FullName, Value = System.Text.Json.JsonSerializer.SerializeToElement(value, type) })));
        services.Events.PersistentEvent += Save;
        return new Subscription(() => services.Events.PersistentEvent -= Save);
    }
    private sealed class Subscription(Action stop) : IDisposable
    { private Action? _stop = stop; public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke(); }
    public KernelEvent Append(KernelEvent entry)
    {
        lock (_gate)
        {
            entry = entry with { Sequence = _events.Count + 1L, Generation = entry.Generation != 0 ? entry.Generation : CurrentGeneration,
                Checkpoint = entry.Checkpoint ?? CurrentCheckpoint, RulesVersion = RulesStamp?.Invoke() ?? entry.RulesVersion,
                ToolsVersion = ToolVersion(entry), Usage = entry.Usage ?? entry.Message?.Usage,
                Cost = entry.Cost ?? entry.Usage?.Cost ?? entry.Message?.Usage?.Cost,
                Timestamp = entry.Timestamp ?? DateTimeOffset.UtcNow };
            Persist(entry);
            _events.Add(entry);
            foreach (var listener in _listeners) listener.TryWrite(entry);
            Notifications.Publish(entry);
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
