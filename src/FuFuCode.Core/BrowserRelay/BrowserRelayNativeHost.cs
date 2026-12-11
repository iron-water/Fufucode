using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// Chrome Native Messaging 标准输入/输出宿主（参照 OMP stdio 4 字节小端长度帧 + 分片重组）：
/// - Chrome 仅允许 AllowedOrigins 列表内的扩展通过 chrome.runtime.connectNative("sh.fufucode.browser") 唤起；
/// - 因此无需端口与 PIN，即可零配置列举本机 App / FUI / CLI 活跃宿主、读写工作区与会话树，
///   并在扩展侧栏独立打开/续接 FUMO 会话（含反向调用 agent.browser-use 操控标签页）。
/// </summary>
public sealed class BrowserRelayNativeHost : IAsyncDisposable
{
    private const int MaxInboundBytes = 1024 * 1024;
    private const int MaxChunkChars = 240 * 1024;
    private static readonly TimeSpan ReverseCommandTimeout = TimeSpan.FromSeconds(60);

    private readonly AppDataLayout _layout;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _reverseGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pendingReverse = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChunkBuffer> _inboundChunks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IAsyncDisposable> _sessionPumps = new(StringComparer.Ordinal);
    private readonly bool _autoStartHost;
    private readonly bool _allowHostPipe;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly SemaphoreSlim _hostResolveGate = new(1, 1);

    private PersistentSessionManager? _ownedManager;
    private ExtensionRuntime? _ownedExtensions;
    private BrowserRelaySessionService? _sessions;
    private BrowserRelayEndpoint? _hostEndpoint;
    private readonly NativeRelayBrowserBridge _reverseBridge;
    private Task? _extensionsStarted;
    private bool _closed;

    public BrowserRelayNativeHost(
        AppDataLayout layout,
        Stream? input = null,
        Stream? output = null,
        BrowserRelaySessionService? sessionService = null,
        bool autoStartHost = false)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _input = input ?? Console.OpenStandardInput();
        _output = output ?? Console.OpenStandardOutput();
        _reverseBridge = new NativeRelayBrowserBridge(this);
        _autoStartHost = autoStartHost;

        if (sessionService is not null)
        {
            _sessions = sessionService;
            _allowHostPipe = false;
        }
        else
        {
            _allowHostPipe = true;
        }
    }

    /// <summary>是否已回退创建进程内本地会话服务；直连 FumoHost 管道时为 false。</summary>
    public bool HasLocalSessionService => _sessions is not null;

    private BrowserRelaySessionService EnsureLocalSessions()
    {
        if (_sessions is { } existing) return existing;
        var manager = new PersistentSessionManager(_layout);
        manager.ClientName = "browser-relay";
        var extensions = new ExtensionRuntime(new() { DataRoot = _layout.Root });
        manager.BindKernel = (project, _) => extensions.Bind(new("cli", project.Path));
        _ownedExtensions = extensions;
        _ownedManager = manager;
        _sessions = new BrowserRelaySessionService(_layout, manager);
        return _sessions;
    }

    /// <summary>H7：优先连到同数据根下运行中的 FumoHost 统一浏览器网关（必要时按需拉起），避免再起一份会话管理器与扩展运行时。</summary>
    private async Task<BrowserRelayEndpoint?> TryResolveHostEndpointAsync(CancellationToken ct)
    {
        if (!_allowHostPipe) return null;
        var current = _hostEndpoint;
        if (current is not null)
        {
            var stillAlive = BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout)
                .FirstOrDefault(e => string.Equals(e.HostType, "host", StringComparison.OrdinalIgnoreCase) &&
                                     e.Pid == current.Pid && e.Port == current.Port);
            if (stillAlive is not null) return stillAlive;
            _hostEndpoint = null;
        }

        await _hostResolveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hostEndpoint is { } cached) return cached;
            var endpoint = FindHostRelayEndpoint();
            if (endpoint is null && _autoStartHost && HostLauncher.FindExecutable() is not null)
            {
                try
                {
                    await using var client = await HostLauncher.ConnectOrStartAsync(
                        _layout, "browser-native-host", timeout: TimeSpan.FromSeconds(10), cancellationToken: ct)
                        .ConfigureAwait(false);
                    endpoint = FindHostRelayEndpoint();
                }
                catch { }
            }
            _hostEndpoint = endpoint;
            return endpoint;
        }
        finally { _hostResolveGate.Release(); }
    }

    private BrowserRelayEndpoint? FindHostRelayEndpoint() =>
        BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout)
            .FirstOrDefault(e => string.Equals(e.HostType, "host", StringComparison.OrdinalIgnoreCase) &&
                                 e.Port > 0 && !string.IsNullOrWhiteSpace(e.Token));

    private async Task<JsonElement> ForwardHostHttpAsync(BrowserRelayEndpoint ep, HttpMethod method, string pathAndQuery,
        object? jsonBody, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, $"http://127.0.0.1:{ep.Port}{pathAndQuery}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.Token);
        if (jsonBody is not null)
        {
            var raw = jsonBody is string s ? s : JsonSerializer.Serialize(jsonBody);
            req.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        }
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = body;
            try
            {
                using var errDoc = JsonDocument.Parse(body);
                if (errDoc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                    errMsg = errEl.GetString() ?? body;
            }
            catch { }
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errMsg) ? $"宿主网关错误 ({(int)resp.StatusCode})" : errMsg);
        }
        return string.IsNullOrWhiteSpace(body) ? ToElement(new { ok = true }) : ParseRaw(body);
    }

    private async Task<JsonElement?> TryDispatchViaHostAsync(BrowserRelayEndpoint ep, string action, JsonElement p, CancellationToken ct)
    {
        switch (action)
        {
            case "workspaceTree":
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/workspace/tree", null, ct).ConfigureAwait(false);
            case "pastSessions":
            {
                var query = string.Empty;
                if (p.TryGetProperty("cwds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var cwds = arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!);
                    var joined = string.Join(';', cwds);
                    if (!string.IsNullOrEmpty(joined)) query = "?cwds=" + Uri.EscapeDataString(joined);
                }
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/sessions/past" + query, null, ct).ConfigureAwait(false);
            }
            case "registerProject":
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, "/api/projects",
                    new { path = ReadString(p, "path") ?? throw new ArgumentException("缺少 path。") }, ct).ConfigureAwait(false);
            case "createSession":
            {
                var el = await ForwardHostHttpAsync(ep, HttpMethod.Post, "/api/sessions", new
                {
                    project = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty,
                    backend = ReadString(p, "backend"),
                    name = ReadString(p, "name"),
                }, ct).ConfigureAwait(false);
                if (el.TryGetProperty("session", out var sess) && sess.TryGetProperty("id", out var sidEl) &&
                    sidEl.GetString() is { Length: > 0 } createdId)
                    await EnsureHostSubscribedAsync(ep, createdId, ct).ConfigureAwait(false);
                return el;
            }
            case "openSession" or "getSnapshot":
            {
                var sid = RequireSessionId(p);
                var el = await ForwardHostHttpAsync(ep, HttpMethod.Get, $"/api/sessions/{Uri.EscapeDataString(sid)}/snapshot", null, ct).ConfigureAwait(false);
                await EnsureHostSubscribedAsync(ep, sid, ct).ConfigureAwait(false);
                return el;
            }
            case "getEntries":
            {
                var sid = RequireSessionId(p);
                var before = ReadString(p, "before");
                var limit = p.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var l) ? l : 30;
                var q = $"?limit={limit}" + (string.IsNullOrEmpty(before) ? "" : "&before=" + Uri.EscapeDataString(before));
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, $"/api/sessions/{Uri.EscapeDataString(sid)}/entries{q}", null, ct).ConfigureAwait(false);
            }
            case "patchSession":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Patch, $"/api/sessions/{Uri.EscapeDataString(sid)}", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "forkSession":
            {
                var sid = RequireSessionId(p);
                var el = await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/fork",
                    new { entryId = ReadString(p, "entryId") }, ct).ConfigureAwait(false);
                if (el.TryGetProperty("session", out var sess) && sess.TryGetProperty("id", out var sidEl) &&
                    sidEl.GetString() is { Length: > 0 } forkedId)
                    await EnsureHostSubscribedAsync(ep, forkedId, ct).ConfigureAwait(false);
                return el;
            }
            case "deleteSession":
            {
                var sid = RequireSessionId(p);
                if (_sessionPumps.TryRemove(sid, out var pump))
                    await pump.DisposeAsync().ConfigureAwait(false);
                await ForwardHostHttpAsync(ep, HttpMethod.Delete, $"/api/sessions/{Uri.EscapeDataString(sid)}", null, ct).ConfigureAwait(false);
                return ToElement(new { ok = true, sessionId = sid });
            }
            case "prompt" or "steer":
            {
                var sid = RequireSessionId(p);
                await EnsureHostSubscribedAsync(ep, sid, ct).ConfigureAwait(false);
                var sub = action == "steer" ? "steer" : "prompt";
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/{sub}", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "stop":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/stop", "{}", ct).ConfigureAwait(false);
            }
            case "dequeueLast":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Delete, $"/api/sessions/{Uri.EscapeDataString(sid)}/queue/last", null, ct).ConfigureAwait(false);
            }
            case "getModels":
            {
                var sid = ReadString(p, "sessionId");
                var q = string.IsNullOrEmpty(sid) ? "" : "?sessionId=" + Uri.EscapeDataString(sid);
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/models" + q, null, ct).ConfigureAwait(false);
            }
            case "setModel":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/model", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "setThinking":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/thinking", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "setMode":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/mode", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "compact":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/compact", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "uiResponse":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/ui-response", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "collect":
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, "/api/extension/collect", p.GetRawText(), ct).ConfigureAwait(false);
            case "gitChanges":
            {
                var proj = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/git/changes?project=" + Uri.EscapeDataString(proj), null, ct).ConfigureAwait(false);
            }
            case "gitDiff":
            {
                var proj = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                var file = ReadString(p, "file") ?? ReadString(p, "relativePath") ?? ReadString(p, "filePath") ?? string.Empty;
                return await ForwardHostHttpAsync(ep, HttpMethod.Get,
                    $"/api/git/diff?project={Uri.EscapeDataString(proj)}&file={Uri.EscapeDataString(file)}", null, ct).ConfigureAwait(false);
            }
            default:
                return null;
        }
    }

    private async Task EnsureHostSubscribedAsync(BrowserRelayEndpoint ep, string sessionId, CancellationToken ct)
    {
        if (_sessionPumps.ContainsKey(sessionId)) return;
        var pump = new HostWebSocketPump(this, ep, sessionId);
        if (!_sessionPumps.TryAdd(sessionId, pump))
        {
            await pump.DisposeAsync().ConfigureAwait(false);
            return;
        }
        await pump.StartAsync(ct).ConfigureAwait(false);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new ConcurrentDictionary<long, Task>();
        long opCounter = 0;

        try
        {
            while (!linked.IsCancellationRequested)
            {
                var raw = await ReadFrameAsync(linked.Token).ConfigureAwait(false);
                if (raw is null)
                    break;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(raw);
                }
                catch
                {
                    continue;
                }

                var root = doc.RootElement.Clone();
                doc.Dispose();
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                if (root.TryGetProperty("t", out var typeEl) &&
                    string.Equals(typeEl.GetString(), "chunk", StringComparison.Ordinal))
                {
                    var reassembled = TryAppendChunk(root);
                    if (reassembled is null)
                        continue;
                    using var innerDoc = JsonDocument.Parse(reassembled);
                    root = innerDoc.RootElement.Clone();
                }

                // 反向命令回执直接唤醒对应等待者，避免阻塞调度循环
                if (IsAction(root, "reverseResult"))
                {
                    CompleteReverseCommand(root);
                    var reqId = ReadString(root, "id");
                    if (!string.IsNullOrEmpty(reqId))
                        _ = WriteEnvelopeAsync(new { id = reqId, ok = true, data = new { accepted = true } }, linked.Token);
                    continue;
                }

                var seqId = Interlocked.Increment(ref opCounter);
                var task = Task.Run(async () =>
                {
                    try
                    {
                        await HandleRequestAsync(root, linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        inFlight.TryRemove(seqId, out _);
                    }
                }, CancellationToken.None);
                inFlight[seqId] = task;
            }
        }
        finally
        {
            _closed = true;
            foreach (var pending in _pendingReverse.Values)
                pending.TrySetCanceled();
            _pendingReverse.Clear();
            if (!cancellationToken.IsCancellationRequested && !inFlight.IsEmpty)
            {
                try { await Task.WhenAll(inFlight.Values).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch { }
            }
            await linked.CancelAsync().ConfigureAwait(false);
            if (!inFlight.IsEmpty)
            {
                try { await Task.WhenAll(inFlight.Values).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private async Task HandleRequestAsync(JsonElement root, CancellationToken ct)
    {
        var reqId = ReadString(root, "id");
        var action = ReadString(root, "action") ?? string.Empty;
        var hasParams = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object;
        var pObj = hasParams ? p : root;

        try
        {
            var result = await DispatchActionAsync(action, pObj, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(reqId))
                await WriteResponseAsync(reqId, true, result, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!string.IsNullOrEmpty(reqId))
                await WriteResponseAsync(reqId, false, null, ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement?> DispatchActionAsync(string action, JsonElement p, CancellationToken ct)
    {
        switch (action)
        {
            case "ping":
            {
                var ep = await TryResolveHostEndpointAsync(ct).ConfigureAwait(false);
                return ToElement(new
                {
                    ok = true,
                    protocol = "fufucode-browser-relay-v1",
                    pid = Environment.ProcessId,
                    dataRoot = _layout.Root,
                    pipedToHost = ep is not null,
                    hostPort = ep?.Port
                });
            }

            case "listHosts":
            {
                _ = await TryResolveHostEndpointAsync(ct).ConfigureAwait(false);
                var endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout);
                return ToElement(new
                {
                    dataRoot = _layout.Root,
                    hosts = endpoints.Select(e => new
                    {
                        pid = e.Pid,
                        hostId = e.HostId,
                        hostType = e.HostType,
                        projectPath = e.ProjectPath,
                        projectName = e.ProjectName,
                        sessionId = e.SessionId,
                        sessionTitle = e.SessionTitle,
                        port = e.Port,
                        token = e.Token,
                        capabilities = e.Capabilities,
                        startedAtUtc = e.StartedAtUtc
                    }).ToArray()
                });
            }

            case "listInstalls":
            {
                var installsPath = BrowserRelayInstaller.InstallsJsonPath(_layout);
                JsonElement? installsDoc = null;
                if (File.Exists(installsPath))
                {
                    try
                    {
                        using var d = JsonDocument.Parse(File.ReadAllText(installsPath, Encoding.UTF8));
                        installsDoc = d.RootElement.Clone();
                    }
                    catch { }
                }
                var hostEp = await TryResolveHostEndpointAsync(ct).ConfigureAwait(false);
                var tree = hostEp is not null
                    ? await ForwardHostHttpAsync(hostEp, HttpMethod.Get, "/api/workspace/tree", null, ct).ConfigureAwait(false)
                    : ParseRaw(EnsureLocalSessions().WorkspaceTreeJson());
                return ToElement(new
                {
                    dataRoot = _layout.Root,
                    installs = installsDoc,
                    workspace = tree
                });
            }

            case "closeSession":
            {
                var sid = RequireSessionId(p);
                if (_sessionPumps.TryRemove(sid, out var pump))
                    await pump.DisposeAsync().ConfigureAwait(false);
                return ToElement(new { ok = true, sessionId = sid });
            }
        }

        if (await TryResolveHostEndpointAsync(ct).ConfigureAwait(false) is { } pipeEp)
        {
            var forwarded = await TryDispatchViaHostAsync(pipeEp, action, p, ct).ConfigureAwait(false);
            if (forwarded is not null) return forwarded;
        }

        var localSessions = EnsureLocalSessions();
        switch (action)
        {
            case "workspaceTree":
                return ParseRaw(localSessions.WorkspaceTreeJson());

            case "pastSessions":
            {
                List<string>? cwds = null;
                if (p.TryGetProperty("cwds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    cwds = arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
                return ParseRaw(localSessions.PastSessionsJson(cwds));
            }

            case "registerProject":
            {
                var path = ReadString(p, "path") ?? throw new ArgumentException("缺少 path。");
                return ParseRaw(localSessions.RegisterProjectJson(path));
            }

            case "createSession":
            {
                await EnsureExtensionsStartedAsync().ConfigureAwait(false);
                var project = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                var backend = ReadString(p, "backend");
                var name = ReadString(p, "name");
                var snapJson = await localSessions.CreateSessionJsonAsync(project, backend, name, ct).ConfigureAwait(false);
                var el = ParseRaw(snapJson);
                if (el.TryGetProperty("session", out var sess) && sess.TryGetProperty("id", out var sidEl) &&
                    sidEl.GetString() is { Length: > 0 } createdId)
                    await EnsureSubscribedAsync(createdId, ct).ConfigureAwait(false);
                return el;
            }

            case "openSession" or "getSnapshot":
            {
                await EnsureExtensionsStartedAsync().ConfigureAwait(false);
                var sid = RequireSessionId(p);
                var snapJson = await localSessions.GetSnapshotJsonAsync(sid, ct).ConfigureAwait(false);
                await EnsureSubscribedAsync(sid, ct).ConfigureAwait(false);
                return ParseRaw(snapJson);
            }

            case "getEntries":
            {
                var sid = RequireSessionId(p);
                var before = ReadString(p, "before");
                var limit = p.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var l) ? l : 30;
                return ParseRaw(await localSessions.GetEntriesJsonAsync(sid, before, limit, ct).ConfigureAwait(false));
            }

            case "patchSession":
            {
                var sid = RequireSessionId(p);
                var name = ReadString(p, "name");
                bool? archived = p.TryGetProperty("archived", out var archEl) && archEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? archEl.GetBoolean()
                    : null;
                return ParseRaw(await localSessions.PatchSessionJsonAsync(sid, name, archived, ct).ConfigureAwait(false));
            }

            case "forkSession":
            {
                await EnsureExtensionsStartedAsync().ConfigureAwait(false);
                var sid = RequireSessionId(p);
                var entryId = ReadString(p, "entryId");
                var snapJson = await localSessions.ForkSessionJsonAsync(sid, entryId, ct).ConfigureAwait(false);
                var el = ParseRaw(snapJson);
                if (el.TryGetProperty("session", out var sess) && sess.TryGetProperty("id", out var sidEl) &&
                    sidEl.GetString() is { Length: > 0 } forkedId)
                    await EnsureSubscribedAsync(forkedId, ct).ConfigureAwait(false);
                return el;
            }

            case "deleteSession":
            {
                var sid = RequireSessionId(p);
                if (_sessionPumps.TryRemove(sid, out var pump))
                    await pump.DisposeAsync().ConfigureAwait(false);
                await localSessions.DeleteSessionAsync(sid).ConfigureAwait(false);
                return ToElement(new { ok = true, sessionId = sid });
            }

            case "prompt" or "steer":
            {
                await EnsureExtensionsStartedAsync().ConfigureAwait(false);
                var sid = RequireSessionId(p);
                await EnsureSubscribedAsync(sid, ct).ConfigureAwait(false);
                var text = ReadString(p, "text") ?? string.Empty;
                var steer = action == "steer" || ReadBool(p, "steer");
                var followUp = ReadBool(p, "followUp");
                var images = ReadImages(p);
                await localSessions.SendPromptAsync(sid, text, images, steer, followUp, ct).ConfigureAwait(false);
                return ToElement(new { ok = true, accepted = true });
            }

            case "stop":
            {
                var sid = RequireSessionId(p);
                await localSessions.StopAsync(sid, ct).ConfigureAwait(false);
                return ToElement(new { ok = true });
            }

            case "dequeueLast":
            {
                var sid = RequireSessionId(p);
                return ParseRaw(await localSessions.DequeueLastJsonAsync(sid, ct).ConfigureAwait(false));
            }

            case "getModels":
            {
                var sid = ReadString(p, "sessionId");
                return ParseRaw(await localSessions.GetModelsJsonAsync(sid, ct).ConfigureAwait(false));
            }

            case "setModel":
            {
                var sid = RequireSessionId(p);
                var modelId = ReadString(p, "modelId") ?? throw new ArgumentException("缺少 modelId。");
                var provider = ReadString(p, "provider") ?? "fumo";
                return ParseRaw(await localSessions.SetModelJsonAsync(sid, provider, modelId, ct).ConfigureAwait(false));
            }

            case "setThinking":
            {
                var sid = RequireSessionId(p);
                var level = ReadString(p, "level") ?? "off";
                return ParseRaw(await localSessions.SetThinkingLevelJsonAsync(sid, level, ct).ConfigureAwait(false));
            }

            case "setMode":
            {
                var sid = RequireSessionId(p);
                var mode = ReadString(p, "mode") ?? "manual";
                return ParseRaw(await localSessions.SetExecutionModeJsonAsync(sid, mode, ct).ConfigureAwait(false));
            }

            case "compact":
            {
                var sid = RequireSessionId(p);
                var force = ReadBool(p, "force");
                return ParseRaw(await localSessions.CompactAsync(sid, force, ct).ConfigureAwait(false));
            }

            case "uiResponse":
            {
                var sid = RequireSessionId(p);
                var requestId = ReadString(p, "requestId") ?? ReadString(p, "approvalId") ?? string.Empty;
                var decision = ReadString(p, "decision");
                var value = ReadString(p, "value");
                var cancelled = ReadBool(p, "cancelled");
                return ParseRaw(await localSessions.RespondUiJsonAsync(sid, requestId, decision, value, cancelled, ct).ConfigureAwait(false));
            }

            case "gitChanges":
            {
                var project = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                return ParseRaw(await localSessions.GetGitChangesJsonAsync(project, ct).ConfigureAwait(false));
            }

            case "gitDiff":
            {
                var project = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                var filePath = ReadString(p, "file") ?? ReadString(p, "relativePath") ?? ReadString(p, "filePath") ?? string.Empty;
                return ParseRaw(await localSessions.GetGitDiffJsonAsync(project, filePath, ct).ConfigureAwait(false));
            }

            default:
                throw new InvalidOperationException($"未知的 Native Messaging 动作：{action}");
        }
    }

    /// <summary>首次需要会话时启动扩展；激活失败记在扩展状态里，不阻断基本会话。</summary>
    private Task EnsureExtensionsStartedAsync()
    {
        if (_ownedExtensions is not { } extensions) return Task.CompletedTask;
        return LazyInitializer.EnsureInitialized(ref _extensionsStarted, async () =>
        {
            await extensions.ProvideAsync<ExternalBrowserBridge>(_reverseBridge).ConfigureAwait(false);
            await extensions.StartAsync(null).ConfigureAwait(false);
        });
    }

    private async Task EnsureSubscribedAsync(string sessionId, CancellationToken ct)
    {
        if (_sessionPumps.ContainsKey(sessionId)) return;
        var (_, _, live, sub) = await EnsureLocalSessions().SubscribeSessionAsync(sessionId, null, ct).ConfigureAwait(false);
        var pump = new SessionPump(this, sessionId, live, sub);
        if (!_sessionPumps.TryAdd(sessionId, pump))
        {
            await pump.DisposeAsync().ConfigureAwait(false);
            return;
        }
        pump.Start();
    }

    internal async Task<string> DispatchReverseCommandAsync(string action, string argumentsJson, CancellationToken ct)
    {
        if (_closed)
            return JsonSerializer.Serialize(new { ok = false, error = "Chrome 扩展 Native Messaging 通道已关闭。" });

        await _reverseGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var reqId = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingReverse[reqId] = tcs;
            try
            {
                JsonElement argsEl;
                try
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
                    argsEl = doc.RootElement.Clone();
                }
                catch
                {
                    argsEl = ToElement(new { raw = argumentsJson });
                }

                await WriteEnvelopeAsync(new
                {
                    t = "reverseCommand",
                    id = reqId,
                    action,
                    arguments = argsEl
                }, ct).ConfigureAwait(false);

                var requestedMs = argsEl.ValueKind == JsonValueKind.Object &&
                                  argsEl.TryGetProperty("timeoutMs", out var tEl) &&
                                  tEl.TryGetInt32(out var ms) ? ms : 0;
                var cmdTimeout = TimeSpan.FromMilliseconds(Math.Clamp(requestedMs > 0 ? requestedMs + 10_000 : (int)ReverseCommandTimeout.TotalMilliseconds, 60_000, 120_000));
                using var timeout = new CancellationTokenSource(cmdTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                return await tcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _pendingReverse.TryRemove(reqId, out _);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return JsonSerializer.Serialize(new { ok = false, error = "等待 Chrome 扩展执行超时。" });
        }
        finally
        {
            _reverseGate.Release();
        }
    }

    private void CompleteReverseCommand(JsonElement root)
    {
        var hasP = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object;
        var src = hasP ? p : root;
        var targetId = ReadString(src, "requestId") ?? ReadString(src, "commandId") ?? ReadString(root, "commandId");
        if (string.IsNullOrWhiteSpace(targetId) || !_pendingReverse.TryRemove(targetId, out var tcs))
            return;

        string payload;
        if (src.TryGetProperty("result", out var resEl))
            payload = resEl.ValueKind == JsonValueKind.String ? (resEl.GetString() ?? "{}") : resEl.GetRawText();
        else
            payload = src.GetRawText();
        tcs.TrySetResult(payload);
    }

    private string? TryAppendChunk(JsonElement chunk)
    {
        var chunkId = ReadString(chunk, "id");
        var data = ReadString(chunk, "data");
        var index = chunk.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var idx) ? idx : 0;
        var last = chunk.TryGetProperty("last", out var lastEl) && lastEl.ValueKind == JsonValueKind.True;
        if (string.IsNullOrEmpty(chunkId) || data is null)
            return null;

        var buf = _inboundChunks.GetOrAdd(chunkId, _ => new ChunkBuffer());
        lock (buf)
        {
            if (buf.TotalChars + data.Length > 16 * 1024 * 1024)
            {
                _inboundChunks.TryRemove(chunkId, out _);
                return null;
            }
            buf.Parts[index] = data;
            buf.TotalChars += data.Length;
            if (!last)
                return null;
            var merged = new StringBuilder(buf.TotalChars);
            foreach (var part in buf.Parts.OrderBy(kv => kv.Key))
                merged.Append(part.Value);
            _inboundChunks.TryRemove(chunkId, out _);
            return merged.ToString();
        }
    }

    private async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await _input.ReadAsync(lenBuf.AsMemory(read, 4 - read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return null;
                throw new EndOfStreamException("Native Messaging 输入流意外结束。");
            }
            read += n;
        }
        var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > MaxInboundBytes)
            throw new InvalidDataException($"非法 Native Messaging 帧长度：{len}");

        var payload = new byte[len];
        var total = 0;
        while (total < len)
        {
            var n = await _input.ReadAsync(payload.AsMemory(total, len - total), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Native Messaging 负载不完整。");
            total += n;
        }
        return payload;
    }

    private Task WriteResponseAsync(string id, bool ok, JsonElement? data, string? error, CancellationToken ct)
    {
        var node = new JsonObject
        {
            ["id"] = id,
            ["ok"] = ok
        };
        if (data is { } d) node["data"] = JsonNode.Parse(d.GetRawText());
        if (!string.IsNullOrEmpty(error)) node["error"] = error;
        return WriteRawJsonAsync(node.ToJsonString(), ct);
    }

    private Task WriteEnvelopeAsync(object envelope, CancellationToken ct) =>
        WriteRawJsonAsync(JsonSerializer.Serialize(envelope), ct);

    private async Task WriteRawJsonAsync(string json, CancellationToken ct)
    {
        var rawBytes = Encoding.UTF8.GetBytes(json);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (rawBytes.Length <= 768 * 1024)
            {
                await WriteNativePacketLockedAsync(rawBytes, ct).ConfigureAwait(false);
                return;
            }

            // 超过 Chrome 1MB Native Messaging 单帧上限时按安全边界分片发送
            var chunkId = Guid.NewGuid().ToString("N");
            var offset = 0;
            var index = 0;
            while (offset < json.Length)
            {
                var take = Math.Min(MaxChunkChars, json.Length - offset);
                if (offset + take < json.Length && char.IsHighSurrogate(json[offset + take - 1]))
                    take--;
                if (take <= 0) take = Math.Min(2, json.Length - offset);
                var slice = json.Substring(offset, take);
                offset += take;
                var last = offset >= json.Length;
                var chunkJson = JsonSerializer.Serialize(new
                {
                    t = "chunk",
                    id = chunkId,
                    index,
                    data = slice,
                    last
                });
                index++;
                await WriteNativePacketLockedAsync(Encoding.UTF8.GetBytes(chunkJson), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteNativePacketLockedAsync(byte[] payload, CancellationToken ct)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await _output.WriteAsync(header, ct).ConfigureAwait(false);
        await _output.WriteAsync(payload, ct).ConfigureAwait(false);
        await _output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string RequireSessionId(JsonElement p) =>
        ReadString(p, "sessionId") ?? throw new ArgumentException("缺少 sessionId。");

    private static bool IsAction(JsonElement root, string expected) =>
        root.TryGetProperty("action", out var a) &&
        string.Equals(a.GetString(), expected, StringComparison.Ordinal);

    private static string? ReadString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(prop, out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(prop, out var el) &&
        el.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<ChatImage>? ReadImages(JsonElement obj)
    {
        if (!obj.TryGetProperty("images", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<ChatImage>();
        foreach (var item in arr.EnumerateArray())
        {
            var data = ReadString(item, "data");
            var mime = ReadString(item, "mimeType") ?? "image/png";
            if (!string.IsNullOrWhiteSpace(data))
                list.Add(new ChatImage(data, mime));
        }
        return list.Count == 0 ? null : list;
    }

    private static JsonElement ParseRaw(string json)
    {
        using var d = JsonDocument.Parse(json);
        return d.RootElement.Clone();
    }

    private static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value);

    public async ValueTask DisposeAsync()
    {
        _closed = true;
        foreach (var pump in _sessionPumps.Values)
            await pump.DisposeAsync().ConfigureAwait(false);
        _sessionPumps.Clear();
        if (_sessions is not null)
            await _sessions.DisposeAsync().ConfigureAwait(false);
        if (_ownedExtensions is not null)
            await _ownedExtensions.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
        _hostResolveGate.Dispose();
        _writeLock.Dispose();
        _reverseGate.Dispose();
    }

    private sealed class ChunkBuffer
    {
        public Dictionary<int, string> Parts { get; } = new();
        public int TotalChars { get; set; }
    }

    private sealed class SessionPump(
        BrowserRelayNativeHost host,
        string sessionId,
        ChannelReader<BrowserRelayStreamFrame> reader,
        IDisposable subscription) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        public void Start()
        {
            _loop = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                    {
                        await host.WriteEnvelopeAsync(new
                        {
                            t = "relayEvent",
                            sessionId,
                            seq = frame.Seq,
                            eventType = frame.Type,
                            payload = frame.Payload,
                            timestampUtc = frame.TimestampUtc
                        }, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch { }
            }, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            subscription.Dispose();
            if (_loop is not null)
            {
                try { await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch { }
            }
            _cts.Dispose();
        }
    }

    private sealed class HostWebSocketPump(
        BrowserRelayNativeHost host,
        BrowserRelayEndpoint endpoint,
        string sessionId) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly ClientWebSocket _ws = new();
        private Task? _loop;

        public async Task StartAsync(CancellationToken ct)
        {
            _ws.Options.SetRequestHeader("Authorization", "Bearer " + endpoint.Token);
            try
            {
                await _ws.ConnectAsync(
                    new Uri($"ws://127.0.0.1:{endpoint.Port}/api/sessions/{Uri.EscapeDataString(sessionId)}/events"),
                    ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            _loop = Task.Run(ReadLoopAsync, CancellationToken.None);
        }

        private async Task ReadLoopAsync()
        {
            var buf = new byte[16 * 1024];
            var ms = new MemoryStream();
            try
            {
                while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await _ws.ReceiveAsync(buf, _cts.Token).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);

                    var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    using var doc = JsonDocument.Parse(raw);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var eventType = root.TryGetProperty("t", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                    if (eventType == "snapshot") continue;
                    var seq = root.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var s) ? s : 0L;
                    var payload = root.TryGetProperty("payload", out var pEl) ? pEl.Clone() : ToElement(new { });
                    var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetDateTimeOffset(out var dto) ? dto : DateTimeOffset.UtcNow;
                    await host.WriteEnvelopeAsync(new
                    {
                        t = "relayEvent",
                        sessionId,
                        seq,
                        eventType,
                        payload,
                        timestampUtc = ts
                    }, _cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            if (_loop is not null)
            {
                try { await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch { }
            }
            _ws.Dispose();
            _cts.Dispose();
        }
    }

    private sealed class NativeRelayBrowserBridge(BrowserRelayNativeHost host) : ExternalBrowserBridge
    {
        public override bool IsConnected => !host._closed;
        public override string? LastPageHost => null;

        public override Task<string> ExecuteAsync(string action, string argumentsJson, CancellationToken cancellationToken = default) =>
            host.DispatchReverseCommandAsync(action, argumentsJson, cancellationToken);
    }
}
