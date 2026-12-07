namespace Fufucode.Core.Backend;

public sealed record KernelBudget(int? Rounds = null, TimeSpan? WallTime = null, long? Tokens = null);
public enum ApprovalLevel { Full, Automatic, Rules, Human }
public interface IKernelPermissions { ApprovalLevel Level { get; } bool Tighten(ApprovalLevel level); }

/// <summary>宿主的最低审批强度不可由模型解除；只有持有宿主对象的人类入口可放宽。</summary>
public sealed class KernelPermissions(ApprovalLevel minimum = ApprovalLevel.Full) : IKernelPermissions
{
    private readonly Lock _gate = new();
    private readonly ApprovalLevel _minimum = minimum;
    private ApprovalLevel _level = minimum;
    public ApprovalLevel Level { get { lock (_gate) return _level; } }
    public bool Tighten(ApprovalLevel level)
    {
        lock (_gate)
        {
            if (!Enum.IsDefined(level) || level < _level) return false;
            _level = level;
            return true;
        }
    }
    public void SetByHost(ApprovalLevel level)
    {
        if (!Enum.IsDefined(level) || level < _minimum) throw new UnauthorizedAccessException("不能放宽宿主设定的审批上限。");
        lock (_gate) _level = level;
    }
}

/// <summary>Chat、CLI 或其他宿主为一场会话提供的契约。</summary>
public sealed record KernelHost(string Identity, string Workspace, ToolEffect Allowed = ToolEffect.All)
{
    public KernelBudget Budget { get; init; } = new();
    public WorkspaceIdentity? WorkspaceIdentity { get; init; }
    /// <summary>是否为受管隔离工作树（如 Graph 执行副本或子代理 worktree）；为 true 时启用工作树读写边界墙。普通会话默认为 false。</summary>
    public bool ManagedWorkspace { get; init; }
    public bool CheckpointPerRound { get; init; }
    public Action<string>? RoundCheckpoint { get; init; }
    /// <summary>宿主单次运行的影子 Git 检查点覆写（auto / on / off）；null 时按项目 .fumo/workspace.json 与全局设置解析。</summary>
    public string? CheckpointsMode { get; init; }
    /// <summary>
    /// 本会话工具命令进程的环境变量；null 继承宿主进程。会话宿主一个进程服务多端，
    /// 用它把「打开该会话的客户端」的环境（PATH、venv、开发 shell）交给工具。
    /// </summary>
    public IReadOnlyDictionary<string, string>? ProcessEnvironment { get; init; }
    public KernelPermissions Permissions { get; init; } = new();
    public ModelGrant GrantCeiling { get; init; } = ModelGrant.All;
    public SubagentPolicy? Subagents { get; init; }
    public Services.KernelServices? ApplicationServices { get; init; }
    /// <summary>纯 C# 宿主代码按会话注入的受管能力提供者（不得覆盖内核内置原语或元工具，不开放给动态脚本或 ext/ 扩展）。</summary>
    public Func<IEnumerable<ICapabilityProvider>>? CapabilityProviders { get; init; }
    public Func<CapabilityDescriptor,bool>? Authorize { get; init; }
    public bool Allows(CapabilityDescriptor tool) => (tool.Effects & ~Allowed) == 0 && (Authorize?.Invoke(tool) ?? true);
}

public interface IApprover { Task<bool> ApproveAsync(PureToolCall call, CancellationToken token); }

/// <summary>外部安全规则在触发显式人工确认时写入的异步局部标记（避免内核反向引用安全实现）。</summary>
public static class ApprovalContext
{
    private static readonly AsyncLocal<bool> RequiredSlot = new();
    public static bool SecurityApprovalRequired
    {
        get => RequiredSlot.Value;
        set => RequiredSlot.Value = value;
    }
}

public sealed class SessionApprover(KernelPermissions permissions, Func<PureToolCall, CapabilityDescriptor> describe,
    Func<PureToolCall, CancellationToken, Task<bool>> ask) : IApprover
{
    private static readonly SemaphoreSlim HumanDialog = new(1, 1);
    public Task<bool> ApproveAsync(PureToolCall call, CancellationToken token) => permissions.Level switch
    {
        ApprovalLevel.Full => Task.FromResult(true),
        ApprovalLevel.Automatic when !ApprovalContext.SecurityApprovalRequired &&
            !describe(call).ExternalEffects => Task.FromResult(true),
        ApprovalLevel.Rules when !ApprovalContext.SecurityApprovalRequired && describe(call).PlanSafeFor(call) => Task.FromResult(true),
        _ => AskOne(call, token)
    };
    private async Task<bool> AskOne(PureToolCall call, CancellationToken token)
    {
        await HumanDialog.WaitAsync(token).ConfigureAwait(false);
        try { return await ask(call, token).ConfigureAwait(false); }
        finally { HumanDialog.Release(); }
    }
}
