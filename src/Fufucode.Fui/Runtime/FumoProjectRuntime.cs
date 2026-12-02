using System.Net;
using System.Security.Cryptography;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Plugins;

namespace Fufucode.Fui;

/// <summary>One plugin registration, session manager, and shared browser relay host per workbench runtime.</summary>
internal sealed class FumoProjectRuntime
{
    private readonly AppDataLayout _layout;
    private readonly string _relayToken;
    private readonly BrowserRelayDeviceStore _relayDevices;
    private readonly BrowserRelaySessionService _relaySessions;
    private readonly BrowserRelayServer _relay;
    private readonly SemaphoreSlim _relayGate = new(1, 1);

    private int _references = 1; // The initial opener owns one temporary reference.
    private volatile PersistentSession? _activeSession;
    private volatile Action<string, int, string>? _collectCallback;
    private string? _endpointPath;

    public PersistentSessionManager Manager { get; }
    public PluginPackageManager Plugins { get; }
    public PluginToolRegistry Tools { get; }
    public FuiPluginInteraction Interaction { get; }
    public ICredentialResolver Credentials { get; }
    public BrowserRelayServer Relay => _relay;

    public FumoProjectRuntime(AppDataLayout layout)
    {
        _layout = layout;
        FileChangeJournal.Configure(layout.Root);
        Credentials = new FuiCredentialResolver(layout);
        // null asks Core to discover an external backend; explicit empty paths disable discovery.
        Manager = new("", "", layout, credentialResolver: Credentials,
            ompExecutablePath: "", claudeExecutablePath: "", codexExecutablePath: "", dshExecutablePath: "");
        Manager.NativeClientName = "fui";
        var state = new PluginStateStore(layout);
        Tools = new PluginToolRegistry(new PluginCapabilityGateway(state));
        Interaction = new FuiPluginInteraction();

        _relayToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _relayDevices = new BrowserRelayDeviceStore(layout);
        _relayDevices.ConfigureLegacyCredentials(null, _relayToken);
        _relaySessions = new BrowserRelaySessionService(
            layout,
            Manager,
            activeSessionIdAccessor: () => _activeSession?.Session.Id,
            hostSessionResolver: id => _activeSession is { } s && s.Session.Id == id ? s : null,
            activeProjectPathAccessor: () => _activeSession?.Project.Path);
        _relay = new BrowserRelayServer(layout, _relayDevices, _relaySessions)
        {
            IsExternalBrowserEnabled = () => state.GetState("agent.browser-use") is { IsInstalled: true, IsEnabled: true },
            AllowEvaluate = () => false,
            ScreenshotPolicy = () => "ask",
            SitePermissionEvaluator = _ => "approval",
            ApprovalHandler = ApproveRelayActionAsync,
            CollectHandler = HandleCollectAsync
        };

        Plugins = new(layout, Tools, state,
            serviceResolver: type => type == typeof(ExternalBrowserBridge) ? _relay : null,
            hostSupportsUi: false,
            interaction: Interaction,
            interactionResolver: () => Interaction);
        Manager.NativePluginToolProviders = () => [Tools];
        // Keep the immutable system prompt 100% identical across Desktop App, FUI, and CLI
        // so shared sessions and prompt caches remain consistent across hosts.
        Manager.NativeSystemPromptProvider = new PluginStateSystemPromptProvider(state);
    }

    public void AttachSession(PersistentSession session, Action<string, int, string> onCollect)
    {
        _activeSession = session;
        _collectCallback = onCollect;
        _ = EnsureEndpointStartedAsync(session);
    }

    public void DetachSession(PersistentSession session)
    {
        if (ReferenceEquals(_activeSession, session))
        {
            _activeSession = null;
            _collectCallback = null;
        }
    }

    private async Task EnsureEndpointStartedAsync(PersistentSession session)
    {
        await _relayGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _references) <= 0) return;
            if (!_relay.Running)
            {
                try
                {
                    await _relay.StartAsync(preferredPort: 0, bindAddress: IPAddress.Loopback, fallbackRandomPort: true)
                        .ConfigureAwait(false);
                }
                catch { return; }
            }
            if (!_relay.Running || _relay.Port <= 0) return;

            var projPath = session.Project.Path;
            var projName = Path.GetFileName(projPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            _endpointPath = BrowserRelayEndpointRegistry.Register(_layout, new BrowserRelayEndpoint(
                Environment.ProcessId,
                $"fui-{Environment.ProcessId}-{_relay.Port}",
                "fui",
                projPath,
                string.IsNullOrWhiteSpace(projName) ? projPath : projName,
                session.Session.Id,
                session.Session.Name,
                _relay.Port,
                _relayToken,
                ["remote", "reverse-browser", "collect", "git-diff"],
                DateTimeOffset.UtcNow));
        }
        finally
        {
            _relayGate.Release();
        }
    }

    private async Task<bool> ApproveRelayActionAsync(BrowserRelayApprovalRequest req, CancellationToken ct)
    {
        if (_activeSession?.Chat is not NativeCSharpChatSession native)
            return false;
        if (native.ExecutionMode == "full")
            return true;
        return await native.ConfirmExternalActionAsync(
            "外部浏览器控制确认",
            $"允许代理在 {req.Host} ({req.Address}) 上执行 {req.Action}？",
            "external_browser_action",
            req.Address,
            ct).ConfigureAwait(false);
    }

    private Task<string> HandleCollectAsync(BrowserRelayCollectRequest req)
    {
        var (formattedText, savedImages) = BrowserRelayCaptureStore.SaveAndFormat(_layout, req);
        var callback = _collectCallback;
        if (callback is null)
            return Task.FromResult("FUI 当前无活动会话，浏览器引用已保存。");

        callback(formattedText, savedImages.Count, req.Title);
        return Task.FromResult(savedImages.Count > 0
            ? $"已注入 FUI 当前会话上下文并保存 {savedImages.Count} 张截图。"
            : "已注入 FUI 当前会话上下文。");
    }

    public void Retain() => Interlocked.Increment(ref _references);

    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Decrement(ref _references) != 0)
            return;
        Interaction.DetachAll();
        BrowserRelayEndpointRegistry.Unregister(_endpointPath);
        _endpointPath = null;
        await _relay.DisposeAsync().ConfigureAwait(false);
        await _relaySessions.DisposeAsync().ConfigureAwait(false);
        _relayGate.Dispose();
        await Plugins.DisposeAsync().ConfigureAwait(false);
    }
}
