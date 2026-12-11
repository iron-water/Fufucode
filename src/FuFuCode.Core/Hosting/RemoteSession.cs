using System.Collections;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Streaming;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Hosting;

/// <summary>远端会话推给客户端的一条更新，按宿主帧序到达。</summary>
public abstract record RemoteUpdate
{
    private RemoteUpdate() { }

    public sealed record Event(SessionEvent Value) : RemoteUpdate;
    public sealed record State(HostSessionState Value) : RemoteUpdate;
    public sealed record Sent(HostSent Value) : RemoteUpdate;
    public sealed record Approval(HostApproval Value) : RemoteUpdate;
    public sealed record ApprovalClosed(HostApprovalClosed Value) : RemoteUpdate;
    public sealed record Dialog(HostDialog Value) : RemoteUpdate;
    public sealed record DialogClosed(HostDialogClosed Value) : RemoteUpdate;
    public sealed record Notice(HostNotice Value) : RemoteUpdate;
    public sealed record ToolCall(HostToolCallRequest Value) : RemoteUpdate;
    public sealed record Checkpoint(HostCheckpointNotice Value) : RemoteUpdate;

    /// <summary>
    /// 断线或宿主重新装载后序号接不上，本地状态整份换成这份快照：
    /// 之前的流式内容、待批项与交互全部作废，以快照为准。
    /// </summary>
    public sealed record Resynced(HostSnapshot Snapshot) : RemoteUpdate;

    /// <summary>与宿主的连接断了（<see cref="Connected"/> 为 false）或重新连上并补齐了（true）。</summary>
    public sealed record Connection(bool Connected, string? Reason) : RemoteUpdate;
}

public sealed record RemoteSessionOptions(AppDataLayout Layout, string ClientKind)
{
    /// <summary>工具进程使用的环境；null 取本进程当前环境（§8 第 6 条）。</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>客户端启动参数给的工作区检查点模式（auto / on / off）；null 按项目与全局设置。装载会话时随订阅带给宿主。</summary>
    public string? CheckpointsMode { get; init; }

    /// <summary>宿主可执行文件；null 按 <see cref="HostLauncher.FindExecutable"/> 查找。</summary>
    public string? HostExecutable { get; init; }

    /// <summary>连不上时是否拉起宿主。只有测试用进程内宿主时关掉。</summary>
    public bool StartHost { get; init; } = true;

    /// <summary>断线后两次重连之间的等待。</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>同进程多窗口/多标签时的实例标识；审批路由据此区分同一进程内的不同标签或窗口（§8 第 7 条）。</summary>
    public string? ClientId { get; init; }

    /// <summary>hello 里报的客户端名：端的种类加进程号（及可选实例标识），审批可精确发给发起回合的窗口或标签。</summary>
    public string ClientName => string.IsNullOrWhiteSpace(ClientId)
        ? $"{ClientKind}:{System.Environment.ProcessId}"
        : $"{ClientKind}:{System.Environment.ProcessId}:{ClientId}";

    public IReadOnlyDictionary<string, string> ResolveEnvironment()
    {
        if (Environment is { } configured) return configured;
        var current = new Dictionary<string, string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            if (entry.Key is string name && name.Length > 0) current[name] = entry.Value as string ?? "";
        return current;
    }
}

/// <summary>
/// 宿主里一个会话在客户端的代理：镜像会话状态、待批项与交互，把帧按序还原成 <see cref="RemoteUpdate"/>；
/// 断线后自动重连（必要时拉起宿主）并带 epoch / seq 重订阅，接不上就给整份快照（<see cref="RemoteUpdate.Resynced"/>）。
/// 会话只由宿主持有；客户端不打开 <see cref="PersistentSession"/>。
/// </summary>
public sealed class RemoteSession : IAsyncDisposable
{
    private readonly RemoteSessionOptions _options;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly Channel<RemoteUpdate> _updates = Channel.CreateUnbounded<RemoteUpdate>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HostApproval> _approvals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostDialog> _dialogs = new(StringComparer.Ordinal);
    private readonly List<(FumoHostClient Client, long Target, TaskCompletionSource Ready)> _frameWaiters = [];
    private volatile FumoHostClient _client;
    private FumoHostClient? _driveClient;
    private long _driveFrames;
    private Task _driver = Task.CompletedTask;
    private HostSnapshot _snapshot;
    private HostSessionState _state;
    private HostSessionInfo _info;
    private string _epoch;
    private long _seq;
    private int _disposed;

    private RemoteSession(RemoteSessionOptions options, IReadOnlyDictionary<string, string> environment,
        FumoHostClient client, HostSubscribeResult subscribed)
    {
        _options = options;
        _environment = environment;
        _client = client;
        _driveClient = client;
        _snapshot = subscribed.Snapshot ?? throw new InvalidDataException("首次订阅必须带快照。");
        ApplySnapshot(_snapshot);
        _info = _snapshot.Session;
        _state = _snapshot.State;
        _epoch = subscribed.Epoch;
        _seq = subscribed.Seq;
    }

    public string Id => _info.Id;

    public HostSessionInfo Info { get { lock (_gate) return _info; } }

    public HostSessionState State { get { lock (_gate) return _state; } }

    /// <summary>最近一次快照（打开时或重同步时）。之后的变化只经 <see cref="Updates"/> 到达。</summary>
    public HostSnapshot Snapshot { get { lock (_gate) return _snapshot; } }

    public IReadOnlyList<HostApproval> Approvals { get { lock (_gate) return _approvals.Values.ToArray(); } }

    public IReadOnlyList<HostDialog> Dialogs { get { lock (_gate) return _dialogs.Values.ToArray(); } }

    /// <summary>hello 里报给宿主的本端名字；待批项的 <see cref="HostApproval.Target"/> 与它比较。</summary>
    public string ClientName => _options.ClientName;

    /// <summary>同进程多窗口/多标签实例标识（可空）。</summary>
    public string? ClientId => _options.ClientId;

    /// <summary>宿主数据根布局。</summary>
    public AppDataLayout Layout => _options.Layout;

    /// <summary>当前所连 FumoHost 进程是否以管理员权限运行（断线重连后自动随新握手更新）。</summary>
    public bool HostIsElevated => _client.Welcome.IsElevated;

    /// <summary>当前所连 FumoHost 进程的 PID。</summary>
    public int HostPid => _client.Welcome.Pid;

    /// <summary>当前所连 FumoHost 实例的 Epoch。</summary>
    public string HostEpoch => _client.Welcome.HostEpoch;

    public ChannelReader<RemoteUpdate> Updates => _updates.Reader;

    /// <summary>连接到（必要时拉起）宿主并订阅已有会话。</summary>
    public static async Task<RemoteSession> OpenAsync(RemoteSessionOptions options, string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var environment = options.ResolveEnvironment();
        var client = await ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        try
        {
            var subscribed = await client.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe,
                new HostSubscribeArgs(sessionId, Environment: environment, CheckpointsMode: options.CheckpointsMode),
                cancellationToken).ConfigureAwait(false);
            var session = new RemoteSession(options, environment, client, subscribed);
            session._driver = Task.Run(session.DriveAsync);
            return session;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>在宿主里新建会话并订阅；<paramref name="args"/> 的环境为空时带上本进程环境。</summary>
    public static async Task<RemoteSession> CreateAsync(RemoteSessionOptions options, HostCreateArgs args,
        CancellationToken cancellationToken = default)
    {
        var environment = args.Environment ?? options.ResolveEnvironment();
        HostSessionInfo created;
        await using (var client = await ConnectAsync(options, cancellationToken).ConfigureAwait(false))
            created = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                args with { Environment = environment, CheckpointsMode = args.CheckpointsMode ?? options.CheckpointsMode },
                cancellationToken).ConfigureAwait(false);
        return await OpenAsync(options with { Environment = environment }, created.Id, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>不订阅会话的一次性请求（列表、宿主状态等）。</summary>
    public static async Task<T> QueryAsync<T>(RemoteSessionOptions options, string op, object? args,
        CancellationToken cancellationToken = default)
    {
        await using var client = await ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        return await client.RequestAsync<T>(op, args, cancellationToken).ConfigureAwait(false);
    }

    private static Task<FumoHostClient> ConnectAsync(RemoteSessionOptions options, CancellationToken cancellationToken) =>
        options.StartHost
            ? HostLauncher.ConnectOrStartAsync(options.Layout, options.ClientName, options.HostExecutable,
                cancellationToken: cancellationToken)
            : FumoHostClient.ConnectAsync(options.Layout, options.ClientName, cancellationToken);

    /// <summary>最近一次重连失败的原因；连上后清空。</summary>
    public string? LastConnectionError { get; private set; }

    // ── 帧循环与重连 ──────────────────────────────────────────────

    private async Task DriveAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            var client = _client;
            lock (_gate)
            {
                if (!ReferenceEquals(_driveClient, client))
                {
                    _driveClient = client;
                    _driveFrames = 0;
                }
            }
            try
            {
                await foreach (var frame in client.Frames.ReadAllAsync(token).ConfigureAwait(false))
                {
                    var keepGoing = frame.Session != Id || Apply(frame);
                    lock (_gate)
                    {
                        _driveFrames++;
                        ReleaseFrameWaitersLocked(client, _driveFrames);
                    }
                    if (!keepGoing) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (HostUnavailableException) { }
            finally
            {
                lock (_gate) ReleaseFrameWaitersLocked(client, long.MaxValue);
            }

            if (token.IsCancellationRequested) return;
            var disconnected = client.Completion.IsCompleted;
            if (disconnected) _updates.Writer.TryWrite(new RemoteUpdate.Connection(false, "与宿主的连接已断开"));
            await ResubscribeAsync(disconnected, token).ConfigureAwait(false);
        }
    }

    private void ReleaseFrameWaitersLocked(FumoHostClient client, long processed)
    {
        for (var i = _frameWaiters.Count - 1; i >= 0; i--)
        {
            var waiter = _frameWaiters[i];
            if (!ReferenceEquals(waiter.Client, client) || processed < waiter.Target) continue;
            _frameWaiters.RemoveAt(i);
            waiter.Ready.TrySetResult();
        }
    }

    private Task WaitFramesAsync(FumoHostClient client, long target, CancellationToken cancellationToken)
    {
        if (target <= 0) return Task.CompletedTask;
        TaskCompletionSource ready;
        lock (_gate)
        {
            if (!ReferenceEquals(_driveClient, client) || _driveFrames >= target) return Task.CompletedTask;
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _frameWaiters.Add((client, target, ready));
        }
        return ready.Task.WaitAsync(cancellationToken);
    }

    /// <summary>应用一帧；返回 false 表示需要重新订阅（宿主卸载了会话，或本端漏了帧）。</summary>
    private bool Apply(HostFrame frame)
    {
        RemoteUpdate update;
        lock (_gate)
        {
            if (frame.Epoch != _epoch || frame.Seq <= _seq) return true;
            // 序号跳跃说明本端漏了帧：带当前序号重订阅，由宿主补发或给快照。
            if (frame.Seq != _seq + 1) return false;
            _seq = frame.Seq;
            switch (frame.Type)
            {
                case HostProtocol.Frames.Event:
                    update = new RemoteUpdate.Event(HostProtocol.Read<SessionEvent>(frame.Payload));
                    break;
                case HostProtocol.Frames.State:
                    _state = HostProtocol.Read<HostSessionState>(frame.Payload);
                    update = new RemoteUpdate.State(_state);
                    break;
                case HostProtocol.Frames.Sent:
                    update = new RemoteUpdate.Sent(HostProtocol.Read<HostSent>(frame.Payload));
                    break;
                case HostProtocol.Frames.Approval:
                    var approval = HostProtocol.Read<HostApproval>(frame.Payload);
                    _approvals[approval.ApprovalId] = approval;
                    update = new RemoteUpdate.Approval(approval);
                    break;
                case HostProtocol.Frames.ApprovalClosed:
                    var closed = HostProtocol.Read<HostApprovalClosed>(frame.Payload);
                    _approvals.Remove(closed.ApprovalId);
                    update = new RemoteUpdate.ApprovalClosed(closed);
                    break;
                case HostProtocol.Frames.Dialog:
                    var dialog = HostProtocol.Read<HostDialog>(frame.Payload);
                    _dialogs[dialog.DialogId] = dialog;
                    update = new RemoteUpdate.Dialog(dialog);
                    break;
                case HostProtocol.Frames.DialogClosed:
                    var gone = HostProtocol.Read<HostDialogClosed>(frame.Payload);
                    _dialogs.Remove(gone.DialogId);
                    update = new RemoteUpdate.DialogClosed(gone);
                    break;
                case HostProtocol.Frames.Notice:
                    update = new RemoteUpdate.Notice(HostProtocol.Read<HostNotice>(frame.Payload));
                    break;
                case HostProtocol.Frames.ToolCall:
                    update = new RemoteUpdate.ToolCall(HostProtocol.Read<HostToolCallRequest>(frame.Payload));
                    break;
                case HostProtocol.Frames.Checkpoint:
                    update = new RemoteUpdate.Checkpoint(HostProtocol.Read<HostCheckpointNotice>(frame.Payload));
                    break;
                case HostProtocol.Frames.Closed:
                    return false;
                default:
                    throw new InvalidDataException($"未知帧类型：{frame.Type}");
            }
        }
        _updates.Writer.TryWrite(update);
        return true;
    }

    /// <summary>重连（连接已断时）并带 epoch / seq 重订阅；接不上的部分由快照补齐。一直重试到成功或本端释放。</summary>
    private async Task ResubscribeAsync(bool disconnected, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (_client.Completion.IsCompleted)
                {
                    var stale = _client;
                    _client = await ConnectAsync(_options, token).ConfigureAwait(false);
                    await stale.DisposeAsync().ConfigureAwait(false);
                }
                string epoch;
                long since;
                lock (_gate) (epoch, since) = (_epoch, _seq);
                var result = await _client.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe,
                    new HostSubscribeArgs(Id, epoch, since, _environment, _options.CheckpointsMode), token).ConfigureAwait(false);
                if (result.Snapshot is { } snapshot)
                {
                    lock (_gate)
                    {
                        _snapshot = snapshot;
                        _info = snapshot.Session;
                        _state = snapshot.State;
                        _epoch = result.Epoch;
                        _seq = result.Seq;
                        ApplySnapshot(snapshot);
                    }
                    _updates.Writer.TryWrite(new RemoteUpdate.Resynced(snapshot));
                }
                LastConnectionError = null;
                if (disconnected) _updates.Writer.TryWrite(new RemoteUpdate.Connection(true, null));
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // 宿主未起、正在重启、找不到可执行文件或会话暂时打不开：记下原因，按间隔一直重试到成功或本端释放。
                LastConnectionError = e.Message;
                try { await Task.Delay(_options.ReconnectDelay, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>持锁调用。</summary>
    private void ApplySnapshot(HostSnapshot snapshot)
    {
        _approvals.Clear();
        foreach (var approval in snapshot.Approvals) _approvals[approval.ApprovalId] = approval;
        _dialogs.Clear();
        foreach (var dialog in snapshot.Dialogs) _dialogs[dialog.DialogId] = dialog;
    }

    // ── 命令 ──────────────────────────────────────────────────────

    private async Task<T> Request<T>(string op, object args, CancellationToken cancellationToken)
    {
        var client = _client;
        var (result, watermark) = await client.RequestWithWatermarkAsync(op, args, cancellationToken).ConfigureAwait(false);
        await WaitFramesAsync(client, watermark, cancellationToken).ConfigureAwait(false);
        return HostProtocol.Read<T>(result);
    }

    private async Task Request(string op, object args, CancellationToken cancellationToken)
    {
        var client = _client;
        var (_, watermark) = await client.RequestWithWatermarkAsync(op, args, cancellationToken).ConfigureAwait(false);
        await WaitFramesAsync(client, watermark, cancellationToken).ConfigureAwait(false);
    }

    public Task SendAsync(string text, HostDelivery delivery = HostDelivery.Immediate, IReadOnlyList<ChatImage>? images = null,
        CancellationToken cancellationToken = default, IReadOnlyList<string?>? imageHashes = null) =>
        Request(HostProtocol.Ops.Send, new HostSendArgs(Id, text, delivery, images is { Count: > 0 } ? images : null,
            images is { Count: > 0 } ? imageHashes : null), cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.Stop, new HostSessionArgs(Id), cancellationToken);

    /// <summary><paramref name="decision"/>：approve / approve-session / deny。</summary>
    public Task<HostApprovalClosed> ApproveAsync(string approvalId, string decision, CancellationToken cancellationToken = default) =>
        Request<HostApprovalClosed>(HostProtocol.Ops.Approve, new HostApproveArgs(Id, approvalId, decision), cancellationToken);

    public Task RespondDialogAsync(string dialogId, PiExtensionUiResponse response, CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.RespondDialog, new HostDialogArgs(Id, dialogId, response.Kind, response.Value, response.Confirmed),
            cancellationToken);

    public async Task<HostDequeued?> DequeueLastAsync(CancellationToken cancellationToken = default)
    {
        var result = await _client.RequestAsync(HostProtocol.Ops.DequeueLast, new HostSessionArgs(Id), cancellationToken)
            .ConfigureAwait(false);
        return result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : HostProtocol.Read<HostDequeued>(result);
    }

    public Task AddContextNoteAsync(string note, CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.ContextNote, new HostTextArgs(Id, note), cancellationToken);

    public async Task<string> RetryLastAsync(CancellationToken cancellationToken = default) =>
        (await Request<HostTextResult>(HostProtocol.Ops.RetryLast, new HostSessionArgs(Id), cancellationToken).ConfigureAwait(false)).Text;

    public Task<HostHistory> HistoryAsync(CancellationToken cancellationToken = default) =>
        Request<HostHistory>(HostProtocol.Ops.History, new HostSessionArgs(Id), cancellationToken);

    public Task<IReadOnlyList<HostModel>> ModelsAsync(CancellationToken cancellationToken = default) =>
        Request<IReadOnlyList<HostModel>>(HostProtocol.Ops.Models, new HostSessionArgs(Id), cancellationToken);

    public Task<ThinkingLevelAvailability> ThinkingLevelsAsync(CancellationToken cancellationToken = default) =>
        Request<ThinkingLevelAvailability>(HostProtocol.Ops.ThinkingLevels, new HostSessionArgs(Id), cancellationToken);

    public Task<HostSessionState> SetModelAsync(string model, string? thinkingLevel, CancellationToken cancellationToken = default) =>
        Request<HostSessionState>(HostProtocol.Ops.SetModel, new HostSetModelArgs(Id, model, thinkingLevel), cancellationToken);

    public Task<HostSessionState> SetThinkingAsync(string level, CancellationToken cancellationToken = default) =>
        Request<HostSessionState>(HostProtocol.Ops.SetThinking, new HostTextArgs(Id, level), cancellationToken);

    public Task<HostSessionState> SetModeAsync(string mode, CancellationToken cancellationToken = default) =>
        Request<HostSessionState>(HostProtocol.Ops.SetMode, new HostTextArgs(Id, mode), cancellationToken);

    public Task SetMaxIterationsAsync(int? maxIterations, CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.SetMaxIterations, new HostMaxIterationsArgs(Id, maxIterations), cancellationToken);

    public Task RespondToolCallAsync(string callId, bool success, string output, CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.ToolResult, new HostToolCallResultArgs(Id, callId, success, output), cancellationToken);

    public Task<HostRunSummary> RunSummaryAsync(CancellationToken cancellationToken = default) =>
        Request<HostRunSummary>(HostProtocol.Ops.RunSummary, new HostSessionArgs(Id), cancellationToken);

    public Task<HostKernelTimeline> KernelTimelineAsync(CancellationToken cancellationToken = default) =>
        Request<HostKernelTimeline>(HostProtocol.Ops.KernelTimeline, new HostSessionArgs(Id), cancellationToken);

    /// <summary>空闲时把工作区还原到本会话的检查点；返回可撤销这次还原的检查点。</summary>
    public Task<HostCheckpointRestore> RestoreCheckpointAsync(string checkpointId, CancellationToken cancellationToken = default) =>
        Request<HostCheckpointRestore>(HostProtocol.Ops.RestoreCheckpoint, new HostRestoreCheckpointArgs(Id, checkpointId),
            cancellationToken);

    public Task<HostSessionState> ReconnectAsync(CompatibleEndpoint endpoint, CancellationToken cancellationToken = default) =>
        Request<HostSessionState>(HostProtocol.Ops.Reconnect, new HostReconnectArgs(Id, endpoint), cancellationToken);

    /// <summary>在宿主中安全卸载当前空闲会话（刷新设置），各订阅端收到 closed 帧后自动按新配置重装。</summary>
    public Task RestartAsync(CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.Restart, new HostSessionArgs(Id), cancellationToken);

    public async Task<HostSessionInfo> RenameAsync(string name, bool userSet, CancellationToken cancellationToken = default,
        bool clearUserSet = false)
    {
        var trimmed = name.Trim();
        var info = await Request<HostSessionInfo>(HostProtocol.Ops.Rename,
            new HostRenameArgs(Id, trimmed, userSet, clearUserSet), cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _info = info;
            _state = _state with { Title = trimmed };
        }
        return info;
    }

    public async Task<string> CompactAsync(bool aggressive, CancellationToken cancellationToken = default) =>
        (await Request<HostTextResult>(HostProtocol.Ops.Compact, new HostCompactArgs(Id, aggressive), cancellationToken)
            .ConfigureAwait(false)).Text;

    public Task KernelAsync(string command, CancellationToken cancellationToken = default) =>
        Request(HostProtocol.Ops.Kernel, new HostKernelArgs(Id, command), cancellationToken);

    public Task<HostInspection> InspectAsync(CancellationToken cancellationToken = default) =>
        Request<HostInspection>(HostProtocol.Ops.Inspect, new HostSessionArgs(Id), cancellationToken);

    public Task<HostRuntimeFacts> RuntimeAsync(CancellationToken cancellationToken = default) =>
        Request<HostRuntimeFacts>(HostProtocol.Ops.Runtime, new HostSessionArgs(Id), cancellationToken);

    public async Task<string> ManageDynamicAsync(DynamicCapabilityKind kind, DynamicCapabilityAction action,
        string name, string scope, CancellationToken cancellationToken = default) =>
        (await Request<HostTextResult>(HostProtocol.Ops.ManageDynamic,
            new HostManageDynamicArgs(Id, kind, action, name, scope), cancellationToken).ConfigureAwait(false)).Text;

    public Task<ProjectTrustStatus> SetProjectTrustAsync(ProjectTrustDecision decision, CancellationToken ct = default) =>
        Request<ProjectTrustStatus>(HostProtocol.Ops.SetProjectTrust, new HostSetProjectTrustArgs(Id, decision), ct);

    public async Task<string?> GenerateTitleAsync(string userPrompt, string assistantReply, string? preferredModel,
        CancellationToken cancellationToken = default)
    {
        var result = await _client.RequestAsync(HostProtocol.Ops.GenerateTitle,
            new HostTitleArgs(Id, userPrompt, assistantReply, preferredModel), cancellationToken).ConfigureAwait(false);
        return result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : HostProtocol.Read<HostTextResult>(result).Text;
    }

    public Task<NativeSubagentControlResult> StopSubagentAsync(string jobId, CancellationToken cancellationToken = default) =>
        Request<NativeSubagentControlResult>(HostProtocol.Ops.StopSubagent, new HostSubagentArgs(Id, jobId), cancellationToken);

    public Task<NativeSubagentControlResult> ResumeSubagentAsync(string jobId, string? prompt,
        CancellationToken cancellationToken = default) =>
        Request<NativeSubagentControlResult>(HostProtocol.Ops.ResumeSubagent, new HostSubagentArgs(Id, jobId, prompt),
            cancellationToken);

    public Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(CancellationToken cancellationToken = default) =>
        Request<IReadOnlyList<SessionForkPoint>>(HostProtocol.Ops.ForkPoints, new HostSessionArgs(Id), cancellationToken);

    /// <summary>分叉出的子会话由宿主持有；用 <see cref="OpenAsync"/> 订阅它。</summary>
    public Task<HostForkResult> ForkAsync(string entryId, CancellationToken cancellationToken = default) =>
        Request<HostForkResult>(HostProtocol.Ops.Fork, new HostForkArgs(Id, entryId), cancellationToken);

    /// <summary>移动后同一会话 ID 在新位置重新装载；本代理随后会收到一次 <see cref="RemoteUpdate.Resynced"/>。</summary>
    public Task<HostMoved> MoveAsync(string? targetProjectId, string? targetPath, bool createDirectory,
        CancellationToken cancellationToken = default) =>
        Request<HostMoved>(HostProtocol.Ops.Move, new HostMoveArgs(Id, targetProjectId, targetPath, createDirectory),
            cancellationToken);

    /// <summary>退订并断开。回合不受影响：宿主继续跑，直到显式停止。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _client.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(Id), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HostUnavailableException or HostRequestException or OperationCanceledException) { }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _driver.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        await _client.DisposeAsync().ConfigureAwait(false);
        _updates.Writer.TryComplete();
        _lifetime.Dispose();
    }
}
