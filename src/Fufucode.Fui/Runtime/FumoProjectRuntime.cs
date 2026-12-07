using System.Net;
using System.Security.Cryptography;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

/// <summary>One extension runtime, session manager, and shared browser relay host per workbench runtime.</summary>
internal sealed class FumoProjectRuntime
{
    private readonly AppDataLayout _layout;
    private readonly string? _checkpointsMode;
    private readonly string _relayToken;
    private readonly BrowserRelayDeviceStore _relayDevices;
    private readonly BrowserRelaySessionService _relaySessions;
    private readonly BrowserRelayServer _relay;
    private readonly SemaphoreSlim _relayGate = new(1, 1);

    private int _references = 1; // The initial opener owns one temporary reference.
    private volatile PersistentSession? _activeSession;
    private volatile Action<string, int, string>? _collectCallback;
    private string? _endpointPath;
    private IAsyncDisposable? _relayBridgeRegistration;

    public PersistentSessionManager Manager { get; }
    public ExtensionRuntime Extensions { get; }
    public FuiExtensionInteraction Interaction { get; }
    public ICredentialResolver Credentials { get; }
    public BrowserRelayServer Relay => _relay;

    /// <summary>测试接缝：按扩展 ID 注入内存夹具，不加载磁盘程序集。</summary>
    internal static IReadOnlyDictionary<string, Func<IReadOnlyList<IExtension>>>? ExtensionFactoriesForTesting { get; set; }

    public FumoProjectRuntime(AppDataLayout layout, string? checkpointsMode = null)
    {
        _layout = layout;
        _checkpointsMode = checkpointsMode;
        Credentials = new LocalMagpieCredentialResolver(layout);
        // null asks Core to discover an external backend; explicit empty paths disable discovery.
        Manager = new("", "", layout, credentialResolver: Credentials,
            ompExecutablePath: "", claudeExecutablePath: "", codexExecutablePath: "", dshExecutablePath: "");
        Manager.ClientName = "fui";
        Interaction = new FuiExtensionInteraction();
        Extensions = new ExtensionRuntime(new()
        {
            DataRoot = layout.Root,
            Face = ExtensionFaces.Fui,
            Factories = ExtensionFactoriesForTesting,
            Interaction = () => Interaction,
        });
        Manager.Backends = Extensions.Backends;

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
            IsExternalBrowserEnabled = () => Extensions.IsActive("agent.browser-use"),
            AllowEvaluate = () => false,
            ScreenshotPolicy = () => "ask",
            SitePermissionEvaluator = _ => "approval",
            ApprovalHandler = ApproveRelayActionAsync,
            CollectHandler = HandleCollectAsync
        };

        Manager.BindKernel = (project, _) => Extensions.Bind(new KernelHost("fui", project.Path) { CheckpointsMode = _checkpointsMode });
        // Keep the immutable system prompt 100% identical across Desktop App, FUI, and CLI
        // so shared sessions and prompt caches remain consistent across hosts.
    }

    public async Task StartAsync(string projectPath, CancellationToken cancellationToken)
    {
        _relayBridgeRegistration ??= await Extensions.ProvideAsync<ExternalBrowserBridge>(_relay, cancellationToken)
            .ConfigureAwait(false);
        await Extensions.StartAsync(projectPath, cancellationToken).ConfigureAwait(false);
        FuiDiagramHost.Default.Attach(Extensions);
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
        FuiDiagramHost.Default.Detach(Extensions);
        BrowserRelayEndpointRegistry.Unregister(_endpointPath);
        _endpointPath = null;
        if (_relayBridgeRegistration is { } reg)
        {
            _relayBridgeRegistration = null;
            await reg.DisposeAsync().ConfigureAwait(false);
        }
        await _relay.DisposeAsync().ConfigureAwait(false);
        await _relaySessions.DisposeAsync().ConfigureAwait(false);
        _relayGate.Dispose();
        await Extensions.DisposeAsync().ConfigureAwait(false);
    }
}
