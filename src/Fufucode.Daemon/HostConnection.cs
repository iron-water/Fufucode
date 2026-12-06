using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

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
            object result = request.Op switch
            {
                HostProtocol.Ops.Status => runtime.Status(),
                HostProtocol.Ops.Shutdown => runtime.RequestShutdown(Args<HostShutdownArgs>(request).Force)
                    ? new { accepted = true }
                    : throw new InvalidOperationException("busy"),
                HostProtocol.Ops.List => runtime.Hub.List(Args<HostListArgs>(request).ProjectPath),
                HostProtocol.Ops.Create => await runtime.Hub.CreateAsync(Args<HostCreateArgs>(request), cancellationToken)
                    .ConfigureAwait(false),
                HostProtocol.Ops.Subscribe => await SubscribeAsync(request, cancellationToken).ConfigureAwait(false),
                HostProtocol.Ops.Unsubscribe => Unsubscribe(Args<HostSessionArgs>(request).SessionId),
                HostProtocol.Ops.Send => await SendAsync(Args<HostSendArgs>(request), cancellationToken).ConfigureAwait(false),
                HostProtocol.Ops.Stop => await StopAsync(Args<HostSessionArgs>(request).SessionId, cancellationToken)
                    .ConfigureAwait(false),
                HostProtocol.Ops.ForkPoints => await runtime.Hub.ForkPointsAsync(Args<HostSessionArgs>(request).SessionId,
                    cancellationToken).ConfigureAwait(false),
                HostProtocol.Ops.Fork => await runtime.Hub.ForkAsync(Args<HostForkArgs>(request), cancellationToken)
                    .ConfigureAwait(false),
                HostProtocol.Ops.Approve => await ApproveAsync(Args<HostApproveArgs>(request), cancellationToken)
                    .ConfigureAwait(false),
                _ => throw new NotSupportedException($"未知操作：{request.Op}"),
            };
            if (!ReferenceEquals(result, Responded)) Reply(request.Id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            Fail(request.Id, e.Message);
        }
    }

    private async Task<object> SubscribeAsync(HostRequest request, CancellationToken cancellationToken)
    {
        var args = Args<HostSubscribeArgs>(request);
        var session = await runtime.Hub.SubscribeAsync(args.SessionId, this, args.Epoch, args.Since,
            result => TryDeliver(Message(request.Id, result)), cancellationToken).ConfigureAwait(false);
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

    private async Task<object> SendAsync(HostSendArgs args, CancellationToken cancellationToken)
    {
        var (session, pin) = await runtime.Hub.AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        using (pin) await session.SendAsync(Client, args, runtime.Hub.Manager.Metadata).ConfigureAwait(false);
        return new { accepted = true };
    }

    private async Task<object> StopAsync(string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await runtime.Hub.AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        using (pin) await session.StopAsync(cancellationToken).ConfigureAwait(false);
        return new { stopped = true };
    }

    private async Task<object> ApproveAsync(HostApproveArgs args, CancellationToken cancellationToken)
    {
        var (session, pin) = await runtime.Hub.AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        using (pin) return await session.ApproveAsync(Client, args.ApprovalId, args.Decision, cancellationToken).ConfigureAwait(false);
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
