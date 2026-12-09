using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core.Extensions;

namespace Fufucode.Core.BrowserRelay;

/// <summary>
/// 无 UI 依赖的统一浏览器与远程控制网关（纯 BCL TcpListener + RFC 6455 WebSocket）：
/// 1) 兼容旧版 /api/status, /api/pair, /api/extension/handshake, /api/next, /api/result, /api/extension/collect；
/// 2) 提供跨端远程会话树、真增量 seq 流、全 4 类扩展 UI、只读 Git Diff 与反向 Browser-Use WebSocket；
/// 3) 可被 App、FUI 与无头 CLI 平级挂载。
/// </summary>
public sealed class BrowserRelayServer : ExternalBrowserBridge, IAsyncDisposable
{
    private static readonly TimeSpan ConnectedWindow = TimeSpan.FromSeconds(25);
    private const int MaxBodyBytes = 10 * 1024 * 1024;

    private readonly AppDataLayout _layout;
    private readonly BrowserRelayDeviceStore _devices;
    private readonly BrowserRelaySessionService? _sessions;
    private readonly Channel<ReverseCommand> _outbox = Channel.CreateUnbounded<ReverseCommand>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, WebSocket> _reverseSockets = new();
    private readonly ConcurrentDictionary<Guid, string> _socketBrowserIds = new();
    private readonly ConcurrentDictionary<string, BrowserClientState> _browsers = new(StringComparer.Ordinal);
    private readonly Lock _claimGate = new();
    private readonly SemaphoreSlim _executeGate = new(1, 1);

    private sealed class BrowserClientState(string browserId)
    {
        public string BrowserId { get; } = browserId;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Lock Sync { get; } = new();
        public Guid? SocketId;
        public string? BrowserName;
        public string? BrowserVersion;
        public string? ActiveUrl;
        public string? LastHost;
        public int TabCount;
        public string[] Capabilities = [];
        public DateTimeOffset LastHandshakeUtc = DateTimeOffset.MinValue;
        public DateTimeOffset LastSeenUtc = DateTimeOffset.MinValue;
        public string? ClaimedByAgent;
    }

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private IPAddress _bindAddress = IPAddress.Loopback;
    private readonly HashSet<string> _allowedOrigins = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset _lastSeenUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHandshakeUtc = DateTimeOffset.MinValue;
    private string? _lastHost;
    private string? _lastUrl;
    private string? _lastError;
    private string? _clientId;
    private string? _browserName;
    private string? _browserVersion;
    private int _tabCount;
    private string[] _capabilities = [];

    public BrowserRelayServer(
        AppDataLayout layout,
        BrowserRelayDeviceStore devices,
        BrowserRelaySessionService? sessions = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _sessions = sessions;
    }

    public event Action? StatusChanged;
    public event Action<string, string, JsonElement>? ReverseTelemetryReceived;

    public BrowserRelayDeviceStore Devices => _devices;
    public BrowserRelaySessionService? Sessions => _sessions;
    public int Port { get; private set; }
    public bool Running => _listener is not null;
    public bool HasWebSocketExtension => !_reverseSockets.IsEmpty;

    public override bool IsConnected => Running &&
        (_reverseSockets.IsEmpty is false ||
         (_lastHandshakeUtc != DateTimeOffset.MinValue &&
          DateTimeOffset.UtcNow - _lastHandshakeUtc < ConnectedWindow &&
          DateTimeOffset.UtcNow - _lastSeenUtc < ConnectedWindow));

    public override string? LastPageHost => _lastHost;

    public BrowserRelayStatusSnapshot Status => new(
        Running,
        Port,
        IsConnected,
        _lastSeenUtc == DateTimeOffset.MinValue ? null : _lastSeenUtc,
        _lastError,
        _clientId,
        _browserName,
        _browserVersion,
        _lastUrl,
        _tabCount,
        _capabilities,
        _lastHandshakeUtc != DateTimeOffset.MinValue && DateTimeOffset.UtcNow - _lastHandshakeUtc < ConnectedWindow,
        !_reverseSockets.IsEmpty);

    /// <summary>当前仍在线（WS 打开或握手未过期）的全部浏览器实例。</summary>
    public IReadOnlyList<BrowserRelayClientInfo> ConnectedBrowsers
    {
        get
        {
            if (!Running) return [];
            var now = DateTimeOffset.UtcNow;
            var list = new List<BrowserRelayClientInfo>();
            foreach (var state in _browsers.Values)
            {
                if (!IsBrowserAlive(state, now, out var wsConnected)) continue;
                string? claimed;
                lock (_claimGate) claimed = state.ClaimedByAgent;
                lock (state.Sync)
                {
                    list.Add(new BrowserRelayClientInfo(
                        state.BrowserId,
                        state.BrowserName,
                        state.BrowserVersion,
                        state.ActiveUrl,
                        state.LastHost,
                        state.TabCount,
                        state.Capabilities,
                        state.LastSeenUtc,
                        wsConnected,
                        claimed));
                }
            }
            list.Sort((a, b) => string.Compare(a.BrowserId, b.BrowserId, StringComparison.Ordinal));
            return list;
        }
    }

    /// <summary>为单个 agent 独占认领一个在线浏览器（同浏览器内靠标签页隔离；冲突返回 null）。</summary>
    public string? ClaimBrowser(string agentId, string? preferredBrowserId = null)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            throw new ArgumentException("agentId 不能为空。", nameof(agentId));
        var owner = agentId.Trim();
        var now = DateTimeOffset.UtcNow;
        lock (_claimGate)
        {
            foreach (var entry in _browsers.Values)
            {
                if (entry.ClaimedByAgent is not null && !IsBrowserAlive(entry, now, out _))
                    entry.ClaimedByAgent = null;
            }

            if (!string.IsNullOrWhiteSpace(preferredBrowserId))
            {
                var desired = preferredBrowserId.Trim();
                if (!_browsers.TryGetValue(desired, out var target) || !IsBrowserAlive(target, now, out _))
                    return null;
                if (target.ClaimedByAgent is not null && !string.Equals(target.ClaimedByAgent, owner, StringComparison.Ordinal))
                    return null;
                foreach (var entry in _browsers.Values)
                {
                    if (!ReferenceEquals(entry, target) && string.Equals(entry.ClaimedByAgent, owner, StringComparison.Ordinal))
                        entry.ClaimedByAgent = null;
                }
                target.ClaimedByAgent = owner;
                return target.BrowserId;
            }

            foreach (var entry in _browsers.Values)
            {
                if (string.Equals(entry.ClaimedByAgent, owner, StringComparison.Ordinal) && IsBrowserAlive(entry, now, out _))
                    return entry.BrowserId;
            }

            BrowserClientState? best = null;
            var bestWs = false;
            foreach (var entry in _browsers.Values)
            {
                if (entry.ClaimedByAgent is not null) continue;
                if (!IsBrowserAlive(entry, now, out var wsConnected)) continue;
                if (best is null || (wsConnected && !bestWs) ||
                    (wsConnected == bestWs && string.Compare(entry.BrowserId, best.BrowserId, StringComparison.Ordinal) < 0))
                {
                    best = entry;
                    bestWs = wsConnected;
                }
            }
            if (best is null) return null;
            best.ClaimedByAgent = owner;
            return best.BrowserId;
        }
    }

    /// <summary>释放指定 agent 占用的浏览器。</summary>
    public bool ReleaseBrowser(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return false;
        var owner = agentId.Trim();
        var released = false;
        lock (_claimGate)
        {
            foreach (var entry in _browsers.Values)
            {
                if (string.Equals(entry.ClaimedByAgent, owner, StringComparison.Ordinal))
                {
                    entry.ClaimedByAgent = null;
                    released = true;
                }
            }
        }
        return released;
    }

    /// <summary>查询指定 agent 当前认领且仍在线的浏览器 ID。</summary>
    public string? GetClaimedBrowser(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return null;
        var owner = agentId.Trim();
        var now = DateTimeOffset.UtcNow;
        lock (_claimGate)
        {
            foreach (var entry in _browsers.Values)
            {
                if (string.Equals(entry.ClaimedByAgent, owner, StringComparison.Ordinal))
                {
                    if (IsBrowserAlive(entry, now, out _)) return entry.BrowserId;
                    entry.ClaimedByAgent = null;
                }
            }
        }
        return null;
    }

    private bool IsBrowserAlive(BrowserClientState state, DateTimeOffset now, out bool wsConnected)
    {
        Guid? sid;
        DateTimeOffset lastHandshake;
        DateTimeOffset lastSeen;
        lock (state.Sync)
        {
            sid = state.SocketId;
            lastHandshake = state.LastHandshakeUtc;
            lastSeen = state.LastSeenUtc;
        }
        wsConnected = sid is { } g && _reverseSockets.TryGetValue(g, out var ws) && ws.State == WebSocketState.Open;
        if (wsConnected) return true;
        return lastHandshake != DateTimeOffset.MinValue &&
               now - lastHandshake < ConnectedWindow &&
               now - lastSeen < ConnectedWindow;
    }

    private static string? ReadBrowserUrl(BrowserClientState state)
    {
        lock (state.Sync) return state.ActiveUrl;
    }

    public Func<bool>? IsExternalBrowserEnabled { get; set; }
    public Func<string?, string>? SitePermissionEvaluator { get; set; }
    public Func<bool>? AllowEvaluate { get; set; }
    public Func<string>? ScreenshotPolicy { get; set; }
    public Func<string?>? ApprovalOwnerResolver { get; set; }
    public Func<string?>? ExecutionModeResolver { get; set; }
    public Func<BrowserRelayCollectRequest, Task<string>>? CollectHandler { get; set; }
    public Func<BrowserRelayApprovalRequest, CancellationToken, Task<bool>>? ApprovalHandler { get; set; }

    public void AddAllowedOrigin(string origin)
    {
        if (!string.IsNullOrWhiteSpace(origin))
            _allowedOrigins.Add(origin.Trim().TrimEnd('/'));
    }

    public async Task<bool> StartAsync(int preferredPort = 54321, IPAddress? bindAddress = null, bool fallbackRandomPort = true)
    {
        await StopAsync().ConfigureAwait(false);
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        var cts = new CancellationTokenSource();
        var port = preferredPort == 0 || preferredPort is >= 1024 and <= 65535 ? preferredPort : 54321;
        try
        {
            var listener = new TcpListener(_bindAddress, port);
            listener.Start();
            StartListener(listener, cts);
            return true;
        }
        catch (SocketException) when (fallbackRandomPort && port != 0)
        {
            try
            {
                var fallback = new TcpListener(_bindAddress, 0);
                fallback.Start();
                StartListener(fallback, cts);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                cts.Dispose();
                _lastError = "无法启动浏览器网关：" + ex.Message;
                StatusChanged?.Invoke();
                return false;
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            cts.Dispose();
            _lastError = "无法启动浏览器网关：" + ex.Message;
            StatusChanged?.Invoke();
            return false;
        }
    }

    private void StartListener(TcpListener listener, CancellationTokenSource cts)
    {
        _listener = listener;
        _cts = cts;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _lastError = null;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, cts.Token), cts.Token);
        StatusChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var listener = _listener;
        _cts = null;
        _listener = null;
        Port = 0;
        _lastSeenUtc = DateTimeOffset.MinValue;
        _lastHandshakeUtc = DateTimeOffset.MinValue;
        _clientId = null;
        _browserName = null;
        _browserVersion = null;
        _lastUrl = null;
        _lastHost = null;
        _tabCount = 0;
        _capabilities = [];
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { listener?.Stop(); } catch (SocketException) { }
        foreach (var pending in _pending.Values) pending.TrySetResult(Error("外部浏览器桥已停止。"));
        _pending.Clear();
        foreach (var ws in _reverseSockets.Values)
        {
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None).ConfigureAwait(false); }
            catch { }
            ws.Dispose();
        }
        _reverseSockets.Clear();
        _socketBrowserIds.Clear();
        lock (_claimGate)
        {
            foreach (var state in _browsers.Values) state.ClaimedByAgent = null;
        }
        _browsers.Clear();
        if (_acceptLoop is { } loop)
        {
            try { await loop.ConfigureAwait(false); } catch { }
            _acceptLoop = null;
        }
        cts?.Dispose();
        StatusChanged?.Invoke();
    }

    public override Task<string> ExecuteAsync(string action, string argumentsJson,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(action, argumentsJson, browserId: null, agentId: null, cancellationToken);

    /// <summary>向指定浏览器（或指定 agent 已认领浏览器）派发命令；不同浏览器并发执行，同浏览器串行。</summary>
    public async Task<string> ExecuteAsync(string action, string argumentsJson,
        string? browserId, string? agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsExternalBrowserEnabled is { } enabled && !enabled())
            return Error("外部浏览器控制未开启。");
        if (!IsConnected)
            return Error("设备浏览器扩展未连接或握手已失效。");
        if (string.IsNullOrWhiteSpace(action))
            return Error("缺少 action。");

        BrowserClientState? target = null;
        var now = DateTimeOffset.UtcNow;
        var normalizedAgent = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        if (!string.IsNullOrWhiteSpace(browserId))
        {
            var desired = browserId.Trim();
            if (!_browsers.TryGetValue(desired, out target) || !IsBrowserAlive(target, now, out _))
                return Error($"指定浏览器 {desired} 未连接或握手已失效。");
            lock (_claimGate)
            {
                if (target.ClaimedByAgent is { Length: > 0 } owner &&
                    !string.Equals(owner, normalizedAgent, StringComparison.Ordinal))
                    return Error($"浏览器 {target.BrowserId} 正被代理 {owner} 占用。");
            }
        }
        else if (normalizedAgent is not null && GetClaimedBrowser(normalizedAgent) is { } claimedId &&
                 _browsers.TryGetValue(claimedId, out var claimed))
        {
            target = claimed;
        }

        var args = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(args); }
        catch (JsonException err) { return Error("动作参数不是合法 JSON：" + err.Message); }
        using var parsedScope = parsed;
        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            return Error("动作参数必须是 JSON 对象。");

        // 剥离任何外部注入的控制与确认标记
        args = JsonSerializer.Serialize(parsed.RootElement.EnumerateObject()
            .Where(p => p.Name is not ("confirmed" or "__confirmed" or "__owner" or "__preApproved"))
            .ToDictionary(p => p.Name, p => p.Value));

        var targetUrl = ReadString(args, "url");
        var sourceUrl = target is not null ? ReadBrowserUrl(target) : _lastUrl;
        var sourceClient = target is not null ? target.BrowserId : _clientId;
        var address = !string.IsNullOrWhiteSpace(targetUrl) ? targetUrl : sourceUrl;
        var gate = target is not null ? target.Gate : _executeGate;
        var requestedTimeoutMs = ReadInt(args, "timeoutMs");
        var commandTimeoutMs = Math.Clamp(requestedTimeoutMs > 0 ? requestedTimeoutMs + 10_000 : 45_000, 45_000, 120_000);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts?.Token ?? CancellationToken.None);
        lifetime.CancelAfter(TimeSpan.FromMilliseconds(commandTimeoutMs + 30_000));
        var token = lifetime.Token;

        string? Denial()
        {
            token.ThrowIfCancellationRequested();
            if (IsExternalBrowserEnabled is { } chk && !chk()) return "外部浏览器控制已关闭。";
            var perm = SitePermissionEvaluator?.Invoke(address) ?? "approval";
            if (perm == "block") return "站点权限为“禁止访问”。";
            if (target is not null)
            {
                if (!Running || !IsBrowserAlive(target, DateTimeOffset.UtcNow, out _))
                    return "设备浏览器页面或连接已改变，请重新请求。";
                if (sourceUrl is not null && ReadBrowserUrl(target) != sourceUrl)
                    return "设备浏览器页面或连接已改变，请重新请求。";
                lock (_claimGate)
                {
                    if (target.ClaimedByAgent is { Length: > 0 } owner &&
                        !string.Equals(owner, normalizedAgent, StringComparison.Ordinal))
                        return $"浏览器 {target.BrowserId} 正被代理 {owner} 占用。";
                }
            }
            else if (!IsConnected || (_clientId != sourceClient && sourceClient is not null) || (_lastUrl != sourceUrl && sourceUrl is not null))
            {
                return "设备浏览器页面或连接已改变，请重新请求。";
            }
            if ((string.Equals(action, ExternalBrowserActions.Evaluate, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(action, ExternalBrowserActions.Cdp, StringComparison.OrdinalIgnoreCase)) &&
                AllowEvaluate?.Invoke() == false)
                return "完整 CDP 访问权限未开启，不能执行底层 CDP 或任意 JavaScript。";
            if (string.Equals(action, ExternalBrowserActions.Screenshot, StringComparison.OrdinalIgnoreCase) &&
                ScreenshotPolicy?.Invoke() == "never")
                return "截图策略为“从不”。";
            return null;
        }

        async Task<bool> ApproveAsync(string desc, bool isEscalation = false)
        {
            if (ApprovalHandler is null) return false;
            try
            {
                return await ApprovalHandler(new BrowserRelayApprovalRequest(desc, HostOf(address) ?? "设备浏览器", address ?? string.Empty, isEscalation), token)
                    .WaitAsync(token).ConfigureAwait(false) && !token.IsCancellationRequested;
            }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
        }

        try
        {
            if (Denial() is { } early) return Error(early);
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Denial() is { } queued) return Error(queued);
                var perm = SitePermissionEvaluator?.Invoke(address) ?? "approval";
                var ssMode = ScreenshotPolicy?.Invoke() ?? "ask";
                var highRiskAction = action.Equals(ExternalBrowserActions.Evaluate, StringComparison.OrdinalIgnoreCase) ||
                    action.Equals(ExternalBrowserActions.Cdp, StringComparison.OrdinalIgnoreCase) ||
                    action.Equals(ExternalBrowserActions.Upload, StringComparison.OrdinalIgnoreCase) ||
                    action.Equals("file_upload", StringComparison.OrdinalIgnoreCase) ||
                    action.Equals(ExternalBrowserActions.Cookies, StringComparison.OrdinalIgnoreCase) ||
                    action.Equals(ExternalBrowserActions.Dialog, StringComparison.OrdinalIgnoreCase);
                var needsApproval = highRiskAction ||
                    perm != "allow" ||
                    (string.Equals(action, ExternalBrowserActions.Screenshot, StringComparison.OrdinalIgnoreCase) && ssMode == "ask");
                if (needsApproval && !await ApproveAsync(action).ConfigureAwait(false))
                    return Error("外部浏览器动作未获批准。");
                if (Denial() is { } postApprove) return Error(postApprove);

                var owner = ApprovalOwnerResolver?.Invoke();
                var preApproved = needsApproval || string.Equals(ExecutionModeResolver?.Invoke(), "manual", StringComparison.OrdinalIgnoreCase);
                var dispatchArgs = WithControlMeta(args, owner, preApproved, confirmed: false);
                var result = await DispatchCommandAsync(action, dispatchArgs, target, commandTimeoutMs, token).ConfigureAwait(false);
                using (var resp = JsonDocument.Parse(result))
                {
                    if (resp.RootElement.ValueKind == JsonValueKind.Object &&
                        resp.RootElement.TryGetProperty("needsConfirmation", out var conf) &&
                        conf.ValueKind == JsonValueKind.True)
                    {
                        var reasonText = ReadString(result, "text") ?? ReadString(result, "reason") ?? action;
                        if (!await ApproveAsync("敏感操作：" + reasonText, isEscalation: true).ConfigureAwait(false))
                            return Error("用户拒绝了敏感操作。");
                        if (Denial() is { } postSensitive) return Error(postSensitive);
                        result = await DispatchCommandAsync(action, WithControlMeta(args, owner, preApproved: true, confirmed: true), target, commandTimeoutMs, token).ConfigureAwait(false);
                    }
                }
                token.ThrowIfCancellationRequested();
                if (IsExternalBrowserEnabled is { } postChk && !postChk())
                    return Error("外部浏览器控制已关闭。");
                if (SitePermissionEvaluator?.Invoke(address) == "block")
                    return Error("浏览器控制或站点权限已被撤销。");
                UpdateKnownPage(result, target?.BrowserId);
                return result;
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error("外部浏览器动作等待超时或服务已停止，已拒绝。");
        }
    }

    private async Task<string> DispatchCommandAsync(string action, string args, BrowserClientState? target, int timeoutMs, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            // 优先走实时 WebSocket 反向通道；指定目标浏览器时严格投递到该浏览器连接。
            var pushedViaWs = false;
            var payload = $"{{\"t\":\"command\",\"id\":{JsonSerializer.Serialize(id)},\"action\":{JsonSerializer.Serialize(action)},\"arguments\":{args}}}";
            var bytes = Encoding.UTF8.GetBytes(payload);
            if (target is not null)
            {
                Guid? targetSocketId;
                lock (target.Sync) targetSocketId = target.SocketId;
                if (targetSocketId is { } sid)
                {
                    if (!_reverseSockets.TryGetValue(sid, out var targetWs) || targetWs.State != WebSocketState.Open)
                        return Error($"浏览器 {target.BrowserId} 的 WebSocket 连接已断开。");
                    try
                    {
                        await targetWs.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                        pushedViaWs = true;
                    }
                    catch
                    {
                        return Error($"浏览器 {target.BrowserId} 的 WebSocket 发送失败。");
                    }
                }
            }
            else
            {
                foreach (var pair in _reverseSockets)
                {
                    if (pair.Value.State != WebSocketState.Open) continue;
                    try
                    {
                        await pair.Value.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                        pushedViaWs = true;
                        break;
                    }
                    catch { }
                }
            }
            if (!pushedViaWs && !_outbox.Writer.TryWrite(new ReverseCommand(id, action, args)))
                return Error("外部浏览器桥命令队列不可用。");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            try { return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return Error($"外部浏览器动作 {action} 超时（扩展未在 {Math.Round(timeoutMs / 1000.0)} 秒内回传结果）。");
            }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var req = await ReadHttpRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (req is null) { await WriteJsonAsync(stream, 400, Error("请求格式无效。"), null, cancellationToken); return; }

                var origin = req.Headers.GetValueOrDefault("origin");
                if (!IsOriginAllowed(origin, req.Headers.GetValueOrDefault("host")))
                {
                    await WriteJsonAsync(stream, 403, Error("Origin 不被允许。"), null, cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (req.Method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteEmptyAsync(stream, 204, origin, cancellationToken).ConfigureAwait(false);
                    return;
                }

                // WebSocket Upgrade 路由
                if (IsWebSocketUpgrade(req))
                {
                    await HandleWebSocketAsync(stream, req, origin, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await RouteHttpAsync(stream, req, origin, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
    }

    private async Task RouteHttpAsync(NetworkStream stream, HttpReq req, string? origin, CancellationToken ct)
    {
        var path = req.Path;
        if (path == "/api/status")
        {
            var auth = Authorize(req);
            var json = JsonSerializer.Serialize(new
            {
                ok = true,
                paired = auth,
                connected = IsConnected,
                handshake = Status.HandshakeComplete,
                webSocket = !_reverseSockets.IsEmpty,
                port = Port,
                version = typeof(BrowserRelayServer).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                clientId = auth ? _clientId : null,
                browser = auth ? _browserName : null,
                browserVersion = auth ? _browserVersion : null,
                activeUrl = auth ? _lastUrl : null,
                tabCount = auth ? _tabCount : 0,
                capabilities = auth ? _capabilities : [],
                browsers = auth ? ConnectedBrowsers : []
            });
            await WriteJsonAsync(stream, 200, json, origin, ct).ConfigureAwait(false);
            return;
        }

        if (path == "/api/pair")
        {
            if (!req.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            { await WriteJsonAsync(stream, 405, Error("仅支持 POST。"), origin, ct); return; }
            var code = ReadString(req.Body, "code") ?? ReadString(req.Body, "pin");
            var label = ReadString(req.Body, "label");
            var ua = req.Headers.GetValueOrDefault("user-agent");
            var outcome = _devices.TryPair(code, label, ua);
            switch (outcome.Kind)
            {
                case BrowserRelayDeviceStore.PairOutcomeKind.LockedOut:
                    await WriteJsonAsync(stream, 429, Error(outcome.Error!), origin, ct);
                    return;
                case BrowserRelayDeviceStore.PairOutcomeKind.InvalidCode:
                    await WriteJsonAsync(stream, 401, Error(outcome.Error!), origin, ct);
                    return;
                default:
                    await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        token = outcome.Token,
                        deviceId = outcome.DeviceId
                    }), origin, ct);
                    return;
            }
        }

        if (!Authorize(req))
        {
            await WriteJsonAsync(stream, 401, Error("未配对或令牌无效。"), origin, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            switch (path)
            {
                case "/api/pair/code" when req.Method == "POST":
                {
                    var (code, expires) = _devices.GeneratePairingCode();
                    await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new { code, expiresUtc = expires }), origin, ct);
                    return;
                }
                case "/api/devices" when req.Method == "GET":
                    await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new { devices = _devices.ListDevices() }), origin, ct);
                    return;
                case var p when p.StartsWith("/api/devices/", StringComparison.Ordinal) && req.Method == "DELETE":
                {
                    var devId = Uri.UnescapeDataString(p["/api/devices/".Length..]);
                    var ok = _devices.RevokeDevice(devId);
                    await WriteJsonAsync(stream, ok ? 200 : 404, JsonSerializer.Serialize(new { ok }), origin, ct);
                    return;
                }
                case "/api/hosts/endpoints" when req.Method == "GET":
                    await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new { endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout) }), origin, ct);
                    return;
                case "/api/extension/handshake" when req.Method == "POST":
                    ApplyHandshake(req.Body);
                    await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        session = _clientId,
                        serverVersion = typeof(BrowserRelayServer).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                        pollTimeoutSeconds = 25
                    }), origin, ct);
                    return;
                case "/api/next" when req.Method == "GET":
                    await HandleNextAsync(stream, origin, ct);
                    return;
                case "/api/result" when req.Method == "POST":
                    await HandleResultAsync(stream, req.Body, origin, ct);
                    return;
                case "/api/extension/collect" or "/api/collect" when req.Method == "POST":
                    await HandleCollectAsync(stream, req.Body, origin, ct);
                    return;
            }

            if (_sessions is null)
            {
                await WriteJsonAsync(stream, 404, Error("当前宿主未挂载会话控制服务。"), origin, ct);
                return;
            }

            // ── 会话与工作区控制路由 ──
            if (path == "/api/workspace/tree" && req.Method == "GET")
            {
                await WriteJsonAsync(stream, 200, _sessions.WorkspaceTreeJson(), origin, ct);
                return;
            }
            if (path == "/api/sessions/past" && req.Method == "GET")
            {
                var cwds = req.Query.TryGetValue("cwds", out var raw)
                    ? raw.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    : null;
                await WriteJsonAsync(stream, 200, _sessions.PastSessionsJson(cwds), origin, ct);
                return;
            }
            if (path == "/api/projects" && req.Method == "POST")
            {
                var projPath = ReadString(req.Body, "path") ?? "";
                await WriteJsonAsync(stream, 200, _sessions.RegisterProjectJson(projPath), origin, ct);
                return;
            }
            if (path == "/api/models" && req.Method == "GET")
            {
                req.Query.TryGetValue("sessionId", out var sid);
                await WriteJsonAsync(stream, 200, await _sessions.GetModelsJsonAsync(sid, ct), origin, ct);
                return;
            }
            if (path == "/api/sessions" && req.Method == "POST")
            {
                var proj = ReadString(req.Body, "project") ?? ReadString(req.Body, "projectId") ?? "";
                var json = await _sessions.CreateSessionJsonAsync(proj, ReadString(req.Body, "backend"), ReadString(req.Body, "name"), ct);
                await WriteJsonAsync(stream, 200, json, origin, ct);
                return;
            }
            if (path == "/api/git/changes" && req.Method == "GET")
            {
                req.Query.TryGetValue("project", out var proj);
                await WriteJsonAsync(stream, 200, await _sessions.GetGitChangesJsonAsync(proj ?? "", ct), origin, ct);
                return;
            }
            if (path == "/api/git/diff" && req.Method == "GET")
            {
                req.Query.TryGetValue("project", out var proj);
                var relPath = req.Query.TryGetValue("file", out var f) ? f
                    : (req.Query.TryGetValue("path", out var p) ? p : "");
                await WriteJsonAsync(stream, 200, await _sessions.GetGitDiffJsonAsync(proj ?? "", relPath, ct), origin, ct);
                return;
            }
            if (TryMatchProjectRoute(path, out var projectId, out var projectSub))
            {
                if (projectSub == "sessions" && req.Method == "POST")
                {
                    var json = await _sessions.CreateSessionJsonAsync(projectId, ReadString(req.Body, "backend"), ReadString(req.Body, "name"), ct);
                    await WriteJsonAsync(stream, 200, json, origin, ct);
                    return;
                }
                if (projectSub == "changes" && req.Method == "GET")
                {
                    await WriteJsonAsync(stream, 200, await _sessions.GetGitChangesJsonAsync(projectId, ct), origin, ct);
                    return;
                }
                if (projectSub == "diff" && req.Method == "GET")
                {
                    var relPath = req.Query.TryGetValue("path", out var p) ? p
                        : (req.Query.TryGetValue("file", out var f) ? f : "");
                    await WriteJsonAsync(stream, 200, await _sessions.GetGitDiffJsonAsync(projectId, relPath, ct), origin, ct);
                    return;
                }
            }
            if (TryMatchSessionRoute(path, out var sessionId, out var sessionSub))
            {
                switch (sessionSub)
                {
                    case "" or "snapshot" when req.Method == "GET":
                        await WriteJsonAsync(stream, 200, await _sessions.GetSnapshotJsonAsync(sessionId, ct), origin, ct);
                        return;
                    case "" when req.Method == "PATCH":
                        await WriteJsonAsync(stream, 200, await _sessions.PatchSessionJsonAsync(sessionId, ReadString(req.Body, "name"), ReadNullableBool(req.Body, "archived"), ct), origin, ct);
                        return;
                    case "" when req.Method == "DELETE":
                        await _sessions.DeleteSessionAsync(sessionId);
                        await WriteJsonAsync(stream, 200, "{\"ok\":true}", origin, ct);
                        return;
                    case "entries" when req.Method == "GET":
                        req.Query.TryGetValue("before", out var before);
                        var limit = req.Query.TryGetValue("limit", out var l) && int.TryParse(l, out var parsed) ? parsed : 30;
                        await WriteJsonAsync(stream, 200, await _sessions.GetEntriesJsonAsync(sessionId, before, limit, ct), origin, ct);
                        return;
                    case "fork" when req.Method == "POST":
                        await WriteJsonAsync(stream, 200, await _sessions.ForkSessionJsonAsync(sessionId, ReadString(req.Body, "entryId"), ct), origin, ct);
                        return;
                    case "prompt" or "steer" or "message" when req.Method == "POST":
                    {
                        var text = ReadString(req.Body, "text") ?? "";
                        var steer = sessionSub == "steer" || ReadBool(req.Body, "steer");
                        var followUp = ReadBool(req.Body, "followUp");
                        var images = ReadChatImages(req.Body);
                        await _sessions.SendPromptAsync(sessionId, text, images, steer, followUp, ct);
                        await WriteJsonAsync(stream, 200, "{\"ok\":true,\"accepted\":true}", origin, ct);
                        return;
                    }
                    case "stop" when req.Method == "POST":
                        await _sessions.StopAsync(sessionId, ct);
                        await WriteJsonAsync(stream, 200, "{\"ok\":true}", origin, ct);
                        return;
                    case "queue/last" when req.Method == "DELETE":
                        await WriteJsonAsync(stream, 200, await _sessions.DequeueLastJsonAsync(sessionId, ct), origin, ct);
                        return;
                    case "model" when req.Method == "POST":
                    {
                        var modelId = ReadString(req.Body, "modelId") ?? "";
                        var provider = ReadString(req.Body, "provider") ?? "fumo";
                        await WriteJsonAsync(stream, 200, await _sessions.SetModelJsonAsync(sessionId, provider, modelId, ct), origin, ct);
                        return;
                    }
                    case "thinking" when req.Method == "POST":
                        await WriteJsonAsync(stream, 200, await _sessions.SetThinkingLevelJsonAsync(sessionId, ReadString(req.Body, "level") ?? "off", ct), origin, ct);
                        return;
                    case "mode" when req.Method == "POST":
                        await WriteJsonAsync(stream, 200, await _sessions.SetExecutionModeJsonAsync(sessionId, ReadString(req.Body, "mode") ?? "manual", ct), origin, ct);
                        return;
                    case "compact" when req.Method == "POST":
                        await WriteJsonAsync(stream, 200, await _sessions.CompactAsync(sessionId, ReadBool(req.Body, "force"), ct), origin, ct);
                        return;
                    case "ui-response" or "approval" when req.Method == "POST":
                    {
                        var reqId = ReadString(req.Body, "requestId") ?? ReadString(req.Body, "approvalId") ?? "";
                        var decision = ReadString(req.Body, "decision");
                        var val = ReadString(req.Body, "value");
                        var cancelled = ReadBool(req.Body, "cancelled");
                        await WriteJsonAsync(stream, 200, await _sessions.RespondUiJsonAsync(sessionId, reqId, decision, val, cancelled, ct), origin, ct);
                        return;
                    }
                }
            }

            await WriteJsonAsync(stream, 404, Error("未找到端点。"), origin, ct);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteJsonAsync(stream, 404, Error(ex.Message), origin, ct);
        }
        catch (UnauthorizedAccessException ex)
        {
            await WriteJsonAsync(stream, 403, Error(ex.Message), origin, ct);
        }
        catch (InvalidOperationException ex)
        {
            await WriteJsonAsync(stream, 409, Error(ex.Message), origin, ct);
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(stream, 400, Error(ex.Message), origin, ct);
        }
    }

    private async Task HandleWebSocketAsync(NetworkStream stream, HttpReq req, string? origin, CancellationToken ct)
    {
        if (!Authorize(req))
        {
            await WriteJsonAsync(stream, 401, Error("WebSocket 未授权。"), origin, ct).ConfigureAwait(false);
            return;
        }
        if (!req.Headers.TryGetValue("sec-websocket-key", out var wsKey) || string.IsNullOrWhiteSpace(wsKey))
        {
            await WriteJsonAsync(stream, 400, Error("缺少 Sec-WebSocket-Key。"), origin, ct).ConfigureAwait(false);
            return;
        }

        string? selectedProtocol = null;
        if (req.Headers.TryGetValue("sec-websocket-protocol", out var protHeader))
        {
            var protocols = protHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (protocols.Contains("fufucode", StringComparer.OrdinalIgnoreCase))
                selectedProtocol = "fufucode";
        }

        var acceptKey = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var headerBuilder = new StringBuilder();
        headerBuilder.Append("HTTP/1.1 101 Switching Protocols\r\n");
        headerBuilder.Append("Upgrade: websocket\r\nConnection: Upgrade\r\n");
        headerBuilder.Append($"Sec-WebSocket-Accept: {acceptKey}\r\n");
        if (selectedProtocol is not null)
            headerBuilder.Append($"Sec-WebSocket-Protocol: {selectedProtocol}\r\n");
        headerBuilder.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headerBuilder.ToString()), ct).ConfigureAwait(false);

        using var ws = WebSocket.CreateFromStream(stream, isServer: true, selectedProtocol, TimeSpan.FromSeconds(25));
        if (req.Path == "/api/reverse-browser")
        {
            await RunReverseBrowserWebSocketAsync(ws, ct).ConfigureAwait(false);
            return;
        }
        if (req.Path == "/api/events" && _sessions is not null)
        {
            await RunGlobalEventsWebSocketAsync(ws, ct).ConfigureAwait(false);
            return;
        }
        if (TryMatchSessionRoute(req.Path, out var sessionId, out var sub) && sub == "events" && _sessions is not null)
        {
            long? lastSeq = req.Query.TryGetValue("lastSeq", out var s) && long.TryParse(s, out var parsed) ? parsed : null;
            await RunSessionEventsWebSocketAsync(ws, sessionId, lastSeq, ct).ConfigureAwait(false);
            return;
        }
        await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unknown ws path", ct).ConfigureAwait(false);
    }

    private async Task RunReverseBrowserWebSocketAsync(WebSocket ws, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        _reverseSockets[id] = ws;
        StatusChanged?.Invoke();
        try
        {
            var buffer = new byte[64 * 1024];
            var ms = new MemoryStream();
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", ct).ConfigureAwait(false); }
                        catch { }
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > MaxBodyBytes) return;
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                HandleReverseWsMessage(id, text);
            }
        }
        catch { }
        finally
        {
            _reverseSockets.TryRemove(id, out _);
            if (_socketBrowserIds.TryRemove(id, out var bid) && _browsers.TryGetValue(bid, out var state))
            {
                lock (state.Sync)
                {
                    if (state.SocketId == id) state.SocketId = null;
                }
                lock (_claimGate)
                {
                    if (!IsBrowserAlive(state, DateTimeOffset.UtcNow, out _))
                        state.ClaimedByAgent = null;
                }
            }
            StatusChanged?.Invoke();
        }
    }

    private void HandleReverseWsMessage(Guid socketId, string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            var t = root.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;
            if (t == "handshake")
            {
                ApplyHandshake(raw, socketId);
                return;
            }
            if (t == "result")
            {
                _socketBrowserIds.TryGetValue(socketId, out var browserId);
                CompleteReverseCommand(raw, browserId);
                return;
            }
            if (t is "ping" or "tabCreated" or "tabUpdated" or "tabRemoved" or "download" or "cdpEvent" or "cdpDetached")
            {
                var now = DateTimeOffset.UtcNow;
                _lastSeenUtc = now;
                _socketBrowserIds.TryGetValue(socketId, out var browserId);
                if (browserId is not null && _browsers.TryGetValue(browserId, out var state))
                {
                    lock (state.Sync)
                    {
                        state.LastSeenUtc = now;
                        if ((t is "tabUpdated" or "tabCreated") &&
                            root.TryGetProperty("tab", out var tabEl) &&
                            tabEl.ValueKind == JsonValueKind.Object &&
                            tabEl.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.True &&
                            tabEl.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                        {
                            var u = urlEl.GetString();
                            if (!string.IsNullOrWhiteSpace(u))
                            {
                                state.ActiveUrl = u;
                                state.LastHost = HostOf(u) ?? state.LastHost;
                                _lastUrl = u;
                                _lastHost = state.LastHost ?? _lastHost;
                            }
                        }
                    }
                }
                if (t != "ping") ReverseTelemetryReceived?.Invoke(browserId ?? "default", t, root.Clone());
            }
        }
        catch { }
    }

    private async Task RunGlobalEventsWebSocketAsync(WebSocket ws, CancellationToken ct)
    {
        var (reader, sub) = _sessions!.SubscribeGlobal();
        using var _ = sub;
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiveDrain = DrainAndCancelAsync(ws, connCts);
        try
        {
            await foreach (var frame in reader.ReadAllAsync(connCts.Token).ConfigureAwait(false))
            {
                if (ws.State != WebSocketState.Open) break;
                var json = JsonSerializer.Serialize(new { seq = frame.Seq, t = frame.Type, payload = frame.Payload, ts = frame.TimestampUtc });
                await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, connCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        await receiveDrain.ConfigureAwait(false);
    }

    private async Task RunSessionEventsWebSocketAsync(WebSocket ws, string sessionId, long? lastSeq, CancellationToken ct)
    {
        var (catchup, needSnapshot, reader, sub) = await _sessions!.SubscribeSessionAsync(sessionId, lastSeq, ct).ConfigureAwait(false);
        using var _ = sub;
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (needSnapshot)
        {
            var snap = await _sessions.GetSnapshotJsonAsync(sessionId, ct).ConfigureAwait(false);
            var msg = $"{{\"t\":\"snapshot\",\"payload\":{snap}}}";
            await ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, connCts.Token).ConfigureAwait(false);
        }
        foreach (var frame in catchup)
        {
            var json = JsonSerializer.Serialize(new { seq = frame.Seq, t = frame.Type, payload = frame.Payload, ts = frame.TimestampUtc });
            await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, connCts.Token).ConfigureAwait(false);
        }
        var receiveDrain = DrainAndCancelAsync(ws, connCts);
        try
        {
            await foreach (var frame in reader.ReadAllAsync(connCts.Token).ConfigureAwait(false))
            {
                if (ws.State != WebSocketState.Open) break;
                var json = JsonSerializer.Serialize(new { seq = frame.Seq, t = frame.Type, payload = frame.Payload, ts = frame.TimestampUtc });
                await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, connCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        await receiveDrain.ConfigureAwait(false);
    }

    private static async Task DrainAndCancelAsync(WebSocket ws, CancellationTokenSource connCts)
    {
        var buf = new byte[1024];
        try
        {
            while (ws.State == WebSocketState.Open && !connCts.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buf, connCts.Token).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    break;
                }
            }
        }
        catch { }
        finally
        {
            try { await connCts.CancelAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleNextAsync(NetworkStream stream, string? origin, CancellationToken ct)
    {
        _lastSeenUtc = DateTimeOffset.UtcNow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            while (await _outbox.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
            {
                if (!_outbox.Reader.TryRead(out var cmd)) continue;
                if (!_pending.ContainsKey(cmd.Id)) continue;
                await WriteJsonAsync(stream, 200,
                    $"{{\"id\":{JsonSerializer.Serialize(cmd.Id)},\"action\":{JsonSerializer.Serialize(cmd.Action)},\"arguments\":{cmd.ArgumentsJson}}}",
                    origin, ct).ConfigureAwait(false);
                return;
            }
            await WriteEmptyAsync(stream, 204, origin, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await WriteEmptyAsync(stream, 204, origin, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task HandleResultAsync(NetworkStream stream, string body, string? origin, CancellationToken ct)
    {
        _lastSeenUtc = DateTimeOffset.UtcNow;
        if (!CompleteReverseCommand(body))
        {
            await WriteJsonAsync(stream, 404, Error("未知的命令 ID。"), origin, ct).ConfigureAwait(false);
            return;
        }
        await WriteJsonAsync(stream, 200, "{\"ok\":true}", origin, ct).ConfigureAwait(false);
    }

    private bool CompleteReverseCommand(string body, string? browserId = null)
    {
        var now = DateTimeOffset.UtcNow;
        _lastSeenUtc = now;
        if (browserId is not null && _browsers.TryGetValue(browserId, out var state))
        {
            lock (state.Sync) state.LastSeenUtc = now;
        }
        var id = ReadString(body, "id");
        if (string.IsNullOrWhiteSpace(id) || !_pending.TryGetValue(id, out var completion))
            return false;
        var ok = ReadBool(body, "ok");
        var error = ReadString(body, "error");
        var result = ReadRaw(body, "result");
        var payload = ok
            ? (string.IsNullOrWhiteSpace(result) ? "{\"ok\":true}" : result!)
            : Error(error ?? "扩展执行失败。");
        completion.TrySetResult(payload);
        UpdateKnownPage(payload, browserId);
        return true;
    }

    private async Task HandleCollectAsync(NetworkStream stream, string body, string? origin, CancellationToken ct)
    {
        _lastSeenUtc = DateTimeOffset.UtcNow;
        var req = new BrowserRelayCollectRequest(
            ReadString(body, "title") ?? "网页引用",
            ReadString(body, "url") ?? string.Empty,
            ReadString(body, "content") ?? string.Empty,
            ReadString(body, "selector"),
            ReadString(body, "kind"),
            ReadString(body, "targetSessionId"),
            ReadCollectImages(body),
            ReadRawElement(body, "metadata"));
        _lastUrl = req.Url;
        _lastHost = HostOf(req.Url) ?? _lastHost;
        var message = CollectHandler is null
            ? "外部浏览器引用已接收，但当前没有可写入的聊天会话。"
            : await CollectHandler(req).ConfigureAwait(false);
        await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new { ok = true, message }), origin, ct).ConfigureAwait(false);
    }

    private void ApplyHandshake(string body, Guid? socketId = null)
    {
        var clientId = ReadString(body, "clientId");
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 128) return;
        var trimmedId = clientId.Trim();
        var browserName = ReadString(body, "browser")?.Trim();
        var browserVersion = ReadString(body, "browserVersion")?.Trim();
        var tabCount = ReadInt(body, "tabCount");
        var activeUrl = ReadString(body, "activeUrl");
        var host = HostOf(activeUrl);
        var capabilities = ReadStringArray(body, "capabilities");
        var now = DateTimeOffset.UtcNow;

        _clientId = trimmedId;
        _browserName = browserName;
        _browserVersion = browserVersion;
        _tabCount = tabCount;
        _lastUrl = activeUrl;
        _lastHost = host ?? _lastHost;
        _capabilities = capabilities;
        _lastHandshakeUtc = now;
        _lastSeenUtc = now;
        _lastError = null;

        if (socketId is { } sid)
        {
            if (_socketBrowserIds.TryGetValue(sid, out var previousId) &&
                !string.Equals(previousId, trimmedId, StringComparison.Ordinal) &&
                _browsers.TryGetValue(previousId, out var previousState))
            {
                lock (previousState.Sync)
                {
                    if (previousState.SocketId == sid) previousState.SocketId = null;
                }
            }
            _socketBrowserIds[sid] = trimmedId;
        }
        var state = _browsers.GetOrAdd(trimmedId, static id => new BrowserClientState(id));
        lock (state.Sync)
        {
            if (socketId is { } activeSid) state.SocketId = activeSid;
            state.BrowserName = browserName;
            state.BrowserVersion = browserVersion;
            state.TabCount = tabCount;
            state.ActiveUrl = activeUrl;
            state.LastHost = host ?? state.LastHost;
            state.Capabilities = capabilities;
            state.LastHandshakeUtc = now;
            state.LastSeenUtc = now;
        }
        StatusChanged?.Invoke();
    }

    private void UpdateKnownPage(string result, string? browserId = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(result);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string? parsedUrl = null;
            string? parsedHost = null;
            if (root.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            {
                parsedUrl = url.GetString();
                _lastUrl = parsedUrl;
                _lastHost = HostOf(parsedUrl) ?? _lastHost;
            }
            if (root.TryGetProperty("host", out var host) && host.ValueKind == JsonValueKind.String)
            {
                parsedHost = host.GetString();
                _lastHost = parsedHost;
            }
            if (browserId is not null && (parsedUrl is not null || parsedHost is not null) &&
                _browsers.TryGetValue(browserId, out var state))
            {
                lock (state.Sync)
                {
                    if (parsedUrl is not null)
                    {
                        state.ActiveUrl = parsedUrl;
                        state.LastHost = HostOf(parsedUrl) ?? state.LastHost;
                    }
                    if (parsedHost is not null) state.LastHost = parsedHost;
                }
            }
        }
        catch { }
    }

    private bool Authorize(HttpReq req)
    {
        if (req.Headers.TryGetValue("authorization", out var auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return _devices.AuthorizeToken(auth[7..].Trim(), out _);
        if (req.Query.TryGetValue("token", out var qToken))
            return _devices.AuthorizeToken(qToken, out _);
        if (req.Headers.TryGetValue("sec-websocket-protocol", out var protHeader))
        {
            foreach (var p in protHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!p.Equals("fufucode", StringComparison.OrdinalIgnoreCase) && _devices.AuthorizeToken(p, out _))
                    return true;
            }
        }
        return false;
    }

    private bool IsOriginAllowed(string? origin, string? hostHeader)
    {
        if (string.IsNullOrEmpty(origin)) return true;
        if (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
            origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase) ||
            origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase))
            return true;
        if (_allowedOrigins.Contains(origin.TrimEnd('/'))) return true;
        if (IPAddress.IsLoopback(_bindAddress) &&
            Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Host is "127.0.0.1" or "localhost")
            return true;
        if (!string.IsNullOrWhiteSpace(hostHeader) &&
            (origin.Equals($"http://{hostHeader}", StringComparison.OrdinalIgnoreCase) ||
             origin.Equals($"https://{hostHeader}", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static bool IsWebSocketUpgrade(HttpReq req) =>
        req.Headers.TryGetValue("upgrade", out var up) && up.Equals("websocket", StringComparison.OrdinalIgnoreCase);

    private static bool TryMatchProjectRoute(string path, out string projectId, out string sub)
    {
        projectId = ""; sub = "";
        const string prefix = "/api/projects/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        projectId = Uri.UnescapeDataString(rest[..slash]);
        sub = rest[(slash + 1)..];
        return true;
    }

    private static bool TryMatchSessionRoute(string path, out string sessionId, out string sub)
    {
        sessionId = ""; sub = "";
        const string prefix = "/api/sessions/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0)
        {
            sessionId = Uri.UnescapeDataString(rest);
            return sessionId.Length > 0;
        }
        sessionId = Uri.UnescapeDataString(rest[..slash]);
        sub = rest[(slash + 1)..];
        return sessionId.Length > 0;
    }

    private static string? HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
            ? u.Host.ToLowerInvariant()
            : null;

    private static string WithControlMeta(string argsJson, string? owner, bool preApproved, bool confirmed)
    {
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var dict = doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.EnumerateObject()
                    .Where(p => p.Name is not ("confirmed" or "__confirmed" or "__owner" or "__preApproved"))
                    .ToDictionary(p => p.Name, p => p.Value.GetRawText(), StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(owner))
                dict["__owner"] = JsonSerializer.Serialize(owner, SafeJson);
            if (preApproved)
                dict["__preApproved"] = "true";
            if (confirmed)
            {
                dict["confirmed"] = "true";
                dict["__confirmed"] = "true";
            }
            return "{" + string.Join(",", dict.Select(kv => JsonSerializer.Serialize(kv.Key) + ":" + kv.Value)) + "}";
        }
        catch { return confirmed ? "{\"confirmed\":true,\"__confirmed\":true}" : "{}"; }
    }

    private static IReadOnlyList<ChatImage>? ReadChatImages(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (!doc.RootElement.TryGetProperty("images", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;
            var list = new List<ChatImage>();
            foreach (var item in arr.EnumerateArray())
            {
                var data = item.TryGetProperty("data", out var d) ? d.GetString() : null;
                var mime = item.TryGetProperty("mimeType", out var m) ? m.GetString() : "image/png";
                if (!string.IsNullOrWhiteSpace(data)) list.Add(new(data, mime ?? "image/png"));
            }
            return list.Count > 0 ? list : null;
        }
        catch { return null; }
    }

    private static IReadOnlyList<BrowserRelayCollectImage>? ReadCollectImages(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (!doc.RootElement.TryGetProperty("images", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;
            var list = new List<BrowserRelayCollectImage>();
            foreach (var item in arr.EnumerateArray())
            {
                var data = item.TryGetProperty("data", out var d) ? d.GetString() : null;
                var mime = item.TryGetProperty("mimeType", out var m) ? m.GetString() : "image/png";
                var caption = item.TryGetProperty("caption", out var c) ? c.GetString() : null;
                if (!string.IsNullOrWhiteSpace(data)) list.Add(new(data, mime ?? "image/png", caption));
            }
            return list.Count > 0 ? list : null;
        }
        catch { return null; }
    }

    private static JsonElement? ReadRawElement(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
                ? v.Clone()
                : null;
        }
        catch { return null; }
    }

    private static string? ReadString(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty(name, out var v) &&
                   v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch { return null; }
    }

    private static int ReadInt(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty(name, out var v) &&
                   v.TryGetInt32(out var i) ? Math.Clamp(i, 0, 100000) : 0;
        }
        catch { return 0; }
    }

    private static bool ReadBool(string json, string name) => ReadNullableBool(json, name) == true;

    private static bool? ReadNullableBool(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty(name, out var v) &&
                   v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean()
                : null;
        }
        catch { return null; }
    }

    private static string? ReadRaw(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
                ? v.GetRawText()
                : null;
        }
        catch { return null; }
    }

    private static string[] ReadStringArray(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty(name, out var v) ||
                v.ValueKind != JsonValueKind.Array) return [];
            return v.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString() ?? "")
                .Where(s => s.Length is > 0 and <= 64)
                .Distinct(StringComparer.Ordinal)
                .Take(64)
                .ToArray();
        }
        catch { return []; }
    }

    private static readonly JsonSerializerOptions SafeJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string Error(string msg) => "{\"error\":" + JsonSerializer.Serialize(msg, SafeJson) + "}";

    private static async Task<HttpReq?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) return null;
            ms.Write(buf, 0, n);
            if (ms.Length > 128 * 1024) return null;
            var raw = ms.GetBuffer();
            var len = (int)ms.Length;
            for (var i = Math.Max(0, len - n - 3); i <= len - 4; i++)
            {
                if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }
        }
        var headText = Encoding.UTF8.GetString(ms.GetBuffer(), 0, headerEnd);
        var lines = headText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return null;
        var reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return null;
        var method = reqLine[0];
        var target = reqLine[1];
        var qIdx = target.IndexOf('?');
        var path = qIdx >= 0 ? target[..qIdx] : target;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (qIdx >= 0)
        {
            foreach (var pair in target[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        var contentLength = headers.TryGetValue("content-length", out var lenStr) &&
                            int.TryParse(lenStr, out var parsed) && parsed >= 0
            ? Math.Min(parsed, MaxBodyBytes)
            : 0;
        var body = string.Empty;
        if (contentLength > 0)
        {
            var bodyBytes = new byte[contentLength];
            var already = (int)ms.Length - headerEnd;
            if (already > 0) Array.Copy(ms.GetBuffer(), headerEnd, bodyBytes, 0, Math.Min(already, contentLength));
            var remaining = contentLength - Math.Min(already, contentLength);
            var offset = contentLength - remaining;
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, remaining), ct).ConfigureAwait(false);
                if (read <= 0) break;
                offset += read;
                remaining -= read;
            }
            body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
        }
        return new HttpReq(method, path, query, headers, body);
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, string json, string? origin, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var reason = status switch
        {
            200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized",
            403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed",
            409 => "Conflict", 429 => "Too Many Requests", _ => "Internal Server Error"
        };
        var corsOrigin = string.IsNullOrWhiteSpace(origin) ? "*" : origin;
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nAccess-Control-Allow-Origin: {corsOrigin}\r\nAccess-Control-Allow-Headers: Authorization, Content-Type\r\nAccess-Control-Allow-Methods: GET, POST, PATCH, DELETE, OPTIONS\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static async Task WriteEmptyAsync(NetworkStream stream, int status, string? origin, CancellationToken ct)
    {
        var reason = status == 204 ? "No Content" : "OK";
        var corsOrigin = string.IsNullOrWhiteSpace(origin) ? "*" : origin;
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\nAccess-Control-Allow-Origin: {corsOrigin}\r\nAccess-Control-Allow-Headers: Authorization, Content-Type\r\nAccess-Control-Allow-Methods: GET, POST, PATCH, DELETE, OPTIONS\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _executeGate.Dispose();
    }

    private sealed record ReverseCommand(string Id, string Action, string ArgumentsJson);
    private sealed record HttpReq(string Method, string Path, Dictionary<string, string> Query,
        Dictionary<string, string> Headers, string Body);
}
