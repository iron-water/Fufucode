using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace FuFuCode.Core.Hosting;

public sealed class HostUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class HostRequestException(string op, string error) : Exception($"{op}：{error}")
{
    public string Op { get; } = op;

    /// <summary>宿主给出的原始错误文本。</summary>
    public string Error { get; } = error;
}

/// <summary>
/// 连到本数据根宿主的一条连接。帧按到达顺序进入 <see cref="Frames"/>；
/// 订阅应答总是先于它带出的帧完成。断线后由调用方带上最后的 epoch / seq 重新订阅。
/// </summary>
public sealed class FumoHostClient : IAsyncDisposable
{
    private const int MaxMessageBytes = 256 * 1024 * 1024;

    private readonly ClientWebSocket _socket = new();
    private sealed record Pending(string Op, TaskCompletionSource<(JsonElement Result, long Frames)> Reply);

    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private readonly Channel<HostFrame> _frames = Channel.CreateUnbounded<HostFrame>(new() { SingleWriter = true });
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private Task _reader = Task.CompletedTask;
    private long _nextId;
    private long _framesDispatched;
    private bool _closed;
    private int _disposed;

    private FumoHostClient(HostEndpointInfo endpoint) => Endpoint = endpoint;

    public HostEndpointInfo Endpoint { get; }

    public HostWelcome Welcome { get; private set; } = null!;

    public ChannelReader<HostFrame> Frames => _frames.Reader;

    /// <summary>连接结束（宿主退出、断网或本端释放）时完成。</summary>
    public Task Completion => _reader;

    public static async Task<FumoHostClient> ConnectAsync(AppDataLayout layout, string clientName,
        CancellationToken cancellationToken = default)
    {
        var endpoint = HostEndpointFile.Read(layout) ?? throw new HostUnavailableException("宿主未运行。");
        var client = new FumoHostClient(endpoint);
        try
        {
            await client.OpenAsync(clientName, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task OpenAsync(string clientName, CancellationToken cancellationToken)
    {
        _socket.Options.SetRequestHeader("Authorization", "Bearer " + Endpoint.Token);
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        try
        {
            await _socket.ConnectAsync(new Uri($"ws://127.0.0.1:{Endpoint.Port}{HostProtocol.Path}"), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException)
        {
            throw new HostUnavailableException("连接宿主失败：" + e.Message, e);
        }
        _reader = Task.Run(ReadLoopAsync);
        Welcome = await RequestAsync<HostWelcome>(HostProtocol.Ops.Hello, new HostHello(HostProtocol.Version, clientName),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<T> RequestAsync<T>(string op, object? args, CancellationToken cancellationToken = default) =>
        HostProtocol.Read<T>(await RequestAsync(op, args, cancellationToken).ConfigureAwait(false));

    public async Task<JsonElement> RequestAsync(string op, object? args, CancellationToken cancellationToken = default) =>
        (await RequestWithWatermarkAsync(op, args, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>返回应答结果以及在该应答之前已经写入 <see cref="Frames"/> 的帧数，供订阅代理做读己所写屏障。</summary>
    internal async Task<(JsonElement Result, long Frames)> RequestWithWatermarkAsync(string op, object? args,
        CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<(JsonElement Result, long Frames)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = new(op, reply);
        try
        {
            // 先登记再查关闭标记：读循环先置标记再清点挂起请求，两者之间不会漏掉。
            if (Volatile.Read(ref _closed)) throw new HostUnavailableException("与宿主的连接已断开。");
            var request = new HostRequest(id, op, HostProtocol.ToElement(args ?? new { }));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request, HostProtocol.Json);
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
            {
                throw new HostUnavailableException("与宿主的连接已断开。", e);
            }
            finally { _sendGate.Release(); }
            await using var registration = cancellationToken.Register(() => reply.TrySetCanceled(cancellationToken));
            return await reply.Task.ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        try
        {
            while (!_closing.IsCancellationRequested)
            {
                buffer.ResetWrittenCount();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer.GetMemory(64 * 1024), _closing.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // 回应关闭握手，宿主不必等超时才能放下这条连接。
                        await CloseQuietlyAsync().ConfigureAwait(false);
                        return;
                    }
                    buffer.Advance(result.Count);
                    if (buffer.WrittenCount > MaxMessageBytes) throw new InvalidDataException("宿主消息超过上限。");
                } while (!result.EndOfMessage);
                Dispatch(JsonSerializer.Deserialize<HostMessage>(buffer.WrittenSpan, HostProtocol.Json)
                         ?? throw new InvalidDataException("空的宿主消息。"));
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception e) { failure = e; }
        finally
        {
            Volatile.Write(ref _closed, true);
            var closed = new HostUnavailableException("与宿主的连接已断开。", failure);
            foreach (var pending in _pending.Values) pending.Reply.TrySetException(closed);
            _frames.Writer.TryComplete(failure is null ? null : closed);
        }
    }

    private void Dispatch(HostMessage message)
    {
        if (message.T == HostMessage.FrameKind && message.Frame is { } frame)
        {
            Interlocked.Increment(ref _framesDispatched);
            _frames.Writer.TryWrite(frame);
            return;
        }
        if (message.T != HostMessage.Response || message.Id is not { } id || !_pending.TryGetValue(id, out var pending)) return;
        if (message.Ok == true) pending.Reply.TrySetResult((message.Result ?? default, Volatile.Read(ref _framesDispatched)));
        else pending.Reply.TrySetException(new HostRequestException(pending.Op, message.Error ?? "宿主拒绝了请求。"));
    }

    private async Task CloseQuietlyAsync()
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await CloseQuietlyAsync().ConfigureAwait(false);
        _closing.Cancel();
        try { await _reader.ConfigureAwait(false); } catch { }
        _socket.Dispose();
        _closing.Dispose();
        _sendGate.Dispose();
    }
}

/// <summary>客户端按需拉起宿主：连不上就启动 <see cref="HostProtocol.ExecutableName"/>，等它写出端点。</summary>
public static class HostLauncher
{
    public const string ExecutableEnvironmentVariable = "FUFUCODE_HOST_EXE";

    /// <summary>环境变量指定的路径优先，其次是与当前程序同目录的宿主。</summary>
    public static string? FindExecutable()
    {
        var configured = Environment.GetEnvironmentVariable(ExecutableEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return Path.GetFullPath(configured);
        var fileName = HostProtocol.ExecutableName + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);
        var baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var local = Path.Combine(baseDir, fileName);
        if (File.Exists(local)) return local;

        // 安装拓扑：app\ / cli\ -> ..\host\，fui\<ver>\ -> ..\..\host\（支持 current.txt 版本目录与平铺）。
        var cursor = baseDir;
        for (var depth = 0; depth < 3; depth++)
        {
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent)) break;
            if (TryResolveHostDir(Path.Combine(parent, "host"), fileName) is { } installed)
                return installed;
            cursor = parent;
        }

        // 开发产物拓扑：artifacts/bin/<Project>/<config>/ -> artifacts/bin/FuFuCode.Daemon/<config>/
        var configName = Path.GetFileName(baseDir);
        var projectDir = Path.GetDirectoryName(baseDir);
        var binDir = projectDir is null ? null : Path.GetDirectoryName(projectDir);
        if (!string.IsNullOrEmpty(binDir) && !string.IsNullOrEmpty(configName))
        {
            var sibling = Path.Combine(binDir, "FuFuCode.Daemon", configName, fileName);
            if (File.Exists(sibling)) return sibling;
        }

        // 源码仓标准 bin/<Config>/<Tfm>/ 拓扑回退（方便直接 dotnet run 测试或 CLI 时定位 FumoHost）。
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) continue;
            var daemonBin = Path.Combine(dir.FullName, "src", "FuFuCode.Daemon", "bin");
            if (Directory.Exists(daemonBin))
            {
                foreach (var cfg in new[] { "Debug", "Release" })
                {
                    var candidate = Path.Combine(daemonBin, cfg, "net11.0", fileName);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            break;
        }
        return null;
    }

    /// <summary>
    /// 解析 <c>host/</c> 安装目录中的可执行入口，兼容三种布局：
    /// 1) Windows 原生 hostfxr 存根 <c>host/FumoHost.exe</c> + <c>current.txt</c> 指向 <c>versions/&lt;id&gt;/FumoHost.dll</c>；
    /// 2) <c>current.txt</c> 指向版本目录（<c>&lt;id&gt;</c> 或 <c>versions/&lt;id&gt;</c>），其下含 <c>FumoHost[.exe]</c>；
    /// 3) 平铺 <c>host/FumoHost[.exe]</c>。
    /// </summary>
    public static string? ResolveHostDirectory(string hostDir, string? executableFileName = null)
    {
        if (string.IsNullOrWhiteSpace(hostDir) || !Directory.Exists(hostDir)) return null;
        var fileName = string.IsNullOrWhiteSpace(executableFileName)
            ? HostProtocol.ExecutableName + (OperatingSystem.IsWindows() ? ".exe" : string.Empty)
            : executableFileName;
        var direct = Path.Combine(hostDir, fileName);
        var currentFile = Path.Combine(hostDir, "current.txt");
        if (File.Exists(currentFile))
        {
            try
            {
                var active = File.ReadAllText(currentFile).Trim();
                if (!string.IsNullOrWhiteSpace(active))
                {
                    var normalized = active.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    var target = Path.Combine(hostDir, normalized);
                    if (normalized.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        // host.c 原生存根在启动时自行读取 current.txt 并加载共享 cli\dotnet。
                        if (File.Exists(target) && File.Exists(direct)) return Path.GetFullPath(direct);
                    }
                    else
                    {
                        var versioned = Path.Combine(target, fileName);
                        if (File.Exists(versioned)) return Path.GetFullPath(versioned);
                        var underVersions = Path.Combine(hostDir, "versions", normalized, fileName);
                        if (File.Exists(underVersions)) return Path.GetFullPath(underVersions);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return File.Exists(direct) ? Path.GetFullPath(direct) : null;
    }

    private static string? TryResolveHostDir(string hostDir, string fileName) =>
        ResolveHostDirectory(hostDir, fileName);

    public static async Task<FumoHostClient> ConnectOrStartAsync(AppDataLayout layout, string clientName,
        string? executable = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        try { return await FumoHostClient.ConnectAsync(layout, clientName, cancellationToken).ConfigureAwait(false); }
        catch (HostUnavailableException) { }

        var path = executable ?? FindExecutable() ?? throw new HostUnavailableException("找不到 FumoHost 可执行文件。");
        using var process = Start(path, layout);
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await FumoHostClient.ConnectAsync(layout, clientName, cancellationToken).ConfigureAwait(false); }
            catch (HostUnavailableException) when (clock.Elapsed < limit)
            {
                // 另一个客户端抢先启动时，本进程拿不到单实例锁会退出；只要端点出现就能连上。
                if (process.HasExited && HostEndpointFile.Read(layout) is null && clock.Elapsed > TimeSpan.FromSeconds(2))
                    throw new HostUnavailableException($"FumoHost 启动后退出（退出码 {process.ExitCode}）。");
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>启动宿主进程：不重定向输出、不建窗口，环境变量随本进程继承。</summary>
    public static Process Start(string executable, AppDataLayout layout)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--app-data");
        info.ArgumentList.Add(layout.Root);
        return Process.Start(info) ?? throw new HostUnavailableException("无法启动 FumoHost。");
    }
}
