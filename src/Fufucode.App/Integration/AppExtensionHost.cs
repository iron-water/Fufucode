using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Features.Extensions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Diagnostics;
using Fufucode.Core.Diagnostics.Perf;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Integration;

/// <summary>
/// App 端组合根的扩展运行时宿主：同一数据根每进程只建一个 <see cref="ExtensionRuntime"/>，
/// 全部 <see cref="MainWindow"/> 共享其挂载点、后端工厂、工具与服务；
/// 宿主服务通过可切换代理提供，关闭一个窗口不会撤回其他窗口的桥或重启已激活扩展。
/// </summary>
public sealed class AppExtensionHost : IAsyncDisposable
{
    private static readonly object PoolGate = new();
    private static readonly Dictionary<string, AppExtensionHost> Pool = new(StringComparer.OrdinalIgnoreCase);
    private static AppExtensionHost? s_current;
    private static readonly UiExtensionRegistry FallbackUi = new();
    private static readonly Contributions<ExtensionContent> FallbackContents = new();

    private readonly string _dataRoot;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly List<IAsyncDisposable> _provided = [];
    private readonly SwitchableBrowserUseBridge _browserBridge = new();
    private readonly SwitchableExternalBrowserBridge _externalBrowserBridge = new();
    private readonly SwitchablePerfContextSource _perfContextSource = new();
    private int _references;
    private bool _started;
    private bool _disposed;

    public ExtensionRuntime Runtime { get; }
    public Contributions<ExtensionPage> Pages { get; } = new();
    public Contributions<ExtensionContent> Contents { get; } = new();
    public Contributions<ExtensionComposer> Composers { get; } = new();
    public UiExtensionRegistry Ui { get; } = new();
    public ComputerUseVirtualCursorRegistry ComputerCursors { get; } = new();

    /// <summary>自测接缝：在无外部语音进程时注入受控替身。</summary>
    internal static ISpeechService? SpeechOverrideForTesting { get; set; }

    public ISpeechService? ActiveSpeechService =>
        SpeechOverrideForTesting ?? Runtime.Services.Get<ISpeechService>();

    public IPerfMonitor? PerfMonitor => Runtime.Services.Get<IPerfMonitor>();

    public IScheduleStore? ScheduleStore => Runtime.Services.Get<IScheduleStore>();

    public string DataRoot => _dataRoot;

    public static AppExtensionHost? Current
    {
        get { lock (PoolGate) return s_current; }
    }

    public static UiExtensionRegistry CurrentUi => Current?.Ui ?? FallbackUi;

    public static Contributions<ExtensionContent> CurrentContents => Current?.Contents ?? FallbackContents;

    private AppExtensionHost(string dataRoot)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        Runtime = new ExtensionRuntime(new()
        {
            DataRoot = _dataRoot,
            Face = ExtensionFaces.App,
        });
        Runtime.Register(Pages);
        Runtime.Register(Contents);
        Runtime.Register(Composers);
        Runtime.Register(Ui);
    }

    public static AppExtensionHost Acquire(string dataRoot)
    {
        var key = Path.GetFullPath(dataRoot);
        lock (PoolGate)
        {
            if (!Pool.TryGetValue(key, out var host) || host._disposed)
            {
                host = new AppExtensionHost(key);
                Pool[key] = host;
            }
            host._references++;
            s_current = host;
            return host;
        }
    }

    public static AppExtensionHost? TryGet(string? dataRoot)
    {
        lock (PoolGate)
        {
            if (!string.IsNullOrWhiteSpace(dataRoot) &&
                Pool.TryGetValue(Path.GetFullPath(dataRoot), out var host) && !host._disposed)
                return host;
            return s_current is { _disposed: false } current ? current : null;
        }
    }

    public void EnsureStarted(string? projectPath) =>
        Task.Run(() => EnsureStartedAsync(projectPath)).GetAwaiter().GetResult();

    public async Task EnsureStartedAsync(string? projectPath, CancellationToken cancellationToken = default)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                if (!string.IsNullOrWhiteSpace(projectPath))
                    await Runtime.SetProjectAsync(projectPath).ConfigureAwait(false);
                return;
            }
            _provided.Add(await Runtime.ProvideAsync<IComputerUseCursorRegistry>(ComputerCursors, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<BrowserUseBridge>(_browserBridge, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<ExternalBrowserBridge>(_externalBrowserBridge, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<IPerfContextSource>(_perfContextSource, cancellationToken).ConfigureAwait(false));
            _started = true;
            await Runtime.StartAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }
        finally { _startGate.Release(); }
    }

    public IDisposable AttachBrowserBridge(BrowserUseBridge bridge) => _browserBridge.Attach(bridge);

    public IDisposable AttachExternalBrowserBridge(ExternalBrowserBridge bridge) => _externalBrowserBridge.Attach(bridge);

    public IDisposable AttachPerfContextSource(IPerfContextSource source) => _perfContextSource.Attach(source);

    public async ValueTask ReleaseAsync()
    {
        bool shouldDispose;
        lock (PoolGate)
        {
            if (_references > 0) _references--;
            shouldDispose = _references == 0;
            if (shouldDispose)
            {
                if (Pool.TryGetValue(_dataRoot, out var existing) && ReferenceEquals(existing, this))
                    Pool.Remove(_dataRoot);
                if (ReferenceEquals(s_current, this))
                    s_current = Pool.Values.LastOrDefault(h => !h._disposed);
            }
        }
        if (shouldDispose) await DisposeAsync().ConfigureAwait(false);
    }

    public static async ValueTask DisposeAllAsync()
    {
        AppExtensionHost[] all;
        lock (PoolGate)
        {
            all = Pool.Values.ToArray();
            Pool.Clear();
            s_current = null;
        }
        foreach (var host in all)
        {
            try { await host.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            for (var i = _provided.Count - 1; i >= 0; i--)
            {
                try { await _provided[i].DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
            _provided.Clear();
            await Runtime.DisposeAsync().ConfigureAwait(false);
        }
        finally { _startGate.Release(); }
    }

    private sealed class SwitchableBrowserUseBridge : BrowserUseBridge
    {
        private readonly object _gate = new();
        private readonly List<BrowserUseBridge> _stack = [];

        public IDisposable Attach(BrowserUseBridge bridge)
        {
            lock (_gate) _stack.Add(bridge);
            return new DetachHandle(() => { lock (_gate) _stack.Remove(bridge); });
        }

        private BrowserUseBridge? Active()
        {
            lock (_gate) return _stack.Count > 0 ? _stack[^1] : null;
        }

        public override Task<string?> CallCdpAsync(string method, string parametersJson, CancellationToken cancellationToken = default) =>
            Active()?.CallCdpAsync(method, parametersJson, cancellationToken)
            ?? Task.FromResult<string?>("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string?> EvaluateAsync(string javaScript, CancellationToken cancellationToken = default) =>
            Active()?.EvaluateAsync(javaScript, cancellationToken)
            ?? Task.FromResult<string?>("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<bool> NavigateAsync(string url, CancellationToken cancellationToken = default) =>
            Active()?.NavigateAsync(url, cancellationToken) ?? Task.FromResult(false);

        public override Task<string> ClickAsync(string selector, CancellationToken cancellationToken = default) =>
            Active()?.ClickAsync(selector, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> TypeAsync(string selector, string text, bool clear, CancellationToken cancellationToken = default) =>
            Active()?.TypeAsync(selector, text, clear, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> ScreenshotAsync(string? format = null, CancellationToken cancellationToken = default) =>
            Active()?.ScreenshotAsync(format, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> GetStateAsync(CancellationToken cancellationToken = default) =>
            Active()?.GetStateAsync(cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> ScrollAsync(int deltaX, int deltaY, CancellationToken cancellationToken = default) =>
            Active()?.ScrollAsync(deltaX, deltaY, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> HoverAsync(string selector, CancellationToken cancellationToken = default) =>
            Active()?.HoverAsync(selector, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> KeyAsync(string key, string? selector = null, bool ctrl = false, bool shift = false,
            bool alt = false, bool meta = false, CancellationToken cancellationToken = default) =>
            Active()?.KeyAsync(key, selector, ctrl, shift, alt, meta, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> SelectAsync(string selector, string value, CancellationToken cancellationToken = default) =>
            Active()?.SelectAsync(selector, value, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> WaitAsync(string selector, int timeoutMs, CancellationToken cancellationToken = default) =>
            Active()?.WaitAsync(selector, timeoutMs, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> GetDomAsync(string? selector, int maxText, int maxHtml, CancellationToken cancellationToken = default) =>
            Active()?.GetDomAsync(selector, maxText, maxHtml, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");
    }

    private sealed class SwitchableExternalBrowserBridge : ExternalBrowserBridge
    {
        private readonly object _gate = new();
        private readonly List<ExternalBrowserBridge> _stack = [];

        public IDisposable Attach(ExternalBrowserBridge bridge)
        {
            lock (_gate) _stack.Add(bridge);
            return new DetachHandle(() => { lock (_gate) _stack.Remove(bridge); });
        }

        private ExternalBrowserBridge? Active()
        {
            lock (_gate) return _stack.Count > 0 ? _stack[^1] : null;
        }

        public override bool IsConnected => Active()?.IsConnected == true;

        public override string? LastPageHost => Active()?.LastPageHost;

        public override Task<string> ExecuteAsync(string action, string argumentsJson, CancellationToken cancellationToken = default) =>
            Active()?.ExecuteAsync(action, argumentsJson, cancellationToken)
            ?? Task.FromResult("{\"error\":\"外部浏览器控制桥尚未启动。\"}");
    }

    private sealed class SwitchablePerfContextSource : IPerfContextSource
    {
        private readonly object _gate = new();
        private readonly List<IPerfContextSource> _stack = [];

        public IDisposable Attach(IPerfContextSource source)
        {
            lock (_gate) _stack.Add(source);
            return new DetachHandle(() => { lock (_gate) _stack.Remove(source); });
        }

        public PerfSessionContext ReadSessionContext()
        {
            IPerfContextSource? active;
            lock (_gate) active = _stack.Count > 0 ? _stack[^1] : null;
            return active?.ReadSessionContext() ?? new PerfSessionContext(null, null, null, null, ContextSnapshot.Empty);
        }
    }

    private sealed class DetachHandle(Action detach) : IDisposable
    {
        private Action? _detach = detach;
        public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
    }
}
