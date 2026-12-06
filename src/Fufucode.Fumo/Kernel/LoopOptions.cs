namespace Fufucode.Core.Backend;

/// <summary>每回合的输入和观测点；不允许在回调里扩张已声明的工具集合。</summary>
public sealed record LoopOptions
{
    public Func<CancellationToken,Task>? EndRound { get; init; }
    public Action<PureAgentMessage>? OnMessageAppended { get; init; }
    public ModelStreamCallbacks? StreamCallbacks { get; init; }
    public Action<PureToolCall>? OnToolStarting { get; init; }
    public Action<PureToolCall, PureToolResult>? OnToolCompleted { get; init; }
    public IReadOnlyList<PureToolDefinition>? ToolDefinitions { get; init; }
    public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; init; }
    public Func<string?>? TakeSteering { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool NativeWebSearch { get; init; }
    public Func<CancellationToken, Task>? PrepareRequest { get; init; }
    public Action<PureUsage>? OnModelUsage { get; init; }
    public Func<CancellationToken, Task<bool>>? RecoverFromContextOverflow { get; init; }
    public Func<PermissionMode>? CurrentMode { get; init; }
    public Func<PureAgentMessage?>? TakeSteeringMessage { get; init; }
    public Func<CancellationToken, Task>? WaitForSteering { get; init; }
    public Func<PureToolCall, CancellationToken>? ToolCancellationProvider { get; init; }
    public Action<PureToolCall, Task<PureToolResult>>? OnToolDetachedToBackground { get; init; }
    public Func<string?, bool?>? ImageInput { get; init; }
    public Func<string, CapabilityDescriptor> Describe { get; init; } = ProductionToolDispatcher.Describe;
    public string Workspace { get; init; } = Environment.CurrentDirectory;
    public IToolScheduler Scheduler { get; init; } = new ResourceScheduler();
    public KernelScheduler? Execution { get; init; }
    public Func<GenerationFrame?>? Frame { get; init; }
    public Func<string?, long?>? ContextCapacity { get; init; }
    public KernelParameters Parameters { get; init; } = new();
    public KernelBudget Budget { get; init; } = new();
    public Func<KernelEvent, long>? RecordEvent { get; init; }
}
