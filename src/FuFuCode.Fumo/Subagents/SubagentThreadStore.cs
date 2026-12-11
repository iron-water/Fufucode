using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

internal enum SubagentThreadState
{
    Running,
    Completed,
    Failed,
    Truncated,
    Stopped,
}

/// <summary>子代理线程在首轮解析完成后的不可变执行配置（供后续 send 多轮追问与中断恢复复用，不放宽权限）。</summary>
internal sealed record SubagentThreadConfig(
    string BaseAgentName,
    string DisplayName,
    SubagentWorkspace Workspace,
    SubagentTaskSpec OriginalSpec,
    AgentDefinition? Preset,
    string RolePrompt,
    bool UseFork,
    IReadOnlyList<string> RequestToolNames,
    IReadOnlyList<PureToolDefinition> RequestToolDefinitions,
    string? ResolvedModel,
    string? ResolvedEffort,
    int? MaxTurns,
    int? TimeoutSeconds,
    int? ChildMaxDepth,
    ApprovalLevel EffectiveApproval,
    string? OutputSchema,
    SubagentSchemaMode SchemaMode,
    SubagentGrant? Grant);

/// <summary>
/// 单个子代理的可续聊/中断可恢复/后台异步线程句柄：
/// - 同步与后台子代理都在启动前登记，保留轻量对话历史与工具轨迹，支持中断恢复、action="send" 多轮追问与运行中插队纠偏；
/// - 持锁检查 Running / SteerQueue，确保刚结束前抵达的纠偏消息不会静默丢失；
/// - 通过 ActiveWaiters 计数避免父代理在 wait 返回后又收到重复自动唤醒通知。
/// </summary>
internal sealed class SubagentThread
{
    private readonly Lock _gate = new();
    private readonly Queue<string> _steerQueue = new();
    private readonly long _createdTimestamp = Stopwatch.GetTimestamp();

    private SubagentThreadState _state;
    private int _turnCount;
    private CancellationTokenSource? _activeCts;
    private Task<SubagentResult>? _activeTask;
    private int _activeWaiters;
    private bool _stopRequested;
    private long _turnStartedTimestamp;
    private long _settledElapsedMs;
    private DateTimeOffset _firstAt;
    private DateTimeOffset _lastAt;
    private string? _lastDetail;
    private int _toolCalls;
    private IReadOnlyList<SubagentToolTrace>? _interruptedTrace;
    private SubagentThreadConfig? _config;
    private IReadOnlyList<PureAgentMessage> _history = [];
    private SubagentResult? _lastResult;
    private string? _lastCardContent;
    private string? _worktreeBaseHead;
    private string? _worktreePatchPath;
    private string? _worktreePatchSha256;

    public SubagentThread(
        string jobId,
        string displayName,
        SubagentWorkspace workspace,
        string? description,
        string? parentJobId,
        bool startsRunning,
        DateTimeOffset? firstAt = null)
    {
        JobId = jobId;
        DisplayName = displayName;
        Workspace = workspace;
        Description = description;
        ParentJobId = parentJobId;
        _state = startsRunning ? SubagentThreadState.Running : SubagentThreadState.Completed;
        _turnCount = startsRunning ? 1 : 0;
        _turnStartedTimestamp = Stopwatch.GetTimestamp();
        _firstAt = firstAt ?? DateTimeOffset.UtcNow;
        _lastAt = _firstAt;
        _lastDetail = description;
    }

    public string JobId { get; }
    public string DisplayName { get; private set; }
    public SubagentWorkspace Workspace { get; private set; }
    public string? Description { get; }
    public string? ParentJobId { get; }

    public bool IsRunning { get { lock (_gate) return _state == SubagentThreadState.Running; } }
    public SubagentThreadState State { get { lock (_gate) return _state; } }
    public int TurnCount { get { lock (_gate) return _turnCount; } }

    public SubagentThreadSnapshot Snapshot()
    {
        lock (_gate)
        {
            var elapsedMs = _state == SubagentThreadState.Running
                ? (long)Stopwatch.GetElapsedTime(_turnStartedTimestamp).TotalMilliseconds
                : _lastResult?.DurationMs ?? _settledElapsedMs;
            var toolCalls = _lastResult?.ToolCalls ?? _toolCalls;
            return new SubagentThreadSnapshot(
                JobId,
                DisplayName,
                Workspace,
                _state,
                _turnCount,
                elapsedMs,
                Description,
                ParentJobId,
                _lastResult,
                _lastCardContent,
                _steerQueue.Count,
                _config is not null && _history.Count > 0,
                toolCalls,
                _lastDetail,
                _firstAt,
                _lastAt,
                _state == SubagentThreadState.Running && _activeCts is not null);
        }
    }

    public NativeSubagentJobSnapshot ToJobSnapshot()
    {
        var s = Snapshot();
        return new NativeSubagentJobSnapshot(
            s.JobId,
            s.DisplayName,
            s.Workspace.ToWireName(),
            s.WireState,
            s.TurnCount,
            s.ElapsedMs,
            s.ToolCalls,
            s.Resumable,
            s.CanStop,
            s.Description,
            s.ParentJobId,
            s.LastDetail,
            s.FirstAt,
            s.LastAt);
    }

    public bool TryAttachRunningTurn(int turn, CancellationTokenSource cts, Task<SubagentResult> task)
    {
        lock (_gate)
        {
            _turnCount = turn;
            _state = SubagentThreadState.Running;
            _stopRequested = false;
            _activeCts = cts;
            _activeTask = task;
            _turnStartedTimestamp = Stopwatch.GetTimestamp();
            _lastAt = DateTimeOffset.UtcNow;
            return true;
        }
    }

    /// <summary>尝试开始新一轮追问；若当前正在运行，则原子入队到 SteerQueue 并返回 Steered（已插队纠偏）。</summary>
    public SendDispatchMode TryBeginFollowUpOrSteer(
        string message,
        out int nextTurn,
        out SubagentThreadConfig? config,
        out IReadOnlyList<PureAgentMessage> history,
        out (string? BaseHead, string? PatchPath, string? PatchSha256) worktreeState)
    {
        lock (_gate)
        {
            if (_state == SubagentThreadState.Running)
            {
                _steerQueue.Enqueue(message);
                nextTurn = _turnCount;
                config = null;
                history = [];
                worktreeState = default;
                return SendDispatchMode.Steered;
            }
            if (_config is null || _history.Count == 0)
            {
                nextTurn = _turnCount;
                config = null;
                history = [];
                worktreeState = default;
                return SendDispatchMode.NotResumable;
            }
            _state = SubagentThreadState.Running;
            _stopRequested = false;
            _turnCount++;
            _turnStartedTimestamp = Stopwatch.GetTimestamp();
            _lastAt = DateTimeOffset.UtcNow;
            nextTurn = _turnCount;
            config = _config;
            history = _history;
            worktreeState = (_worktreeBaseHead, _worktreePatchPath, _worktreePatchSha256);
            return SendDispatchMode.StartedFollowUp;
        }
    }

    public PureAgentMessage? TryDequeueSteering()
    {
        lock (_gate)
        {
            return _steerQueue.Count > 0
                ? new PureAgentMessage(PureAgentRole.User, _steerQueue.Dequeue())
                : null;
        }
    }

    /// <summary>在进入模型循环前登记已解析配置与初始消息，确保首轮模型响应前被取消仍可恢复。</summary>
    public void CaptureThreadSetup(
        SubagentThreadConfig config,
        string? baseHead = null,
        IReadOnlyList<PureAgentMessage>? initialMessages = null)
    {
        lock (_gate)
        {
            DisplayName = string.IsNullOrWhiteSpace(config.DisplayName) ? config.BaseAgentName : config.DisplayName;
            Workspace = config.Workspace;
            _config = config;
            if (!string.IsNullOrWhiteSpace(baseHead) && string.IsNullOrWhiteSpace(_worktreeBaseHead))
                _worktreeBaseHead = baseHead;
            if (_history.Count == 0 && initialMessages is { Count: > 0 })
                _history = initialMessages;
            _lastAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>记录单次工具执行完成（实时更新工具计数，避免中断或重启后工具数归零）。</summary>
    public void NoteToolCompleted(string toolName)
    {
        lock (_gate)
        {
            _toolCalls++;
            _lastDetail = toolName;
            _lastAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// 尝试结束当前轮次；若期间有纠偏消息恰好在终态检查后抵达且未请求停止，
    /// 保持 Running 并返回该消息由后台循环立即续跑，防止纠偏消息丢失。
    /// </summary>
    public bool TryCompleteTurn(
        SubagentResult result,
        string cardContent,
        out string? pendingSteer,
        out bool shouldNotify,
        out bool wasStopped)
    {
        lock (_gate)
        {
            DisplayName = string.IsNullOrWhiteSpace(result.DisplayName) ? result.AgentName : result.DisplayName;
            Workspace = result.Workspace;
            if (result.ThreadConfig is { } cfg) _config = cfg;
            if (result.History is { Count: > 0 } hist) _history = hist;
            if (result.Workspace == SubagentWorkspace.Worktree)
            {
                if (!string.IsNullOrWhiteSpace(result.BaseHead)) _worktreeBaseHead = result.BaseHead;
                if (!string.IsNullOrWhiteSpace(result.PatchPath))
                {
                    _worktreePatchPath = result.PatchPath;
                    _worktreePatchSha256 = result.PatchSha256;
                }
                else if (result.Success && result.ChangedFiles is { Count: 0 })
                {
                    _worktreePatchPath = null;
                    _worktreePatchSha256 = null;
                }
            }
            _lastResult = result;
            _lastCardContent = cardContent;
            _toolCalls = Math.Max(_toolCalls, result.ToolCalls);
            _settledElapsedMs = result.DurationMs ?? (long)Stopwatch.GetElapsedTime(_turnStartedTimestamp).TotalMilliseconds;
            _lastAt = DateTimeOffset.UtcNow;
            _lastDetail = result.Error ?? Description ?? _lastDetail;

            wasStopped = _stopRequested || result.Stopped;
            if (!wasStopped && _steerQueue.Count > 0 && _config is not null && _history.Count > 0)
            {
                pendingSteer = _steerQueue.Dequeue();
                _turnCount++;
                _turnStartedTimestamp = Stopwatch.GetTimestamp();
                shouldNotify = false;
                return false;
            }

            pendingSteer = null;
            _steerQueue.Clear();
            _state = wasStopped
                ? SubagentThreadState.Stopped
                : !result.Success
                    ? SubagentThreadState.Failed
                    : result.Truncated
                        ? SubagentThreadState.Truncated
                        : SubagentThreadState.Completed;
            _activeCts = null;
            _activeTask = null;
            shouldNotify = _activeWaiters == 0 && !wasStopped;
            return true;
        }
    }

    public void RecordSyncResult(SubagentResult result, string cardContent)
    {
        lock (_gate)
        {
            DisplayName = string.IsNullOrWhiteSpace(result.DisplayName) ? result.AgentName : result.DisplayName;
            Workspace = result.Workspace;
            if (_turnCount == 0) _turnCount = Math.Max(1, result.Turn);
            if (result.ThreadConfig is { } cfg) _config = cfg;
            if (result.History is { Count: > 0 } hist) _history = hist;
            if (result.Workspace == SubagentWorkspace.Worktree)
            {
                if (!string.IsNullOrWhiteSpace(result.BaseHead)) _worktreeBaseHead = result.BaseHead;
                if (!string.IsNullOrWhiteSpace(result.PatchPath))
                {
                    _worktreePatchPath = result.PatchPath;
                    _worktreePatchSha256 = result.PatchSha256;
                }
                else if (result.Success && result.ChangedFiles is { Count: 0 })
                {
                    _worktreePatchPath = null;
                    _worktreePatchSha256 = null;
                }
            }
            _lastResult = result;
            _lastCardContent = cardContent;
            _toolCalls = Math.Max(_toolCalls, result.ToolCalls);
            _settledElapsedMs = result.DurationMs ?? (long)Stopwatch.GetElapsedTime(_turnStartedTimestamp).TotalMilliseconds;
            _lastAt = DateTimeOffset.UtcNow;
            _lastDetail = result.Error ?? Description ?? _lastDetail;
            _state = result.Stopped
                ? SubagentThreadState.Stopped
                : !result.Success
                    ? SubagentThreadState.Failed
                    : result.Truncated
                        ? SubagentThreadState.Truncated
                        : SubagentThreadState.Completed;
            _activeCts = null;
            _activeTask = null;
        }
    }

    public void CaptureInterruptedHistory(
        IReadOnlyList<PureAgentMessage>? history,
        SubagentThreadConfig? config,
        string? baseHead,
        IReadOnlyList<SubagentToolTrace>? trace = null)
    {
        lock (_gate)
        {
            if (config is not null)
            {
                _config = config;
                DisplayName = string.IsNullOrWhiteSpace(config.DisplayName) ? config.BaseAgentName : config.DisplayName;
                Workspace = config.Workspace;
            }
            if (history is { Count: > 0 }) _history = history;
            if (!string.IsNullOrWhiteSpace(baseHead) && string.IsNullOrWhiteSpace(_worktreeBaseHead))
                _worktreeBaseHead = baseHead;
            if (trace is { Count: > 0 })
            {
                _interruptedTrace = trace;
                _toolCalls = Math.Max(_toolCalls, trace.Count);
            }
            _lastAt = DateTimeOffset.UtcNow;
        }
    }

    public void CaptureInterruptedWorktreePatch(string? baseHead, string patchPath, string patchSha256)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(baseHead)) _worktreeBaseHead = baseHead;
            _worktreePatchPath = patchPath;
            _worktreePatchSha256 = patchSha256;
            _lastAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>同步或父回合取消后落定为 Stopped 状态，保留已抢救的上下文和工具轨迹供后续恢复。</summary>
    public void MarkInterrupted(string? detail = null)
    {
        lock (_gate)
        {
            _state = SubagentThreadState.Stopped;
            _stopRequested = true;
            _steerQueue.Clear();
            _activeCts = null;
            _activeTask = null;
            _settledElapsedMs = (long)Stopwatch.GetElapsedTime(_turnStartedTimestamp).TotalMilliseconds;
            _lastAt = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(detail)) _lastDetail = detail;
            else if (string.IsNullOrWhiteSpace(_lastDetail)) _lastDetail = Description ?? "已中断";
        }
    }

    public IReadOnlyList<SubagentToolTrace>? ReadInterruptedTrace()
    {
        lock (_gate) return _interruptedTrace;
    }

    public Task<SubagentResult>? EnterWaiter()
    {
        lock (_gate)
        {
            if (_state != SubagentThreadState.Running || _activeTask is null)
                return null;
            _activeWaiters++;
            return _activeTask;
        }
    }

    public void ExitWaiter()
    {
        lock (_gate)
        {
            if (_activeWaiters > 0) _activeWaiters--;
        }
    }

    public bool RequestStop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_state != SubagentThreadState.Running) return false;
            _stopRequested = true;
            _steerQueue.Clear();
            cts = _activeCts;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return true;
    }

    public Task<SubagentResult>? ActiveTask { get { lock (_gate) return _activeTask; } }

    public (SubagentThreadConfig? Config, IReadOnlyList<PureAgentMessage> History, string? BaseHead, string? PatchPath, string? PatchSha256) ReadResumeState()
    {
        lock (_gate) return (_config, _history, _worktreeBaseHead, _worktreePatchPath, _worktreePatchSha256);
    }

    internal PersistedSubagentThreadDto? ToPersistedDto()
    {
        lock (_gate)
        {
            // 仅持久化具有实质状态或可恢复历史的线程（保留最近终态和可续聊上下文）。
            var persistedState = _state == SubagentThreadState.Running
                ? SubagentThreadState.Stopped
                : _state;
            var elapsedMs = _state == SubagentThreadState.Running
                ? (long)Stopwatch.GetElapsedTime(_turnStartedTimestamp).TotalMilliseconds
                : _lastResult?.DurationMs ?? _settledElapsedMs;
            var sanitizedHistory = _history.Count == 0
                ? []
                : _history.Select(SanitizeMessageForDisk).ToArray();
            var cfg = _config is null
                ? null
                : new PersistedThreadConfigDto(
                    _config.BaseAgentName,
                    _config.DisplayName,
                    _config.Workspace,
                    _config.OriginalSpec,
                    _config.Preset?.Tools,
                    _config.Preset?.ExcludeTools,
                    _config.RolePrompt,
                    _config.UseFork,
                    _config.RequestToolNames,
                    _config.RequestToolDefinitions,
                    _config.ResolvedModel,
                    _config.ResolvedEffort,
                    _config.MaxTurns,
                    _config.TimeoutSeconds,
                    _config.ChildMaxDepth,
                    _config.EffectiveApproval,
                    _config.OutputSchema,
                    _config.SchemaMode);
            return new PersistedSubagentThreadDto(
                JobId,
                DisplayName,
                Workspace,
                Description,
                ParentJobId,
                persistedState,
                _turnCount,
                elapsedMs,
                _lastResult?.ToolCalls ?? _toolCalls,
                _firstAt,
                _lastAt,
                _lastDetail,
                _lastCardContent,
                _worktreeBaseHead,
                _worktreePatchPath,
                _worktreePatchSha256,
                sanitizedHistory,
                cfg);
        }
    }

    internal static SubagentThread? FromPersistedDto(PersistedSubagentThreadDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.JobId)) return null;
        var displayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? "subagent" : dto.DisplayName;
        var thread = new SubagentThread(
            dto.JobId,
            displayName,
            dto.Workspace,
            dto.Description,
            dto.ParentJobId,
            startsRunning: false,
            firstAt: dto.FirstAt == default ? DateTimeOffset.UtcNow : dto.FirstAt);
        // 重启后原进程内任务已退出，Running 一律降为 Stopped。
        thread._state = dto.State == SubagentThreadState.Running ? SubagentThreadState.Stopped : dto.State;
        thread._turnCount = Math.Max(0, dto.TurnCount);
        thread._settledElapsedMs = Math.Max(0, dto.ElapsedMs);
        thread._toolCalls = Math.Max(0, dto.ToolCalls);
        thread._lastAt = dto.LastAt == default ? thread._firstAt : dto.LastAt;
        thread._lastDetail = dto.LastDetail ?? dto.Description;
        thread._lastCardContent = dto.LastCardContent;
        thread._worktreeBaseHead = dto.WorktreeBaseHead;
        thread._worktreePatchPath = dto.WorktreePatchPath;
        thread._worktreePatchSha256 = dto.WorktreePatchSha256;
        thread._history = dto.History is { Length: > 0 } ? dto.History : [];
        if (dto.Config is { } c)
        {
            AgentDefinition? restoredPreset = c.PresetTools is not null || c.PresetExcludeTools is not null
                ? new AgentDefinition(
                    c.BaseAgentName,
                    dto.Description ?? "",
                    c.PresetTools ?? [],
                    c.RolePrompt,
                    Workspace: c.Workspace)
                {
                    ExcludeTools = c.PresetExcludeTools ?? [],
                }
                : null;
            thread._config = new SubagentThreadConfig(
                c.BaseAgentName,
                c.DisplayName,
                c.Workspace,
                c.OriginalSpec,
                restoredPreset,
                c.RolePrompt,
                c.UseFork,
                c.RequestToolNames ?? [],
                c.RequestToolDefinitions ?? [],
                c.ResolvedModel,
                c.ResolvedEffort,
                c.MaxTurns,
                c.TimeoutSeconds,
                c.ChildMaxDepth,
                c.EffectiveApproval,
                c.OutputSchema,
                c.SchemaMode,
                Grant: null);
        }
        return thread;
    }

    private static PureAgentMessage SanitizeMessageForDisk(PureAgentMessage msg)
    {
        if (msg.Images is not { Count: > 0 }) return msg;
        var slim = new List<PureImageAttachment>(msg.Images.Count);
        foreach (var img in msg.Images)
        {
            if (!string.IsNullOrWhiteSpace(img.FilePath))
                slim.Add(img with { Base64Data = "" });
            else if (img.Base64Data.Length <= 256 * 1024)
                slim.Add(img);
        }
        return msg with { Images = slim.Count > 0 ? slim : null };
    }
}

internal enum SendDispatchMode
{
    Steered,
    StartedFollowUp,
    NotResumable,
}

internal sealed record SubagentThreadSnapshot(
    string JobId,
    string DisplayName,
    SubagentWorkspace Workspace,
    SubagentThreadState State,
    int TurnCount,
    long ElapsedMs,
    string? Description,
    string? ParentJobId,
    SubagentResult? LastResult,
    string? LastCardContent,
    int PendingSteers,
    bool Resumable,
    int ToolCalls = 0,
    string? LastDetail = null,
    DateTimeOffset? FirstAt = null,
    DateTimeOffset? LastAt = null,
    bool CanStop = false)
{
    public string WireState => State switch
    {
        SubagentThreadState.Running => "running",
        SubagentThreadState.Completed => "completed",
        SubagentThreadState.Failed => "failed",
        SubagentThreadState.Truncated => "incomplete",
        SubagentThreadState.Stopped => "stopped",
        _ => "unknown",
    };
}

internal sealed record PersistedSubagentStoreDto(
    int Version,
    PersistedSubagentThreadDto[] Threads);

internal sealed record PersistedSubagentThreadDto(
    string JobId,
    string DisplayName,
    SubagentWorkspace Workspace,
    string? Description,
    string? ParentJobId,
    SubagentThreadState State,
    int TurnCount,
    long ElapsedMs,
    int ToolCalls,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt,
    string? LastDetail,
    string? LastCardContent,
    string? WorktreeBaseHead,
    string? WorktreePatchPath,
    string? WorktreePatchSha256,
    PureAgentMessage[] History,
    PersistedThreadConfigDto? Config);

internal sealed record PersistedThreadConfigDto(
    string BaseAgentName,
    string DisplayName,
    SubagentWorkspace Workspace,
    SubagentTaskSpec OriginalSpec,
    IReadOnlyList<string>? PresetTools,
    IReadOnlyList<string>? PresetExcludeTools,
    string RolePrompt,
    bool UseFork,
    IReadOnlyList<string> RequestToolNames,
    IReadOnlyList<PureToolDefinition> RequestToolDefinitions,
    string? ResolvedModel,
    string? ResolvedEffort,
    int? MaxTurns,
    int? TimeoutSeconds,
    int? ChildMaxDepth,
    ApprovalLevel EffectiveApproval,
    string? OutputSchema,
    SubagentSchemaMode SchemaMode);

/// <summary>
/// 会话级子代理线程表：
/// - 保留最多 64 条空闲线程支持中断恢复与多轮追问；运行中线程永不淘汰；
/// - 绑定持久文件路径（&lt;session.jsonl&gt;.subagents.json）时自动原子落盘并在重开会话时恢复。
/// </summary>
internal sealed class SubagentThreadStore
{
    private const int PersistenceVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _gate = new();
    private readonly Lock _persistGate = new();
    private readonly string? _persistPath;
    private readonly Func<int> _maxIdleProvider;
    private readonly Dictionary<string, SubagentThread> _threads = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, LinkedListNode<string>> _nodes = new(StringComparer.Ordinal);

    public SubagentThreadStore(string? persistPath = null, Func<int>? maxIdleProvider = null)
    {
        _persistPath = string.IsNullOrWhiteSpace(persistPath) ? null : persistPath;
        _maxIdleProvider = maxIdleProvider ?? (static () => SubagentPolicy.DefaultMaxRetainedJobs);
        if (_persistPath is not null)
            LoadFromDisk(_persistPath);
    }

    public SubagentThread Register(SubagentThread thread)
    {
        lock (_gate)
        {
            if (_nodes.Remove(thread.JobId, out var existing))
                _order.Remove(existing);
            _threads[thread.JobId] = thread;
            _nodes[thread.JobId] = _order.AddLast(thread.JobId);
            EvictIdleLocked();
            return thread;
        }
    }

    public SubagentThread GetOrCreateSync(SubagentResult result, string cardContent)
    {
        var jobId = result.JobId!;
        SubagentThread thread;
        lock (_gate)
        {
            if (!_threads.TryGetValue(jobId, out thread!))
            {
                thread = new SubagentThread(
                    jobId,
                    string.IsNullOrWhiteSpace(result.DisplayName) ? result.AgentName : result.DisplayName,
                    result.Workspace,
                    result.Description,
                    result.ParentJobId,
                    startsRunning: false);
                _threads[jobId] = thread;
            }
            if (_nodes.Remove(jobId, out var existing))
                _order.Remove(existing);
            _nodes[jobId] = _order.AddLast(jobId);
        }
        thread.RecordSyncResult(result, cardContent);
        lock (_gate) EvictIdleLocked();
        Save();
        return thread;
    }

    public void Touch(string jobId)
    {
        lock (_gate)
        {
            if (_nodes.Remove(jobId, out var existing))
            {
                _order.Remove(existing);
                _nodes[jobId] = _order.AddLast(jobId);
            }
            EvictIdleLocked();
        }
    }

    /// <summary>严格作用域隔离：根会话可访问全部线程用于查/停；嵌套子代理仅可访问自己派生的子线程。</summary>
    public SubagentThread? FindAccessible(string jobId, string? callerParentJobId, bool exactOwnerOnly = false)
    {
        lock (_gate)
        {
            if (!_threads.TryGetValue(jobId, out var thread)) return null;
            if (exactOwnerOnly)
                return string.Equals(thread.ParentJobId, callerParentJobId, StringComparison.Ordinal) ? thread : null;
            return callerParentJobId is null || string.Equals(thread.ParentJobId, callerParentJobId, StringComparison.Ordinal)
                ? thread
                : null;
        }
    }

    public SubagentWorkspace? ResolveWorkspace(string jobId)
    {
        lock (_gate) return _threads.TryGetValue(jobId, out var thread) ? thread.Workspace : null;
    }

    public IReadOnlyList<SubagentThread> ListAccessible(string? callerParentJobId, bool runningOnly = false)
    {
        lock (_gate)
        {
            var list = new List<SubagentThread>(_threads.Count);
            foreach (var id in _order)
            {
                if (!_threads.TryGetValue(id, out var thread)) continue;
                if (callerParentJobId is not null && !string.Equals(thread.ParentJobId, callerParentJobId, StringComparison.Ordinal))
                    continue;
                if (runningOnly && !thread.IsRunning) continue;
                list.Add(thread);
            }
            return list;
        }
    }

    public IReadOnlyList<NativeSubagentJobSnapshot> ListJobSnapshots(string? callerParentJobId = null) =>
        ListAccessible(callerParentJobId).Select(t => t.ToJobSnapshot()).ToArray();

    public int CancelAll(string? callerParentJobId = null)
    {
        SubagentThread[] targets;
        lock (_gate)
        {
            targets = _threads.Values
                .Where(t => callerParentJobId is null || string.Equals(t.ParentJobId, callerParentJobId, StringComparison.Ordinal))
                .ToArray();
        }
        var stopped = 0;
        foreach (var thread in targets)
        {
            if (thread.RequestStop()) stopped++;
        }
        return stopped;
    }

    /// <summary>将当前线程表原子持久化到会话旁路文件（仅在绑定 persistPath 且至少有 1 条线程时落盘）。</summary>
    public void Save()
    {
        if (_persistPath is null) return;
        PersistedSubagentThreadDto[] payload;
        lock (_gate)
        {
            if (_order.Count == 0) return;
            var list = new List<PersistedSubagentThreadDto>(_order.Count);
            foreach (var id in _order)
            {
                if (_threads.TryGetValue(id, out var thread) && thread.ToPersistedDto() is { } dto)
                    list.Add(dto);
            }
            if (list.Count == 0) return;
            payload = list.ToArray();
        }

        lock (_persistGate)
        {
            string? tempPath = null;
            try
            {
                var dir = Path.GetDirectoryName(_persistPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(new PersistedSubagentStoreDto(PersistenceVersion, payload), JsonOptions);
                tempPath = _persistPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
                File.WriteAllText(tempPath, json, System.Text.Encoding.UTF8);
                File.Move(tempPath, _persistPath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Persist subagent threads failed: {0}", ex.Message);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    private void LoadFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path, System.Text.Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<PersistedSubagentStoreDto>(json, JsonOptions);
            if (doc?.Threads is not { Length: > 0 }) return;
            lock (_gate)
            {
                foreach (var dto in doc.Threads)
                {
                    var thread = SubagentThread.FromPersistedDto(dto);
                    if (thread is null) continue;
                    if (_nodes.Remove(thread.JobId, out var existing))
                        _order.Remove(existing);
                    _threads[thread.JobId] = thread;
                    _nodes[thread.JobId] = _order.AddLast(thread.JobId);
                }
                EvictIdleLocked();
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Load subagent threads failed: {0}", ex.Message);
        }
    }

    private void EvictIdleLocked()
    {
        var maxIdle = Math.Clamp(_maxIdleProvider(), SubagentPolicy.MinMaxRetainedJobs, SubagentPolicy.MaxMaxRetainedJobs);
        var idleCount = _threads.Values.Count(t => !t.IsRunning);
        if (idleCount <= maxIdle) return;
        var node = _order.First;
        while (node is not null && idleCount > maxIdle)
        {
            var next = node.Next;
            if (_threads.TryGetValue(node.Value, out var candidate) && !candidate.IsRunning)
            {
                _threads.Remove(node.Value);
                _nodes.Remove(node.Value);
                _order.Remove(node);
                idleCount--;
            }
            node = next;
        }
    }
}
