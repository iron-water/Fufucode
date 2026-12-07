using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Fufucode.Daemon.Tests;

/// <summary>
/// 本机 OpenAI Chat Completions 兼容端点：流式请求按 <see cref="Chunks"/> 逐段回 SSE，
/// 第一段之后等 <see cref="Hold"/>（若设置）再继续，用来制造「回合进行中」的窗口。
/// </summary>
internal sealed class FakeModelServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _requests;
    private int _calls;

    public FakeModelServer()
    {
        Port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public int Port { get; }

    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";

    public IReadOnlyList<string> Chunks { get; set; } = ["Hello", " ", "world"];

    /// <summary>非 null 时，流式回复发出第一段后等它完成。</summary>
    public Task? Hold { get; set; }

    /// <summary>第一段已发出的信号（每个流式请求重置一次）。</summary>
    public TaskCompletionSource FirstChunkSent { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int StreamingRequests => Volatile.Read(ref _requests);

    /// <summary>非空时，下一个流式请求回一个工具调用（名称、JSON 参数）而不是文本。</summary>
    public ConcurrentQueue<(string Name, string Arguments)> ToolCalls { get; } = new();

    /// <summary>收到的流式请求体，按到达顺序。</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var response = context.Response;
            if (context.Request.Url?.AbsolutePath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) != true)
            {
                await WriteJsonAsync(response, """{"data":[{"id":"main-chat-model"}]}""");
                return;
            }
            using var request = JsonDocument.Parse(body);
            if (!request.RootElement.TryGetProperty("stream", out var stream) || stream.ValueKind != JsonValueKind.True)
            {
                await WriteJsonAsync(response, JsonSerializer.Serialize(new
                {
                    id = "c0", @object = "chat.completion",
                    choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = string.Concat(Chunks) } } },
                }));
                return;
            }
            Interlocked.Increment(ref _requests);
            Requests.Enqueue(body);
            response.StatusCode = 200;
            response.ContentType = "text/event-stream";
            response.SendChunked = true;
            var output = response.OutputStream;
            if (ToolCalls.TryDequeue(out var call))
            {
                var id = "call_" + Interlocked.Increment(ref _calls);
                await SendAsync(output, new
                {
                    id = "c1", @object = "chat.completion.chunk",
                    choices = new[] { new { index = 0, delta = new { role = "assistant", tool_calls = new[]
                    {
                        new { index = 0, id, type = "function", function = new { name = call.Name, arguments = call.Arguments } },
                    } } } },
                });
                await SendAsync(output, new
                {
                    id = "c1", @object = "chat.completion.chunk",
                    choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } },
                    usage = new { prompt_tokens = 12, completion_tokens = 1, total_tokens = 13 },
                });
                await output.WriteAsync("data: [DONE]\n\n"u8.ToArray());
                await output.FlushAsync();
                response.Close();
                return;
            }
            for (var i = 0; i < Chunks.Count; i++)
            {
                var delta = i == 0 ? (object)new { role = "assistant", content = Chunks[i] } : new { content = Chunks[i] };
                await SendAsync(output, new { id = "c1", @object = "chat.completion.chunk", choices = new[] { new { index = 0, delta } } });
                if (i == 0)
                {
                    FirstChunkSent.TrySetResult();
                    if (Hold is { } hold) await hold;
                }
            }
            await SendAsync(output, new
            {
                id = "c1", @object = "chat.completion.chunk",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 12, completion_tokens = Chunks.Count, total_tokens = 12 + Chunks.Count },
            });
            await output.WriteAsync("data: [DONE]\n\n"u8.ToArray());
            await output.FlushAsync();
            response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }
    }

    public void ResetFirstChunk() => FirstChunkSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task SendAsync(Stream output, object chunk)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(chunk) + "\n\n"));
        await output.FlushAsync();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = 200;
        response.ContentType = "application/json";
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Close();
        try { await _loop; } catch { }
    }
}
