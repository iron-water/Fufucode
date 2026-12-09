using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

/// <summary>
/// H7：FumoHost 托管的唯一浏览器网关服务。
/// 单固定端口（默认 54321，冲突时可回退随机端口）接入多个浏览器扩展；
/// 支持单代理独占单浏览器并发操控、6 位配对 / 兼容 4 位 PIN，以及把「发送到 Fufucode」
/// 路由到显式目标会话或最近聚焦的会话（<see cref="SessionHub.FocusedSessionId"/>）。
/// </summary>
internal sealed class HostBrowserRelayService : IAsyncDisposable
{
    public const int DefaultPort = 54321;

    private readonly AppDataLayout _layout;
    private readonly SessionHub _hub;
    private readonly ExtensionRuntime _extensions;
    private readonly HostLog _log;
    private readonly BrowserRelayDeviceStore _devices;
    private readonly BrowserRelaySessionService _sessions;
    private readonly BrowserRelayServer _server;
    private readonly string _hostToken;
    private readonly IPAddress _bindAddress;
    private readonly bool _autoApprove;
    private IAsyncDisposable? _bridgeRegistration;
    private string? _endpointPath;
    private string? _lastStartError;
    private int _disposed;

    private HostBrowserRelayService(
        AppDataLayout layout,
        SessionHub hub,
        ExtensionRuntime extensions,
        HostLog log,
        IPAddress bindAddress,
        bool autoApprove)
    {
        _layout = layout;
        _hub = hub;
        _extensions = extensions;
        _log = log;
        _bindAddress = bindAddress;
        _autoApprove = autoApprove;
        _devices = new BrowserRelayDeviceStore(layout);
        var legacy = ReadLegacySettings(layout);
        _hostToken = !string.IsNullOrWhiteSpace(legacy.Token)
            ? legacy.Token!
            : Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _devices.ConfigureLegacyCredentials(legacy.Pin, _hostToken);

        _sessions = new BrowserRelaySessionService(
            layout,
            hub.Manager,
            activeSessionIdAccessor: () => hub.FocusedSessionId,
            hostSessionResolver: id => hub.FindLive(id)?.Session,
            activeProjectPathAccessor: () => extensions.Project.Path)
        {
            PromptSentObserver = (sessionId, isSteer) =>
            {
                if (!isSteer)
                    hub.FindLive(sessionId)?.SetExternalTurnOwner();
            },
            SubscriberCountChangedObserver = (sessionId, count) =>
                hub.FindLive(sessionId)?.SetExternalSubscribers(count),
            ShouldDeliverUiToExtension = sessionId =>
            {
                var onlineOwner = hub.FindLive(sessionId)?.OnlineTurnOwner;
                return onlineOwner is null ||
                       string.Equals(onlineOwner, HubSession.BrowserExtensionClient, StringComparison.Ordinal);
            },
        };

        _server = new BrowserRelayServer(layout, _devices, _sessions)
        {
            IsExternalBrowserEnabled = () => ReadLegacySettings(layout).Enabled ?? true,
            AllowEvaluate = () => ReadLegacySettings(layout).AllowEvaluate ?? true,
            ScreenshotPolicy = () => ReadLegacySettings(layout).ScreenshotMode ?? "allow",
            SitePermissionEvaluator = _ => "allow",
            ApprovalOwnerResolver = () =>
            {
                var owner = hub.FindActiveLive()?.OnlineTurnOwner;
                return string.Equals(owner, HubSession.BrowserExtensionClient, StringComparison.Ordinal)
                    ? HubSession.BrowserExtensionClient
                    : owner is not null
                        ? "host-ui"
                        : null;
            },
            ExecutionModeResolver = () => hub.FindActiveLive()?.State.ExecutionMode,
            ApprovalHandler = HandleApprovalAsync,
            CollectHandler = HandleCollectAsync,
        };
    }

    internal BrowserRelayServer Server => _server;

    internal string HostToken => _hostToken;

    public static async Task<HostBrowserRelayService> StartAsync(
        AppDataLayout layout,
        SessionHub hub,
        ExtensionRuntime extensions,
        HostLog log,
        HostRuntimeOptions options,
        CancellationToken cancellationToken)
    {
        var bind = IPAddress.Loopback;
        if (!string.IsNullOrWhiteSpace(options.BrowserRelayBind) &&
            IPAddress.TryParse(options.BrowserRelayBind.Trim(), out var parsedBind))
        {
            bind = parsedBind;
        }

        var service = new HostBrowserRelayService(layout, hub, extensions, log, bind, options.BrowserRelayAutoApprove);
        var legacy = ReadLegacySettings(layout);
        var port = options.BrowserRelayPort ?? legacy.Port ?? DefaultPort;
        var fallbackRandom = options.BrowserRelayPort is null || port == DefaultPort;

        service._bridgeRegistration = await extensions.ProvideAsync<ExternalBrowserBridge>(service._server, cancellationToken)
            .ConfigureAwait(false);

        var started = await service._server.StartAsync(port, bind, fallbackRandomPort: fallbackRandom)
            .ConfigureAwait(false);
        if (started)
        {
            var projectPath = extensions.Project.Path ?? Environment.CurrentDirectory;
            var projectName = Path.GetFileName(projectPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            service._endpointPath = BrowserRelayEndpointRegistry.Register(layout, new BrowserRelayEndpoint(
                Environment.ProcessId,
                $"host-{Environment.ProcessId}-{service._server.Port}",
                "host",
                projectPath,
                string.IsNullOrWhiteSpace(projectName) ? projectPath : projectName,
                hub.FocusedSessionId,
                null,
                service._server.Port,
                service._hostToken,
                ["remote", "reverse-browser", "collect", "git-diff", "multi-browser"],
                DateTimeOffset.UtcNow));
            log.Write($"browser-relay listening on {bind}:{service._server.Port}");
        }
        else
        {
            service._lastStartError = service._server.Status.LastError ?? $"无法绑定浏览器网关 {bind}:{port}";
            log.Write($"browser-relay failed: {service._lastStartError}");
        }

        return service;
    }

    public HostBrowserRelayStatus Status()
    {
        var snap = _server.Status;
        return new HostBrowserRelayStatus(
            snap.Running,
            snap.Port,
            _bindAddress.ToString(),
            snap.Connected,
            snap.HandshakeComplete,
            snap.WebSocketConnected,
            snap.LastError ?? _lastStartError,
            _hub.FocusedSessionId,
            _server.ConnectedBrowsers);
    }

    public HostBrowserRelayPairResult GeneratePairingCode()
    {
        if (!_server.Running)
            throw new InvalidOperationException(_lastStartError ?? "浏览器网关未启动。");
        var (code, expires) = _devices.GeneratePairingCode();
        return new HostBrowserRelayPairResult(code, expires, _server.Port);
    }

    public IReadOnlyList<BrowserRelayDeviceRecord> ListDevices() => _devices.ListDevices();

    public HostBrowserRelayRevokeResult RevokeDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("缺少 deviceId。");
        return new HostBrowserRelayRevokeResult(_devices.RevokeDevice(deviceId.Trim()), deviceId.Trim());
    }

    public HostBrowserRelayClaimResult ClaimBrowser(string agentId, string? browserId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            throw new ArgumentException("缺少 agentId。");
        var claimed = _server.ClaimBrowser(agentId, browserId);
        if (claimed is null)
        {
            var reason = string.IsNullOrWhiteSpace(browserId)
                ? "没有空闲的已连接浏览器。"
                : $"浏览器 {browserId} 未连接或已被其他代理占用。";
            return new HostBrowserRelayClaimResult(false, null, reason);
        }
        return new HostBrowserRelayClaimResult(true, claimed);
    }

    public HostBrowserRelayReleaseResult ReleaseBrowser(string agentId) =>
        new(_server.ReleaseBrowser(agentId));

    private async Task<bool> HandleApprovalAsync(BrowserRelayApprovalRequest request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (_autoApprove) return true;

        var live = _hub.FindActiveLive();
        if (live is null) return false;

        var owner = live.OnlineTurnOwner;
        if (string.Equals(owner, HubSession.BrowserExtensionClient, StringComparison.Ordinal))
        {
            // 上一轮由浏览器扩展接管：确认由扩展端自己收口，不在宿主侧或桌面端重复弹窗。
            return true;
        }

        var mode = live.State.ExecutionMode;
        if (!request.IsExtensionEscalation)
        {
            // manual 模式下 SharedApprovalGate 已向宿主活跃客户端弹过工具审批；full 模式全放行；
            // auto 模式仅在 evaluate 或 ask 策略截图时请求宿主确认。
            if (string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase))
                return true;
            var isProtected =
                string.Equals(request.Action, ExternalBrowserActions.Evaluate, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Action, ExternalBrowserActions.Cdp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Action, ExternalBrowserActions.Upload, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Action, "file_upload", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Action, ExternalBrowserActions.Cookies, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Action, ExternalBrowserActions.Dialog, StringComparison.OrdinalIgnoreCase) ||
                request.Action.StartsWith("screenshot", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase) && !isProtected)
                return true;
        }

        var title = request.IsExtensionEscalation ? "敏感网页操作确认" : "外部浏览器操作确认";
        var target = string.IsNullOrWhiteSpace(request.Address) ? request.Host : request.Address;
        var message = $"{request.Action} → {request.Host}\n{target}\n\n允许继续执行？";
        return await live.RequestRelayConfirmAsync(title, message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> HandleCollectAsync(BrowserRelayCollectRequest request)
    {
        var (formattedText, savedImages) = BrowserRelayCaptureStore.SaveAndFormat(_layout, request);
        var targetId = !string.IsNullOrWhiteSpace(request.TargetSessionId)
            ? request.TargetSessionId.Trim()
            : _hub.FocusedSessionId;

        if (string.IsNullOrWhiteSpace(targetId))
        {
            return savedImages.Count > 0
                ? $"已保存网页上下文与 {savedImages.Count} 张截图，但当前没有聚焦会话。"
                : "已接收网页上下文，但当前没有聚焦会话。";
        }

        try
        {
            var (session, pin) = await _hub.AcquireAsync(targetId, CancellationToken.None).ConfigureAwait(false);
            using (pin)
            {
                session.AddContextNote(formattedText);
                session.EmitNotice("browser-collect", formattedText);
            }
            return savedImages.Count > 0
                ? $"已投递到会话 {targetId}（含 {savedImages.Count} 张截图）。"
                : $"已投递到会话 {targetId}。";
        }
        catch (Exception ex)
        {
            _log.Write($"browser-relay collect route failed ({targetId}): {ex.Message}");
            return $"已保存网页上下文，但投递会话 {targetId} 失败：{ex.Message}";
        }
    }

    private readonly record struct LegacyBrowserSettings(
        bool? Enabled,
        int? Port,
        string? Pin,
        string? Token,
        bool? AllowEvaluate,
        string? ScreenshotMode);

    private static LegacyBrowserSettings ReadLegacySettings(AppDataLayout layout)
    {
        var path = Path.Combine(layout.Root, "browser-settings.json");
        if (!File.Exists(path)) return default;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            static bool? ReadBool(JsonElement o, string name) =>
                TryGetProp(o, name, out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? e.GetBoolean()
                    : null;
            static int? ReadInt(JsonElement o, string name) =>
                TryGetProp(o, name, out var e) && e.TryGetInt32(out var v) && v is >= 1024 and <= 65535
                    ? v
                    : null;
            static string? ReadStr(JsonElement o, string name) =>
                TryGetProp(o, name, out var e) && e.ValueKind == JsonValueKind.String
                    ? e.GetString()
                    : null;
            return new LegacyBrowserSettings(
                ReadBool(root, "externalBrowserEnabled"),
                ReadInt(root, "externalBrowserPort"),
                ReadStr(root, "externalBrowserPin"),
                ReadStr(root, "externalBrowserToken"),
                ReadBool(root, "enableFullCdpAccess"),
                ReadStr(root, "screenshotMode"));
        }
        catch
        {
            return default;
        }
    }

    private static bool TryGetProp(JsonElement obj, string camelName, out JsonElement value)
    {
        if (obj.TryGetProperty(camelName, out value)) return true;
        var pascal = char.ToUpperInvariant(camelName[0]) + camelName[1..];
        return obj.TryGetProperty(pascal, out value);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        BrowserRelayEndpointRegistry.Unregister(_endpointPath);
        _endpointPath = null;
        if (_bridgeRegistration is not null)
        {
            try { await _bridgeRegistration.DisposeAsync().ConfigureAwait(false); } catch { }
            _bridgeRegistration = null;
        }
        await _server.DisposeAsync().ConfigureAwait(false);
        await _sessions.DisposeAsync().ConfigureAwait(false);
    }
}
