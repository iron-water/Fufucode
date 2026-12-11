using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 一条客户端连接。所有出站消息（应答与帧）走同一条有界队列，顺序即发送顺序；
/// 队列满说明对端跟不上，直接断开，由客户端带 epoch / seq 重订阅补齐。
/// hello 在读循环里同步处理，之后的请求并发执行，应答按请求 id 对应。
/// </summary>
internal sealed class HostConnection(HostRuntime runtime, WebSocket socket) : IFrameSink
{
    private const int OutboundCapacity = 65536;
    private const int MaxRequestBytes = 64 * 1024 * 1024;

    private static readonly object Responded = new();

    private static readonly HashSet<string> SessionOps =
    [
        HostProtocol.Ops.Send, HostProtocol.Ops.Stop, HostProtocol.Ops.Approve, HostProtocol.Ops.RespondDialog,
        HostProtocol.Ops.DequeueLast, HostProtocol.Ops.ContextNote, HostProtocol.Ops.RetryLast, HostProtocol.Ops.History,
        HostProtocol.Ops.Models, HostProtocol.Ops.ThinkingLevels, HostProtocol.Ops.SetModel, HostProtocol.Ops.SetThinking,
        HostProtocol.Ops.SetMode, HostProtocol.Ops.Reconnect, HostProtocol.Ops.Rename, HostProtocol.Ops.Compact,
        HostProtocol.Ops.Kernel, HostProtocol.Ops.Inspect, HostProtocol.Ops.GenerateTitle, HostProtocol.Ops.StopSubagent,
        HostProtocol.Ops.ResumeSubagent, HostProtocol.Ops.Runtime, HostProtocol.Ops.ManageDynamic,
        HostProtocol.Ops.SetProjectTrust, HostProtocol.Ops.SetMaxIterations,
        HostProtocol.Ops.ToolResult, HostProtocol.Ops.RunSummary, HostProtocol.Ops.KernelTimeline,
        HostProtocol.Ops.RestoreCheckpoint,
    ];

    private readonly Channel<byte[]> _outbound = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(OutboundCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _aborted = new();
    private readonly ConcurrentDictionary<string, HubSession> _subscriptions = new(StringComparer.Ordinal);
    private Task _writer = Task.CompletedTask;
    private volatile string? _client;
    private volatile bool _closed;

    public string Client => _client ?? "unknown";

    public bool TryDeliver(byte[] message) => _outbound.Writer.TryWrite(message);

    /// <summary>可能在会话锁内被调用：只发出取消，实际收尾放到线程池。</summary>
    public void Lagged()
    {
        if (_closed) return;
        runtime.Log.Write($"client {Client} fell behind; disconnecting");
        _ = Task.Run(_aborted.Cancel);
    }

    public async Task RunAsync(CancellationToken serverStopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverStopping, _aborted.Token);
        _writer = WriteLoopAsync(linked.Token);
        try { await ReadLoopAsync(linked.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or InvalidDataException) { }
        finally
        {
            _closed = true;
            foreach (var session in _subscriptions.Values) session.Unsubscribe(this);
            _subscriptions.Clear();
            _outbound.Writer.TryComplete();
            try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            await _aborted.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>宿主退出时调用：不再接收新消息，把已排队的发完再关。</summary>
    public async Task CloseAsync()
    {
        _outbound.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _outbound.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
        finally { _ = Task.Run(_aborted.Cancel); }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        while (true)
        {
            buffer.ResetWrittenCount();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.GetMemory(16 * 1024), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                buffer.Advance(result.Count);
                if (buffer.WrittenCount > MaxRequestBytes) throw new InvalidDataException("请求超过上限。");
            } while (!result.EndOfMessage);

            HostRequest? request;
            try { request = JsonSerializer.Deserialize<HostRequest>(buffer.WrittenSpan, HostProtocol.Json); }
            catch (JsonException) { request = null; }
            if (request is null)
            {
                Fail(0, "无法解析请求。");
                continue;
            }
            if (request.Op == HostProtocol.Ops.Hello)
            {
                if (!Hello(request)) return;
                continue;
            }
            if (_client is null)
            {
                Fail(request.Id, "先发 hello。");
                return;
            }
            _ = HandleAsync(request, cancellationToken);
        }
    }

    private bool Hello(HostRequest request)
    {
        HostHello hello;
        try { hello = HostProtocol.Read<HostHello>(request.Args); }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            Fail(request.Id, "hello 参数无效。");
            return false;
        }
        if (hello.Protocol != HostProtocol.Version)
        {
            Fail(request.Id, $"协议版本不一致：宿主 {HostProtocol.Version}，客户端 {hello.Protocol}。");
            return false;
        }
        _client = string.IsNullOrWhiteSpace(hello.Client) ? "unknown" : hello.Client.Trim();
        Reply(request.Id, runtime.Welcome);
        return true;
    }

    private async Task HandleAsync(HostRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(result, Responded)) Reply(request.Id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            Fail(request.Id, e.Message);
        }
    }

    private async Task<object?> DispatchAsync(HostRequest request, CancellationToken token)
    {
        var hub = runtime.Hub;
        switch (request.Op)
        {
            case HostProtocol.Ops.Status: return runtime.Status();
            case HostProtocol.Ops.Shutdown:
                return runtime.RequestShutdown(Args<HostShutdownArgs>(request).Force)
                    ? new { accepted = true }
                    : throw new InvalidOperationException("busy");
            case HostProtocol.Ops.List: return hub.List(Args<HostListArgs>(request).ProjectPath);
            case HostProtocol.Ops.Create: return await hub.CreateAsync(Args<HostCreateArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.Subscribe: return await SubscribeAsync(request, token).ConfigureAwait(false);
            case HostProtocol.Ops.Unsubscribe: return Unsubscribe(Args<HostSessionArgs>(request).SessionId);
            case HostProtocol.Ops.ForkPoints:
                return await hub.ForkPointsAsync(Args<HostSessionArgs>(request).SessionId, token).ConfigureAwait(false);
            case HostProtocol.Ops.Fork: return await hub.ForkAsync(Args<HostForkArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.Move: return await hub.MoveAsync(Args<HostMoveArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.Restart:
                await hub.RestartAsync(Args<HostSessionArgs>(request).SessionId, token).ConfigureAwait(false);
                return new { restarted = true };
            case HostProtocol.Ops.Focus:
            {
                var id = Args<HostSessionArgs>(request).SessionId;
                hub.SetFocused(id);
                return new { focused = hub.FocusedSessionId, activeProject = runtime.Extensions.Project.Path };
            }
            case HostProtocol.Ops.ExtensionsList:
                return runtime.ExtensionService.Snapshot();
            case HostProtocol.Ops.ExtensionsSetEnabled:
            {
                var enable = Args<HostExtensionEnableArgs>(request);
                return await runtime.ExtensionService.SetEnabledAsync(enable.Id, enable.Enabled, token).ConfigureAwait(false);
            }
            case HostProtocol.Ops.ExtensionsReset:
                return await runtime.ExtensionService.ResetAsync(Args<HostExtensionIdArgs>(request).Id, token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsRetry:
                return await runtime.ExtensionService.RetryAsync(Args<HostExtensionIdArgs>(request).Id, token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsRescan:
                return await runtime.ExtensionService.RescanAsync(token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsSetProject:
                return await runtime.ExtensionService.SetProjectAsync(Args<HostProjectArgs>(request).ProjectPath).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsSettings:
                return runtime.ExtensionService.ReadSettings(Args<HostExtensionIdArgs>(request).Id);
            case HostProtocol.Ops.ExtensionsWriteSetting:
                return await runtime.ExtensionService.WriteSettingAsync(Args<HostExtensionSettingWriteArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsPanels:
                return runtime.ExtensionService.ReadPanels(Args<HostExtensionIdArgs>(request).Id);
            case HostProtocol.Ops.ExtensionsRunPanelAction:
                return await runtime.ExtensionService.RunPanelActionAsync(Args<HostExtensionPanelActionArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsDiagrams:
                return runtime.ExtensionService.Diagrams();
            case HostProtocol.Ops.ExtensionsRenderDiagram:
                return runtime.ExtensionService.RenderDiagram(Args<HostDiagramRenderArgs>(request));
            case HostProtocol.Ops.Resources:
                return runtime.Resources.Snapshot();
            case HostProtocol.Ops.WorkspaceAcquire:
                return await runtime.Resources.AcquireWorkspaceAsync(Args<HostWorkspaceAcquireArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.WorkspaceRelease:
                await runtime.Resources.ReleaseWorkspaceAsync(Args<HostWorkspaceReleaseArgs>(request)).ConfigureAwait(false);
                return new { released = true };
            case HostProtocol.Ops.BrowserRelayStatus:
                return runtime.BrowserRelayStatus();
            case HostProtocol.Ops.BrowserRelayPair:
                return (runtime.BrowserRelay ?? throw new InvalidOperationException("浏览器网关未启用。")).GeneratePairingCode();
            case HostProtocol.Ops.BrowserRelayDevices:
                return runtime.BrowserRelay?.ListDevices() ?? new FuFuCode.Core.BrowserRelay.BrowserRelayDeviceStore(runtime.Options.Layout).ListDevices();
            case HostProtocol.Ops.BrowserRelayRevoke:
            {
                var devId = Args<HostBrowserRelayDeviceIdArgs>(request).DeviceId;
                return runtime.BrowserRelay is { } relay
                    ? relay.RevokeDevice(devId)
                    : new HostBrowserRelayRevokeResult(new FuFuCode.Core.BrowserRelay.BrowserRelayDeviceStore(runtime.Options.Layout).RevokeDevice(devId), devId);
            }
            case HostProtocol.Ops.BrowserRelayClaim:
            {
                var claim = Args<HostBrowserRelayClaimArgs>(request);
                return (runtime.BrowserRelay ?? throw new InvalidOperationException("浏览器网关未启用。")).ClaimBrowser(claim.AgentId, claim.BrowserId);
            }
            case HostProtocol.Ops.BrowserRelayRelease:
            {
                var rel = Args<HostBrowserRelayReleaseArgs>(request);
                return runtime.BrowserRelay?.ReleaseBrowser(rel.AgentId) ?? new HostBrowserRelayReleaseResult(false);
            }
            case HostProtocol.Ops.SchedulesList:
                return runtime.ExtensionService.ReadSchedules();
            case HostProtocol.Ops.SchedulesSave:
                return runtime.ExtensionService.SaveSchedules(Args<HostSchedulesSaveArgs>(request).Tasks);
            case HostProtocol.Ops.SchedulesClaim:
            {
                var claim = Args<HostScheduleClaimArgs>(request);
                return runtime.ExtensionService.ClaimSchedule(claim.Id, claim.State);
            }
            case HostProtocol.Ops.SpeechStatus:
                return runtime.ExtensionService.ReadSpeechStatus();
            case HostProtocol.Ops.SpeechSpeak:
                return await runtime.ExtensionService.SpeakAsync(Args<HostSpeechSpeakArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.SpeechPause:
                return await runtime.ExtensionService.PauseSpeechAsync().ConfigureAwait(false);
            case HostProtocol.Ops.SpeechResume:
                return await runtime.ExtensionService.ResumeSpeechAsync().ConfigureAwait(false);
            case HostProtocol.Ops.SpeechStop:
                return runtime.ExtensionService.StopSpeech();
            case HostProtocol.Ops.SpeechConfigure:
                return runtime.ExtensionService.ConfigureSpeech(Args<HostSpeechConfigureArgs>(request));
            case HostProtocol.Ops.ApprovalsList:
                return hub.ListPendingApprovals(Args<HostApprovalsListArgs>(request).SessionId);
        }

        // 其余操作都落在一个活会话上：钉住它，执行期间不被闲置卸载。
        if (!SessionOps.Contains(request.Op)) throw new NotSupportedException($"未知操作：{request.Op}");
        var sessionId = HostProtocol.Read<HostSessionArgs>(request.Args).SessionId;
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("缺少 sessionId。");
        var (session, pin) = await hub.AcquireAsync(sessionId, token).ConfigureAwait(false);
        using (pin)
        {
            switch (request.Op)
            {
                case HostProtocol.Ops.Send:
                    await session.SendAsync(Client, Args<HostSendArgs>(request)).ConfigureAwait(false);
                    return new { accepted = true };
                case HostProtocol.Ops.Stop:
                    await session.StopAsync().ConfigureAwait(false);
                    return new { stopped = true };
                case HostProtocol.Ops.Approve:
                    var approve = Args<HostApproveArgs>(request);
                    return await session.ApproveAsync(Client, approve.ApprovalId, approve.Decision, token).ConfigureAwait(false);
                case HostProtocol.Ops.RespondDialog:
                    await session.RespondDialogAsync(Args<HostDialogArgs>(request), token).ConfigureAwait(false);
                    return new { accepted = true };
                case HostProtocol.Ops.DequeueLast: return session.DequeueLast();
                case HostProtocol.Ops.ContextNote:
                    session.AddContextNote(Args<HostTextArgs>(request).Text);
                    return new { accepted = true };
                case HostProtocol.Ops.RetryLast: return new HostTextResult(await session.RetryLastAsync(Client).ConfigureAwait(false));
                case HostProtocol.Ops.History: return await session.HistoryAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.Models: return await session.ModelsAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.ThinkingLevels: return await session.ThinkingLevelsAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.SetModel:
                    var model = Args<HostSetModelArgs>(request);
                    await session.SetModelAsync(model.Model, model.ThinkingLevel, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.SetThinking:
                    await session.SetThinkingAsync(Args<HostTextArgs>(request).Text, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.SetMode:
                    await session.SetModeAsync(Args<HostTextArgs>(request).Text, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.Reconnect:
                    await session.ReconnectAsync(Args<HostReconnectArgs>(request).Endpoint, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.Rename:
                    var rename = Args<HostRenameArgs>(request);
                    await session.RenameAsync(rename.Name, rename.UserSet, token, rename.ClearUserSet).ConfigureAwait(false);
                    return session.Info;
                case HostProtocol.Ops.Compact:
                    return new HostTextResult(await session.CompactAsync(Args<HostCompactArgs>(request).Aggressive, token)
                        .ConfigureAwait(false));
                case HostProtocol.Ops.Kernel:
                    await session.KernelAsync(Args<HostKernelArgs>(request).Command, token).ConfigureAwait(false);
                    return new { accepted = true };
                case HostProtocol.Ops.Inspect: return await session.InspectAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.GenerateTitle:
                    var title = await session.GenerateTitleAsync(Args<HostTitleArgs>(request), token).ConfigureAwait(false);
                    return title is null ? null : new HostTextResult(title);
                case HostProtocol.Ops.StopSubagent:
                    return await session.StopSubagentAsync(Args<HostSubagentArgs>(request).JobId, token).ConfigureAwait(false);
                case HostProtocol.Ops.ResumeSubagent:
                    var resume = Args<HostSubagentArgs>(request);
                    return await session.ResumeSubagentAsync(resume.JobId, resume.Prompt, token).ConfigureAwait(false);
                case HostProtocol.Ops.Runtime: return await session.RuntimeFactsAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.ManageDynamic:
                    return new HostTextResult(await session.ManageDynamicAsync(Args<HostManageDynamicArgs>(request), token)
                        .ConfigureAwait(false));
                case HostProtocol.Ops.SetProjectTrust:
                    return await session.SetProjectTrustAsync(Args<HostSetProjectTrustArgs>(request).Decision, token)
                        .ConfigureAwait(false);
                case HostProtocol.Ops.SetMaxIterations:
                    session.SetMaxIterations(Args<HostMaxIterationsArgs>(request).MaxIterations);
                    return new { accepted = true };
                case HostProtocol.Ops.ToolResult:
                    return new { accepted = session.CompleteDelegatedTool(Args<HostToolCallResultArgs>(request)) };
                case HostProtocol.Ops.RunSummary:
                    return session.RunSummary();
                case HostProtocol.Ops.KernelTimeline:
                    return session.KernelTimeline();
                case HostProtocol.Ops.RestoreCheckpoint:
                    return await session.RestoreCheckpointAsync(Args<HostRestoreCheckpointArgs>(request).CheckpointId, token)
                        .ConfigureAwait(false);
                default: throw new NotSupportedException($"未知操作：{request.Op}");
            }
        }
    }

    private async Task<object> SubscribeAsync(HostRequest request, CancellationToken cancellationToken)
    {
        var args = Args<HostSubscribeArgs>(request);
        var session = await runtime.Hub.SubscribeAsync(args, this, result => TryDeliver(Message(request.Id, result)),
            cancellationToken).ConfigureAwait(false);
        _subscriptions[args.SessionId] = session;
        // 订阅与断开赛跑：断开的清理已经跑过，就由这里撤销刚加上的订阅。
        if (_closed && _subscriptions.TryRemove(args.SessionId, out var late)) late.Unsubscribe(this);
        return Responded;
    }

    private object Unsubscribe(string sessionId)
    {
        if (_subscriptions.TryRemove(sessionId, out var session)) session.Unsubscribe(this);
        return new { unsubscribed = session is not null };
    }

    private static T Args<T>(HostRequest request) => HostProtocol.Read<T>(request.Args);

    private static byte[] Message(long id, object? result) => HostProtocol.Serialize(new HostMessage(HostMessage.Response)
    {
        Id = id,
        Ok = true,
        Result = result is null ? null : HostProtocol.ToElement(result),
    });

    private void Reply(long id, object? result)
    {
        if (!TryDeliver(Message(id, result))) Lagged();
    }

    private void Fail(long id, string error)
    {
        var message = HostProtocol.Serialize(new HostMessage(HostMessage.Response) { Id = id, Ok = false, Error = error });
        if (!TryDeliver(message)) Lagged();
    }
}
