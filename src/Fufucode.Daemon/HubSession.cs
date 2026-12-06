using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.App.Streaming;
using Fufucode.Core;
using Fufucode.Core.Approvals;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

/// <summary>收帧的一端。投递必须不阻塞：返回 false 表示对端跟不上，由宿主断开它，让它带序号重订阅。</summary>
internal interface IFrameSink
{
    bool TryDeliver(byte[] message);

    void Lagged();
}

/// <summary>
/// 一个会话在宿主里的唯一事实拥有者：持有 <see cref="PersistentSession"/>，把会话事件编成带序号的帧，
/// 按序投给全部订阅者，并保留最近 <see cref="RingCapacity"/> 帧供断线补发。
/// 快照所需的状态（时间线、队列、待批项、最近一次状态）都在本锁内维护，与帧序号严格一致。
/// </summary>
internal sealed class HubSession : IAsyncDisposable
{
    internal const int RingCapacity = 4096;

    private sealed record Buffered(long Seq, byte[] Message);

    private readonly Lock _gate = new();
    private readonly Queue<Buffered> _ring = new();
    private readonly List<IFrameSink> _subscribers = [];
    private readonly MessageRebuilder _timeline = new();
    private readonly Dictionary<string, HostApproval> _approvals = new(StringComparer.Ordinal);
    private readonly SharedApprovalGate? _approvalGate;
    private readonly Action<HubSession> _maybeIdle;
    private SessionEvent.QueueChanged? _queue;
    private HostSessionStatus _status;
    private long _seq;
    private int _pins;
    private bool _closed;

    public HubSession(PersistentSession session, Action<HubSession> maybeIdle)
    {
        Session = session;
        _maybeIdle = maybeIdle;
        Info = new(session.Session.Id, session.Project.Id, session.Project.Path, SessionTitles.Display(session.Session),
            BackendCapabilities.StorageId(session.Session.Backend));
        foreach (var message in MessageBlockMapper.MapTranscript(session.History.CurrentBranchMessages, session.Chat.CurrentModel))
            _timeline.RestoreMessage(message);
        _timeline.Flush();
        _queue = (session.Chat as IQueuedChatSession)?.PendingQueue;
        _status = ReadStatus();
        session.Chat.Event += OnEvent;
        if (session.Chat is IExtensionUiSession ui)
        {
            _approvalGate = SharedApprovalRegistry.For(ui);
            _approvalGate.Requested += OnApprovalRequested;
            _approvalGate.Decided += OnApprovalDecided;
            foreach (var pending in _approvalGate.Pending) _approvals[pending.ApprovalId] = Map(pending);
        }
    }

    public PersistentSession Session { get; }

    public HostSessionInfo Info { get; }

    /// <summary>本次装载的标识；卸载后重新装载会换一个，旧序号随之作废。</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public int SubscriberCount { get { lock (_gate) return _subscribers.Count; } }

    public HostSessionStatus Status { get { lock (_gate) return _status; } }

    /// <summary>在跑、有排队或有待批项时不卸载。</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
                return _pins > 0 || _status.Activity != SessionActivity.Idle || _status.QueuedCount > 0 || _approvals.Count > 0;
        }
    }

    /// <summary>
    /// 订阅：<paramref name="epoch"/> 与本次装载一致且 <paramref name="since"/> 之后的帧仍在缓冲里就补发，否则给快照。
    /// <paramref name="respond"/> 在锁内调用，保证应答先于补发帧与实时帧进入对端队列。
    /// </summary>
    public void Subscribe(IFrameSink sink, string? epoch, long since, Func<HostSubscribeResult, bool> respond)
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            var replay = new List<byte[]>();
            HostSubscribeResult result;
            if (epoch == Epoch && since >= 0 && since <= _seq &&
                (since == _seq || _ring.TryPeek(out var oldest) && oldest.Seq <= since + 1))
            {
                foreach (var item in _ring)
                    if (item.Seq > since) replay.Add(item.Message);
                result = new(Epoch, _seq, null, replay.Count);
            }
            else result = new(Epoch, _seq, SnapshotLocked(), 0);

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
    }

    public void Unsubscribe(IFrameSink sink)
    {
        bool last;
        lock (_gate) last = _subscribers.Remove(sink) && _subscribers.Count == 0;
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
        return new Unpin(this);
    }

    private sealed class Unpin(HubSession owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (owner._gate) owner._pins--;
            owner._maybeIdle(owner);
        }
    }

    /// <summary>
    /// 不接受取消令牌：会话把发送时的令牌接进整轮回合，用连接的令牌会让发送端一断开就打断回合。
    /// 回合只随显式停止或宿主退出结束。
    /// </summary>
    public async Task SendAsync(string client, HostSendArgs args, DesktopMetadataStore metadata)
    {
        var cancellationToken = CancellationToken.None;
        var images = args.Images ?? [];
        if (string.IsNullOrWhiteSpace(args.Text) && images.Count == 0) throw new ArgumentException("消息不能为空。");
        var chat = Session.Chat;
        SessionPresence.MarkEstablished(metadata, Info.Id);
        if (images.Count > 0)
        {
            if (chat is not IChatAttachments attachments || !attachments.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (args.Steer && chat is NativeCSharpChatSession nativeSteer)
                await nativeSteer.SteerWithImagesAsync(args.Text, images, cancellationToken).ConfigureAwait(false);
            else
                await attachments.SendWithImagesAsync(args.Text, images, cancellationToken).ConfigureAwait(false);
        }
        else if (args.Steer && chat is NativeCSharpChatSession native)
            await native.SteerAsync(args.Text, cancellationToken).ConfigureAwait(false);
        else if ((args.Steer || args.FollowUp) && Session.Coordinator is ChatSessionCoordinator coordinator)
            await coordinator.SendPromptAsync(args.Text, args.Steer ? PromptDelivery.Steer : PromptDelivery.FollowUp,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        else
            await chat.SendAsync(args.Text, cancellationToken).ConfigureAwait(false);
        Publish(HostProtocol.Frames.Sent, HostProtocol.ToElement(new HostSent(client, args.Text, args.Steer, args.FollowUp, images.Count)));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Session.Chat.StopAsync(cancellationToken);

    public async Task<HostApprovalClosed> ApproveAsync(string client, string approvalId, string decision,
        CancellationToken cancellationToken)
    {
        var gate = _approvalGate ?? throw new InvalidOperationException("该会话没有审批入口。");
        var resolution = decision switch
        {
            "approve" => await gate.DecideAsync(approvalId, true, client, cancellationToken).ConfigureAwait(false),
            "deny" => await gate.DecideAsync(approvalId, false, client, cancellationToken).ConfigureAwait(false),
            "approve-session" => await gate.DecideForSessionAsync(approvalId, client, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException("决定必须是 approve / approve-session / deny。"),
        };
        return Map(resolution);
    }

    private void OnEvent(object? sender, SessionEvent e)
    {
        var boundary = e is SessionEvent.ActivityChanged or SessionEvent.ConnectionChanged or SessionEvent.TurnSettled
            or SessionEvent.QueueChanged or SessionEvent.QueueCleared or SessionEvent.MessageFinished;
        // 在锁外读会话属性：事件可能在会话自己的锁里引发，反过来持本锁读属性会形成锁序倒置。
        var read = boundary ? ReadStatus() : null;
        var idle = false;
        lock (_gate)
        {
            if (_closed) return;
            _timeline.Apply(e);
            if (e is SessionEvent.QueueChanged queue) _queue = queue;
            if (e is SessionEvent.TurnSettled) _timeline.Flush();
            Emit(HostProtocol.Frames.Event, HostProtocol.ToElement<SessionEvent>(e));
            if (read is not null && Merge(read, e) is var status && status != _status)
            {
                _status = status;
                Emit(HostProtocol.Frames.Status, HostProtocol.ToElement(status));
                idle = status.Activity == SessionActivity.Idle;
            }
        }
        if (idle) _maybeIdle(this);
    }

    private void OnApprovalRequested(SharedApprovalRequest request)
    {
        var approval = Map(request);
        lock (_gate)
        {
            if (_closed) return;
            _approvals[approval.ApprovalId] = approval;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(approval));
        }
    }

    private void OnApprovalDecided(SharedApprovalResolution resolution)
    {
        lock (_gate)
        {
            if (_closed || !_approvals.Remove(resolution.ApprovalId)) return;
            Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(Map(resolution)));
        }
        _maybeIdle(this);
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
        while (_ring.Count > RingCapacity) _ring.Dequeue();
        for (var i = _subscribers.Count - 1; i >= 0; i--)
        {
            if (_subscribers[i].TryDeliver(message)) continue;
            var lagging = _subscribers[i];
            _subscribers.RemoveAt(i);
            lagging.Lagged();
        }
    }

    private HostSnapshot SnapshotLocked() =>
        new(Info, Epoch, _seq, _status, _timeline.Timeline.ToArray(), _queue, _approvals.Values.ToArray());

    /// <summary>
    /// 持锁调用。活动、连接、终态与队列长度以事件为准：会话在派发终态事件时仍持有回合，
    /// 属性要到事件之后才翻回 Idle（见 NativeCSharpChatSession 回合收尾），按属性取会永远停在 Running。
    /// </summary>
    private HostSessionStatus Merge(HostSessionStatus read, SessionEvent e)
    {
        var activity = e is SessionEvent.ActivityChanged changed ? changed.Activity : _status.Activity;
        var queued = e switch
        {
            SessionEvent.QueueChanged queue => queue.QueuedCount,
            SessionEvent.QueueCleared => 0,
            _ => _status.QueuedCount,
        };
        return read with
        {
            Activity = activity,
            Connection = e is SessionEvent.ConnectionChanged connection ? connection.Connection : _status.Connection,
            LastOutcome = e is SessionEvent.TurnSettled settled ? settled.Outcome : _status.LastOutcome,
            QueuedCount = queued,
            CanStop = activity != SessionActivity.Idle || queued > 0,
        };
    }

    private HostSessionStatus ReadStatus()
    {
        var chat = Session.Chat;
        return new(chat.Connection, chat.Activity, chat.LastOutcome, chat.CurrentModel, chat.CanSend, chat.CanStop, chat.QueuedCount);
    }

    private static HostApproval Map(SharedApprovalRequest request) =>
        new(request.ApprovalId, request.ToolCallId, request.ToolName, request.ArgsJson, request.Summary, request.AllowSession);

    private static HostApprovalClosed Map(SharedApprovalResolution resolution) =>
        new(resolution.ApprovalId, resolution.Approved, resolution.Accepted, resolution.Source, resolution.Message);

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closed) return;
            Emit(HostProtocol.Frames.Closed, HostProtocol.ToElement(new { }));
            _closed = true;
            _subscribers.Clear();
        }
        Session.Chat.Event -= OnEvent;
        if (_approvalGate is not null)
        {
            _approvalGate.Requested -= OnApprovalRequested;
            _approvalGate.Decided -= OnApprovalDecided;
        }
        await Session.DisposeAsync().ConfigureAwait(false);
    }
}
