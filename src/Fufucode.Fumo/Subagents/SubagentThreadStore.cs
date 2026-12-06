using System.Diagnostics;

namespace Fufucode.Core.Backend;

internal enum SubagentThreadState
{
    Running,
    Completed,
    Failed,
    Truncated,
    Stopped,
}

/// <summary>子代理线程在首轮解析完成后的不可变执行配置（供后续 send 多轮追问复用，不放宽权限）。</summary>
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
/// 单个子代理的可续聊/后台异步线程句柄：
/// - 同步与后台子代理都会保留轻量对话历史，支持 action="send" 多轮追问与运行中插队纠偏；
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
        bool startsRunning)
    {
        JobId = jobId;
        DisplayName = displayName;
        Workspace = workspace;
        Description = description;
        ParentJobId = parentJobId;
        _state = startsRunning ? SubagentThreadState.Running : SubagentThreadState.Completed;
        _turnCount = startsRunning ? 1 : 0;
        _turnStartedTimestamp = Stopwatch.GetTimestamp();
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
                : _lastResult?.DurationMs ?? (long)Stopwatch.GetElapsedTime(_createdTimestamp).TotalMilliseconds;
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
                _config is not null && _history.Count > 0);
        }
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
            return true;
        }
    }

    /// <summary>尝试开始新一轮追问；若当前正在运行，则原子入队到 SteerQueue 并返回 true（已插队纠偏）。</summary>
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

    public void CaptureInterruptedHistory(IReadOnlyList<PureAgentMessage>? history, SubagentThreadConfig? config, string? baseHead)
    {
        lock (_gate)
        {
            if (config is not null && _config is null) _config = config;
            if (history is { Count: > 0 }) _history = history;
            if (!string.IsNullOrWhiteSpace(baseHead) && string.IsNullOrWhiteSpace(_worktreeBaseHead))
                _worktreeBaseHead = baseHead;
        }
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
    bool Resumable)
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

/// <summary>会话级子代理线程表：保留最多 64 条空闲线程支持多轮追问；运行中线程永不淘汰。</summary>
internal sealed class SubagentThreadStore
{
    private const int MaxIdleThreads = 64;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SubagentThread> _threads = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, LinkedListNode<string>> _nodes = new(StringComparer.Ordinal);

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

    private void EvictIdleLocked()
    {
        var idleCount = _threads.Values.Count(t => !t.IsRunning);
        if (idleCount <= MaxIdleThreads) return;
        var node = _order.First;
        while (node is not null && idleCount > MaxIdleThreads)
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
