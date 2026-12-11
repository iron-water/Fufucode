using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 只监听 127.0.0.1 的 WebSocket 入口。握手只接受 <see cref="HostProtocol.Path"/>、正确的 Bearer 令牌，
/// 且不带 Origin（浏览器页面一律拒绝）。握手之后交给 BCL 的 <see cref="WebSocket.CreateFromStream(Stream, WebSocketCreationOptions)"/>。
/// </summary>
internal sealed class HostServer : IAsyncDisposable
{
    private const int MaxHeadBytes = 16 * 1024;
    private const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly HostRuntime _runtime;
    private readonly byte[] _authorization;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<HostConnection, Task> _connections = new();
    private Task _accept = Task.CompletedTask;

    public HostServer(HostRuntime runtime, string token, int port)
    {
        _runtime = runtime;
        _authorization = Encoding.ASCII.GetBytes("Bearer " + token);
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public int Port { get; private set; }

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stopping.Token).ConfigureAwait(false); }
            // 停止监听后再次 Accept 抛 InvalidOperationException（Not listening），同样表示退出。
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return; }
            catch (SocketException) when (_stopping.IsCancellationRequested) { return; }
            catch (SocketException e)
            {
                _runtime.Log.Write("accept failed: " + e.Message);
                continue;
            }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var owned = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(10));
            var (status, key) = Validate(await ReadHeadAsync(stream, handshake.Token).ConfigureAwait(false));
            var reply = status == 101
                ? "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " +
                  Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptGuid))) + "\r\n\r\n"
                : $"HTTP/1.1 {status} {Reason(status)}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), handshake.Token).ConfigureAwait(false);
            if (status != 101) return;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException) { return; }

        using var socket = WebSocket.CreateFromStream(stream,
            new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
        var connection = new HostConnection(_runtime, socket);
        var run = connection.RunAsync(_stopping.Token);
        _connections[connection] = run;
        try { await run.ConfigureAwait(false); }
        catch (Exception e) { _runtime.Log.Write($"connection {connection.Client} failed: {e.Message}"); }
        finally { _connections.TryRemove(connection, out _); }
    }

    private static async Task<string> ReadHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeadBytes];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length) throw new InvalidDataException("请求头过长。");
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new IOException("握手途中连接关闭。");
            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            // 客户端必须等 101 才能发帧；握手里夹带后续字节说明不是合法客户端。
            if (end + 4 != length) throw new InvalidDataException("握手后夹带了数据。");
            return Encoding.ASCII.GetString(buffer, 0, end);
        }
    }

    private (int Status, string Key) Validate(string head)
    {
        var lines = head.Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET") return (405, "");
        if (request[1].Split('?')[0] != HostProtocol.Path) return (404, "");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        if (headers.ContainsKey("Origin")) return (403, "");
        if (!headers.TryGetValue("Authorization", out var authorization) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(authorization), _authorization))
            return (401, "");
        if (!headers.TryGetValue("Upgrade", out var upgrade) || !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
            return (400, "");
        if (!headers.TryGetValue("Sec-WebSocket-Version", out var version) || version != "13") return (426, "");
        return headers.TryGetValue("Sec-WebSocket-Key", out var key) && key.Length > 0 ? (101, key) : (400, "");
    }

    private static string Reason(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        426 => "Upgrade Required",
        _ => "Error",
    };

    /// <summary>先停止接入，再让每条连接把已排队的应答发完，最后强制收尾。</summary>
    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        await Task.WhenAll(_connections.Keys.Select(c => c.CloseAsync())).ConfigureAwait(false);
        _stopping.Cancel();
        try { await _accept.ConfigureAwait(false); } catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        try { await Task.WhenAll(_connections.Values).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception e) { _runtime.Log.Write("connections did not close cleanly: " + e.Message); }
    }
}
