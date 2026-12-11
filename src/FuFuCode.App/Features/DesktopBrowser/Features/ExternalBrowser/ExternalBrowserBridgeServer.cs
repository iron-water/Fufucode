using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Features.BrowserExperience;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Infrastructure.Browser;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Features.ExternalBrowser;

/// <summary>外部浏览器扩展与桌面插件网关之间的状态快照。</summary>
public sealed record ExternalBrowserBridgeStatus(
    bool Running, int Port, bool Connected, DateTimeOffset? LastSeenUtc, string? LastError)
{
    public string? ClientId { get; init; }
    public string? BrowserName { get; init; }
    public string? BrowserVersion { get; init; }
    public string? ActiveUrl { get; init; }
    public int TabCount { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public bool HandshakeComplete { get; init; }

    public static ExternalBrowserBridgeStatus Stopped(string? error = null) =>
        new(false, 0, false, null, error);
}

public sealed record ExternalBrowserPageReference(string Title, string Url, string Content, string? Selector);

/// <summary>
/// 桌面 App 的外部浏览器桥适配器：内部直接委托给无 UI 依赖的 <see cref="BrowserRelayServer"/>，
/// 保持既有桌面 API、4 位 PIN 兼容与单测契约，同时获得 6 位配对、WS 增量流、Git Diff 与多宿主能力。
/// </summary>
public sealed class ExternalBrowserBridgeServer : ExternalBrowserBridge, IAsyncDisposable
{
    public const int DefaultPort = 54321;

    private readonly Func<BrowserSettings> _settingsAccessor;
    private readonly string? _ownedTempRoot;
    private readonly BrowserRelayDeviceStore _devices;
    private readonly BrowserRelayServer _relay;
    private readonly Lock _pinGate = new();
    private string _pin;

    public ExternalBrowserBridgeServer(
        Func<BrowserSettings> settingsAccessor,
        string token,
        string pin,
        AppDataLayout? layout = null,
        BrowserRelaySessionService? sessions = null)
    {
        _settingsAccessor = settingsAccessor ?? throw new ArgumentNullException(nameof(settingsAccessor));
        Token = string.IsNullOrWhiteSpace(token) ? Guid.NewGuid().ToString("N") : token.Trim();
        _pin = NormalizePin(pin);

        if (layout is null)
        {
            _ownedTempRoot = Path.Combine(Path.GetTempPath(), "fufucode-bridge-" + Guid.NewGuid().ToString("N")[..8]);
            layout = new AppDataLayout(_ownedTempRoot);
        }

        _devices = new BrowserRelayDeviceStore(layout);
        _devices.ConfigureLegacyCredentials(_pin, Token);
        _relay = new BrowserRelayServer(layout, _devices, sessions)
        {
            IsExternalBrowserEnabled = () => _settingsAccessor().ExternalBrowserEnabled,
            AllowEvaluate = () => _settingsAccessor().EnableFullCdpAccess,
            ScreenshotPolicy = () => _settingsAccessor().ScreenshotMode,
            SitePermissionEvaluator = address => new BrowserSiteRules(_settingsAccessor()).PermissionFor(address),
            ApprovalHandler = async (req, ct) =>
            {
                if (ApprovalHandler is not { } handler) return false;
                return await handler(new BrowserApprovalRequest(req.Action, req.Host, req.Address), ct).ConfigureAwait(false);
            },
            CollectHandler = async req =>
            {
                if (CollectHandler is { } richHandler)
                    return await richHandler(req).ConfigureAwait(false);
                if (PageReferenceHandler is { } legacyHandler)
                    return await legacyHandler(new ExternalBrowserPageReference(req.Title, req.Url, req.Content, req.Selector)).ConfigureAwait(false);
                return "外部浏览器引用已接收，但当前没有可写入的聊天会话。";
            }
        };
        _relay.StatusChanged += OnRelayStatusChanged;
    }

    public event Action? StatusChanged;

    public string Token { get; }
    public string Pin { get { lock (_pinGate) return _pin; } }
    public int Port => _relay.Port;
    public bool Running => _relay.Running;
    public override bool IsConnected => _relay.IsConnected;
    public override string? LastPageHost => _relay.LastPageHost;
    public BrowserRelayServer Relay => _relay;

    public ExternalBrowserBridgeStatus Status
    {
        get
        {
            var s = _relay.Status;
            return new ExternalBrowserBridgeStatus(s.Running, s.Port, s.Connected, s.LastSeenUtc, s.LastError)
            {
                ClientId = s.ClientId,
                BrowserName = s.BrowserName,
                BrowserVersion = s.BrowserVersion,
                ActiveUrl = s.ActiveUrl,
                TabCount = s.TabCount,
                Capabilities = s.Capabilities,
                HandshakeComplete = s.HandshakeComplete
            };
        }
    }

    public Func<ExternalBrowserPageReference, Task<string>>? PageReferenceHandler { get; set; }
    public Func<BrowserRelayCollectRequest, Task<string>>? CollectHandler { get; set; }
    public Func<BrowserApprovalRequest, CancellationToken, Task<bool>>? ApprovalHandler { get; set; }

    public async Task<bool> StartAsync(int preferredPort = DefaultPort, string? pin = null)
    {
        if (pin is not null) SetPin(pin);
        _devices.ConfigureLegacyCredentials(Pin, Token);
        return await _relay.StartAsync(
            NormalizePort(preferredPort),
            IPAddress.Loopback,
            fallbackRandomPort: preferredPort == DefaultPort || preferredPort == 0).ConfigureAwait(false);
    }

    public Task StopAsync() => _relay.StopAsync();

    public override Task<string> ExecuteAsync(string action, string argumentsJson, CancellationToken cancellationToken = default) =>
        _relay.ExecuteAsync(action, argumentsJson, cancellationToken);

    private void OnRelayStatusChanged() => StatusChanged?.Invoke();

    private void SetPin(string? pin)
    {
        var normalized = NormalizePin(pin);
        if (normalized.Length != 4) return;
        lock (_pinGate) { _pin = normalized; }
    }

    private static int NormalizePort(int port) => port == 0 || port is >= 1024 and <= 65535 ? port : DefaultPort;

    private static string NormalizePin(string? pin)
    {
        var digits = new string((pin ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length == 4 ? digits : string.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        _relay.StatusChanged -= OnRelayStatusChanged;
        await _relay.DisposeAsync().ConfigureAwait(false);
        if (_ownedTempRoot is not null)
        {
            try { if (Directory.Exists(_ownedTempRoot)) Directory.Delete(_ownedTempRoot, recursive: true); }
            catch { }
        }
    }
}
