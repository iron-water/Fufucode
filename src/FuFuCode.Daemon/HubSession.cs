using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Streaming;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>收帧的一端。投递必须不阻塞：返回 false 表示对端跟不上，由宿主断开它，让它带序号重订阅。</summary>
internal interface IFrameSink
{
    /// <summary>hello 里报的客户端名；审批与交互按它路由。</summary>
    string Client { get; }

    bool TryDeliver(byte[] message);

    void Lagged();
}

/// <summary>
/// 一个会话在宿主里的唯一事实拥有者：持有 <see cref="PersistentSession"/>，把会话事件编成带序号的帧，
/// 按序投给全部订阅者，并保留最近 <see cref="RingCapacity"/> 帧供断线补发。
/// 快照所需的状态（时间线、会话状态、待批项、待答交互）都在本锁内维护，与帧序号严格一致。
/// 会话策略（发送规则、模型切换、工作台操作、审批路由）分在同名分部文件里。
/// </summary>
internal sealed partial class HubSession : IAsyncDisposable
{
    internal const int RingCapacity = 4096;

    /// <summary>按主机可用内存自适应的断线补发环字节上限；防止含大图/大工具输出帧长期滞留。</summary>
    internal static long ComputeMaxRingBytes(long totalAvailableMemoryBytes)
    {
        const long MiB = 1024L * 1024;
        const long GiB = 1024L * 1024 * 1024;
        return totalAvailableMemoryBytes switch
        {
            <= 0 => 16 * MiB,
            <= 8 * GiB => 4 * MiB,
            <= 16 * GiB => 8 * MiB,
            <= 32 * GiB => 16 * MiB,
            _ => 32 * MiB,
        };
    }

    private sealed record Buffered(long Seq, byte[] Message);

    private readonly Lock _gate = new();
    private readonly Queue<Buffered> _ring = new();
    private long _ringBytes;
    private long _maxRingBytes = ComputeMaxRingBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
    internal long MaxRingBytes
    {
        get { lock (_gate) return _maxRingBytes; }
        set { lock (_gate) _maxRingBytes = Math.Max(1024, value); }
    }
    internal (int Count, long Bytes) RingStatsForTesting
    {
        get { lock (_gate) return (_ring.Count, _ringBytes); }
    }
    private readonly List<IFrameSink> _subscribers = [];
    private readonly MessageRebuilder _timeline = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HostServices _services;
    private readonly Action<HubSession> _maybeIdle;
    private readonly bool _previousRunInterrupted;
    private HostSessionState _state;
    private byte[] _stateBytes;
    private long _seq;
    private int _pins;
    private bool _closed;

    // 活动、连接、终态与队列以事件为准：会话派发终态事件时仍持有回合，属性要到事件之后才翻回 Idle。
    private SessionActivity _activity;
    private SessionConnection _connection;
    private SessionOutcome? _lastOutcome;
    private IReadOnlyList<HostQueueItem> _queue;

    // 已接受、但会话还没宣布开工的发送；终态事件后要等会话真正回到空闲才清除，否则紧随其后的发送会变成后续消息。
    private bool _workerPending;
    private long _turnRevision;
    private Task _settling = Task.CompletedTask;
    private int _maintenance;

    public HubSession(PersistentSession session, HostServices services, Action<HubSession> maybeIdle)
    {
        Session = session;
        _services = services;
        _maybeIdle = maybeIdle;
        Info = Describe(session);
        foreach (var message in MessageBlockMapper.MapTranscript(session.History.CurrentBranchMessages, session.Chat.CurrentModel))
            _timeline.RestoreMessage(message);
        _timeline.Flush();
        var chat = session.Chat;
        _activity = chat.Activity;
        _connection = chat.Connection;
        _lastOutcome = chat.LastOutcome;
        _queue = QueueItems((chat as IQueuedChatSession)?.PendingQueue);
        _previousRunInterrupted = session.Coordinator.Snapshot.LastResult == TaskResult.Interrupted;
        if (chat is NativeCSharpChatSession native) AttachImageHooks(native);
        _state = Compose(ReadProps());
        _stateBytes = HostProtocol.Serialize(_state);
        chat.Event += OnEvent;
        if (chat is IExecutionModeSession modes) modes.ExecutionModeChanged += OnModeChanged;
        if (chat is NativeCSharpChatSession observed) observed.BackgroundCommandsChanged += OnBackgroundCommandsChanged;
        AttachInteraction();
        _services.Bridges.Attach(Info.Id, this);
    }

    public PersistentSession Session { get; }

    public HostSessionInfo Info { get; private set; }

    /// <summary>本次装载的标识；卸载后重新装载会换一个，旧序号随之作废。</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public int SubscriberCount { get { lock (_gate) return _subscribers.Count; } }

    public HostSessionState State { get { lock (_gate) return _state; } }

    /// <summary>在跑、有排队、有待批或待答、或被命令钉住时不卸载。</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
                return _pins > 0 || _state.Busy || _approvals.Count > 0 || _dialogs.Count > 0;
        }
    }

    internal static HostSessionInfo Describe(PersistentSession session) =>
        new(session.Session.Id, session.Project.Id, session.Project.Path, SessionTitles.Display(session.Session),
            BackendCapabilities.StorageId(session.Session.Backend), session.Session.ParentSessionId);

    /// <summary>
    /// 订阅：<paramref name="epoch"/> 与本次装载一致且 <paramref name="since"/> 之后的帧仍在缓冲里就补发，否则给快照。
    /// <paramref name="respond"/> 在锁内调用，保证应答先于补发帧与实时帧进入对端队列。
    /// </summary>
    public async Task SubscribeAsync(IFrameSink sink, string? epoch, long since, Func<HostSubscribeResult, bool> respond,
        CancellationToken cancellationToken)
    {
        // 历史在锁外读：会话可能在自己的锁里引发事件，反过来持本锁读历史会锁序倒置。
        // 读完后若序号已变就重读，保证快照里的历史与 Seq 对应同一时刻。
        HostHistory? history = null;
        long historySeq = -1;
        while (true)
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                var resumable = epoch == Epoch && since >= 0 && since <= _seq &&
                                (since == _seq || _ring.TryPeek(out var oldest) && oldest.Seq <= since + 1);
                if (resumable || history is not null && historySeq == _seq)
                {
                    SubscribeLocked(sink, resumable, since, history, respond);
                    return;
                }
                historySeq = _seq;
            }
            history = await ReadHistoryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void SubscribeLocked(IFrameSink sink, bool resumable, long since, HostHistory? history,
        Func<HostSubscribeResult, bool> respond)
    {
        var replay = new List<byte[]>();
        HostSubscribeResult result;
        if (resumable)
        {
            foreach (var item in _ring)
                if (item.Seq > since) replay.Add(item.Message);
            result = new(Epoch, _seq, null, replay.Count);
        }
        else
        {
            result = new(Epoch, _seq, new HostSnapshot(Info, Epoch, _seq, _state, _timeline.Timeline.ToArray(), history!,
                _approvals.Values.ToArray(), _dialogs.Values.Select(d => d.Dialog).ToArray()), 0);
        }

        _subscribers.Remove(sink);
        if (!respond(result))
        {
            sink.Lagged();
            return;
        }
        foreach (var message in replay)
        {
            if (sink.TryDeliver(message)) continue;
            sink.Lagged();
            return;
        }
        _subscribers.Add(sink);
    }

    public void Unsubscribe(IFrameSink sink)
    {
        bool last;
        lock (_gate)
        {
            if (!_subscribers.Remove(sink)) return;
            last = _subscribers.Count == 0;
            RetargetLocked();
        }
        if (last) _maybeIdle(this);
    }

    /// <summary>命令执行期间钉住会话，防止被闲置卸载。</summary>
    public IDisposable Pin()
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            _pins++;
        }
        return new Release(() =>
        {
            lock (_gate) _pins--;
            _maybeIdle(this);
        });
    }

    private sealed class Release(Action action) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) action();
        }
    }

    private void OnEvent(object? sender, SessionEvent e)
    {
        var delta = e is SessionEvent.TextAppended or SessionEvent.ThinkingAppended or SessionEvent.ToolCallAppended;
        // 在锁外读会话属性：事件可能在会话自己的锁里引发，反过来持本锁读属性会形成锁序倒置。
        var props = delta ? null : ReadProps(e is SessionEvent.MessageFinished or SessionEvent.TurnSettled);
        var settle = false;
        lock (_gate)
        {
            if (_closed) return;
            _timeline.Apply(e);
            switch (e)
            {
                case SessionEvent.ActivityChanged changed:
                    _activity = changed.Activity;
                    if (changed.Activity == SessionActivity.Running) _workerPending = true;
                    break;
                case SessionEvent.ConnectionChanged connection:
                    _connection = connection.Connection;
                    break;
                case SessionEvent.QueueChanged queue:
                    _queue = QueueItems(queue);
                    if (queue.QueuedCount > 0) _workerPending = true;
                    break;
                case SessionEvent.QueueCleared:
                    _queue = [];
                    break;
                case SessionEvent.MessageFinished { FinalMessage.Role: MessageRole.User } user:
                    TrackTurnOwnerLocked(user.FinalMessage);
                    break;
                case SessionEvent.TurnSettled settled:
                    _lastOutcome = settled.Outcome;
                    _timeline.Flush();
                    CloseDialogsLocked();
                    settle = _queue.Count == 0;
                    break;
            }
            Emit(HostProtocol.Frames.Event, HostProtocol.ToElement<SessionEvent>(e));
            if (props is not null) PublishStateLocked(props);
            if (settle) _settling = SettleAsync();
        }
    }

    /// <summary>终态事件在会话工作线程里派发；等它真正放手再宣布空闲。</summary>
    private async Task SettleAsync()
    {
        await Task.Yield();
        while (Session.Chat.Activity != SessionActivity.Idle && !_lifetime.IsCancellationRequested)
            await Task.Delay(1).ConfigureAwait(false);
        var props = ReadProps(recountUsage: true);
        bool idle;
        lock (_gate)
        {
            if (_closed) return;
            if (Session.Chat.Activity == SessionActivity.Idle) _activity = SessionActivity.Idle;
            if (_queue.Count == 0 && _activity == SessionActivity.Idle) _workerPending = false;
            PublishStateLocked(props);
            idle = !_state.Busy;
        }
        if (idle)
        {
            ReleaseTurnSlot();
            _maybeIdle(this);
        }
    }

    internal void EmitNotice(string kind, string text) =>
        Publish(HostProtocol.Frames.Notice, HostProtocol.ToElement(new HostNotice(kind, text)));

    private IDisposable? _turnSlot;

    private void ReplaceTurnSlot(IDisposable? slot) =>
        Interlocked.Exchange(ref _turnSlot, slot)?.Dispose();

    private void ReleaseTurnSlot() => ReplaceTurnSlot(null);

    private void OnModeChanged(string mode) => RefreshState();

    private void OnBackgroundCommandsChanged(IReadOnlyList<NativeCSharpChatSession.BackgroundCommandInfo> commands, string? notice)
    {
        RefreshState();
        if (!string.IsNullOrWhiteSpace(notice))
            Publish(HostProtocol.Frames.Notice, HostProtocol.ToElement(new HostNotice("background", notice)));
    }

    /// <summary>从会话属性重算状态，变了就推。命令执行后与非事件通知后调用。</summary>
    internal void RefreshState()
    {
        var props = ReadProps();
        lock (_gate)
            if (!_closed) PublishStateLocked(props);
    }

    private sealed record Props(string? Model, bool CanSend, string? ThinkingLevel, string? ExecutionMode, string? Title,
        IReadOnlyList<string> Recoverable, string? Plan, IReadOnlyList<HostBackgroundCommand> Background,
        IReadOnlyList<NativeSubagentJobSnapshot> Subagents, UsageTotals? Usage);

    // 用量按整段历史计算；只在消息落定与回合结束时重算，流式与其他边界沿用上次结果。
    private volatile UsageTotals? _usage;

    private Props ReadProps(bool recountUsage = false)
    {
        var chat = Session.Chat;
        var native = chat as NativeCSharpChatSession;
        if (recountUsage || _usage is null)
        {
            _usage = CountUsage();
            _services.Resources.RecordSessionUsage(Info.Id, _usage);
        }
        return new(
            chat.CurrentModel,
            chat.CanSend,
            native?.ThinkingLevel,
            (chat as IExecutionModeSession)?.ExecutionMode,
            Session.Session.Name,
            Session.Coordinator.Snapshot.RecoverableQueue.ToArray(),
            native?.CurrentPlanSnippet,
            native?.BackgroundCommands.Select(c => new HostBackgroundCommand(c.Id, c.Command, c.StartedAt)).ToArray() ?? [],
            native?.ListSubagentJobs() ?? [],
            _usage);
    }

    private UsageTotals? CountUsage()
    {
        try { return Session.Coordinator.GetUsage().Session; }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { return null; }
    }

    private HostSessionState Compose(Props props)
    {
        var busy = _workerPending || _activity != SessionActivity.Idle || _queue.Count > 0 || _maintenance > 0;
        return new(_connection, _activity, _lastOutcome, busy, props.CanSend && !busy,
            _activity != SessionActivity.Idle || _queue.Count > 0 || _workerPending, props.Model, props.ThinkingLevel,
            props.ExecutionMode, props.Title, _queue, props.Recoverable, props.Plan, props.Background, props.Subagents,
            _previousRunInterrupted, ImagesAllowed(props.Model), ContextWindowFor(props.Model), props.Usage);
    }

    /// <summary>持锁调用：按序列化结果判断是否变化（记录里的列表按引用比较，不可靠）。</summary>
    private void PublishStateLocked(Props props)
    {
        var state = Compose(props);
        var bytes = HostProtocol.Serialize(state);
        if (bytes.AsSpan().SequenceEqual(_stateBytes)) return;
        _state = state;
        _stateBytes = bytes;
        Emit(HostProtocol.Frames.State, HostProtocol.ToElement(state));
    }

    private void Publish(string type, JsonElement payload)
    {
        lock (_gate)
            if (!_closed) Emit(type, payload);
    }

    /// <summary>持锁调用：编号、入缓冲、按序投给每个订阅者；投不进去的订阅者被断开。</summary>
    private void Emit(string type, JsonElement payload)
    {
        var frame = new HostFrame(Info.Id, Epoch, ++_seq, type, payload);
        var message = HostProtocol.Serialize(new HostMessage(HostMessage.FrameKind) { Frame = frame });
        _ring.Enqueue(new(frame.Seq, message));
        _ringBytes += message.Length;
        while (_ring.Count > RingCapacity || (_ringBytes > _maxRingBytes && _ring.Count > 1))
        {
            var removed = _ring.Dequeue();
            _ringBytes -= removed.Message.Length;
        }
        var dropped = false;
        for (var i = _subscribers.Count - 1; i >= 0; i--)
        {
            if (_subscribers[i].TryDeliver(message)) continue;
            var lagging = _subscribers[i];
            _subscribers.RemoveAt(i);
            lagging.Lagged();
            dropped = true;
        }
        if (dropped) RetargetLocked();
    }

    private async Task<HostHistory> ReadHistoryAsync(CancellationToken cancellationToken)
    {
        var entries = await Session.Coordinator.QueryEntriesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!entries.Success || entries.Data is not { } data)
            throw new InvalidOperationException(entries.Error ?? "会话没有返回历史。");
        var native = (Session.Chat as NativeCSharpChatSession)?.GetHistoryMessages() ?? [];
        return new(data.Clone(), native, Session.Session.FilePath);
    }

    private static IReadOnlyList<HostQueueItem> QueueItems(SessionEvent.QueueChanged? queue) =>
        queue is null
            ? []
            : queue.QueuedTexts.Select((text, i) => new HostQueueItem(text, queue.Steering is { } s && i < s.Count && s[i]))
                .ToArray();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<PureToolResult>> _pendingDelegatedTools = new(StringComparer.Ordinal);

    internal void EmitCheckpoint(string workingDirectory, string checkpointId) =>
        Publish(HostProtocol.Frames.Checkpoint, HostProtocol.ToElement(new HostCheckpointNotice(workingDirectory, checkpointId)));

    internal async Task<PureToolResult> InvokeDelegatedToolAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        var callId = string.IsNullOrWhiteSpace(call.Id) ? Guid.NewGuid().ToString("N") : call.Id;
        var tcs = new TaskCompletionSource<PureToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDelegatedTools[callId] = tcs;
        try
        {
            lock (_gate)
            {
                if (_closed) return new PureToolResult(callId, false, "会话已关闭。");
                if (_subscribers.Count == 0) return new PureToolResult(callId, false, "委派工具所属的客户端未订阅该会话。");
                Emit(HostProtocol.Frames.ToolCall, HostProtocol.ToElement(new HostToolCallRequest(callId, call.Name, call.ArgumentsJson)));
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            using var reg = linked.Token.Register(() => tcs.TrySetResult(new PureToolResult(callId, false, "委派工具调用已取消。")));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingDelegatedTools.TryRemove(callId, out _);
        }
    }

    public bool CompleteDelegatedTool(HostToolCallResultArgs args)
    {
        if (!_pendingDelegatedTools.TryRemove(args.CallId, out var tcs)) return false;
        return tcs.TrySetResult(new PureToolResult(args.CallId, args.Success, args.Output));
    }

    public async ValueTask DisposeAsync()
    {
        _services.Bridges.Detach(Info.Id, this);
        foreach (var (callId, tcs) in _pendingDelegatedTools)
        {
            if (_pendingDelegatedTools.TryRemove(callId, out _))
                tcs.TrySetResult(new PureToolResult(callId, false, "会话已关闭。"));
        }
        lock (_gate)
        {
            if (_closed) return;
            Emit(HostProtocol.Frames.Closed, HostProtocol.ToElement(new { }));
            _closed = true;
            _subscribers.Clear();
            _ring.Clear();
            _ringBytes = 0;
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        var chat = Session.Chat;
        chat.Event -= OnEvent;
        if (chat is IExecutionModeSession modes) modes.ExecutionModeChanged -= OnModeChanged;
        if (chat is NativeCSharpChatSession native) native.BackgroundCommandsChanged -= OnBackgroundCommandsChanged;
        DetachInteraction();
        ReleaseTurnSlot();
        await Session.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
