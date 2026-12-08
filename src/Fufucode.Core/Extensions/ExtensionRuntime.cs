using Fufucode.Core.Backend;
using System.Text;
using Fufucode.Core.Services;

namespace Fufucode.Core.Extensions;

public sealed record ExtensionRuntimeOptions
{
    public required string DataRoot { get; init; }

    /// <summary>本端标识（<see cref="ExtensionFaces"/>）；null 为只加载无头部件的宿主。</summary>
    public string? Face { get; init; }

    /// <summary>扩展根目录；null 用 <see cref="ExtensionCatalog.DefaultRoots"/>。</summary>
    public IReadOnlyList<string>? Roots { get; init; }

    /// <summary>测试夹具：按 id 直接给出部件，不加载程序集（清单仍从根目录读取）。</summary>
    public IReadOnlyDictionary<string, Func<IReadOnlyList<IExtension>>>? Factories { get; init; }

    public Func<IExtensionInteraction?>? Interaction { get; init; }

    /// <summary>是否监视 extensions.json 以接收其他进程的启停。</summary>
    public bool WatchState { get; init; } = true;

    /// <summary>是否在当前进程加载扩展的 <c>fumo</c> 无头部件；仅渲染界面部件的客户端（如桌面 App）设为 false，把无头部件统一交给 <c>FumoHost</c>。</summary>
    public bool LoadFumoParts { get; init; } = true;

    /// <summary>可选激活过滤器：返回 false 的扩展仍保留在目录清单中，但不在此进程激活（例如客户端跳过由 FumoHost 托管的纯无头扩展）。</summary>
    public Func<ExtensionPackage, bool>? ActivationFilter { get; init; }
}

public enum ExtensionPhase { Disabled, Unavailable, Waiting, Active, Failed }

/// <summary>市场与诊断用的单个扩展快照。</summary>
public sealed record ExtensionStatus(
    ExtensionPackage Package,
    bool Enabled,
    bool ExplicitChoice,
    bool Offered,
    ExtensionPhase Phase,
    string? Error)
{
    public string Id => Package.Id;
    public ExtensionManifest Manifest => Package.Manifest;
    public bool IsActive => Phase == ExtensionPhase.Active;
}

/// <summary>
/// 每进程一个扩展运行时（App 组合根、FUI、CLI 各一个）。
/// 宿主分三阶段：先经 <see cref="ProvideAsync{T}"/> 提供宿主服务 → <see cref="StartAsync"/> → 就绪。
/// 启停、项目切换与重新扫描都进同一个异步串行收敛器；锁内只做异步等待，事件在锁外触发。
/// </summary>
public sealed class ExtensionRuntime : IAsyncDisposable
{
    private sealed class Active(ExtensionPackage package, IAsyncDisposable registration, ExtensionLoadContext? context)
    {
        public ExtensionPackage Package { get; } = package;
        public IAsyncDisposable Registration { get; } = registration;
        public ExtensionLoadContext? LoadContext { get; } = context;
    }

    private readonly ExtensionRuntimeOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Active> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Type, object> _registries = [];
    private ExtensionCatalog _catalog;
    private bool _started;
    private bool _disposed;

    public ExtensionRuntime(ExtensionRuntimeOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        State = new ExtensionStateStore(options.DataRoot, options.WatchState);
        _catalog = ExtensionCatalog.Scan(options.Roots ?? ExtensionCatalog.DefaultRoots(AppContext.BaseDirectory));
        Register(Tools);
        Register(Prompts);
        Register(Settings);
        Register(Panels);
        Register(Backends);
        Register(Diagrams);
        State.Changed += OnStateChanged;
    }

    public string? Face => _options.Face;
    public string DataRoot => _options.DataRoot;
    public bool IsWatchEnabled => _options.WatchState;
    public bool LoadsFumoParts => _options.LoadFumoParts;
    public KernelServices Services { get; } = new();
    public ExtensionStateStore State { get; }
    public ExtensionProject Project { get; } = new(null);
    public ExtensionCatalog Catalog => _catalog;

    public ExtensionTools Tools { get; } = new();
    public Contributions<ExtensionPromptSection> Prompts { get; } = new();
    public Contributions<ExtensionSettingsSection> Settings { get; } = new();
    public Contributions<ExtensionPanel> Panels { get; } = new();
    public ExternalBackends Backends { get; } = new();
    public Contributions<DiagramRenderer> Diagrams { get; } = new();

    /// <summary>启停、激活结果或目录变化后触发；在后台线程、锁外。</summary>
    public event Action? Changed;

    /// <summary>端专属挂载点（页面、输入栏、渲染器等）由端创建后登记，扩展经作用域取用。须在启动前调用。</summary>
    public T Register<T>(T registry) where T : class
    {
        if (_started) throw new InvalidOperationException("挂载点必须在启动前登记。");
        _registries[typeof(T)] = registry;
        return registry;
    }

    /// <summary>提供宿主服务；返回的句柄撤回该服务，声明了它的扩展随之重新激活。</summary>
    public ValueTask<IAsyncDisposable> ProvideAsync<T>(T value, CancellationToken cancellationToken = default) where T : class =>
        Services.ProvideAsync(value ?? throw new ArgumentNullException(nameof(value)), cancellationToken);

    public async Task StartAsync(string? projectPath, CancellationToken cancellationToken = default)
    {
        Project.Set(projectPath);
        _started = true;
        await ConvergeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>切换项目只更新 <see cref="ExtensionContext.Project"/>，扩展不重启。</summary>
    public Task SetProjectAsync(string? projectPath)
    {
        Project.Set(projectPath);
        return Task.CompletedTask;
    }

    /// <summary>从磁盘重读 extensions.json 并按最新启用态收敛（供关闭文件监视的客户端在宿主演变更后主动同步）。</summary>
    public async Task ReloadStateAsync(CancellationToken cancellationToken = default)
    {
        State.Reload();
        if (!_started || _disposed) return;
        await ConvergeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default)
    {
        if (_catalog.Find(id) is null) throw new ArgumentException($"没有找到扩展 '{id}'。", nameof(id));
        State.SetEnabled(id, enabled);
        await ConvergeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>清除显式启停覆写并回到清单默认值。</summary>
    public async Task ResetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_catalog.Find(id) is null) throw new ArgumentException($"没有找到扩展 '{id}'。", nameof(id));
        State.Reset(id);
        await ConvergeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>重新扫描根目录（部署更新后）；版本或目录变化的扩展重新加载。</summary>
    public async Task RescanAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _catalog = ExtensionCatalog.Scan(_catalog.Roots);
            foreach (var (id, active) in _active.ToArray())
            {
                var current = _catalog.Find(id);
                if (current is null || current.Manifest.Version != active.Package.Manifest.Version ||
                    !string.Equals(current.Directory, active.Package.Directory, StringComparison.OrdinalIgnoreCase))
                    await StopLockedAsync(id).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
        await ConvergeAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<ExtensionStatus> List()
    {
        var status = Services.Status.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        return _catalog.All.Select(package =>
        {
            var enabled = State.IsEnabled(package.Manifest);
            var offered = package.Manifest.IsOfferedOn(Face);
            string? error;
            lock (_errors) _errors.TryGetValue(package.Id, out error);
            var phase = !offered ? ExtensionPhase.Unavailable
                : error is not null ? ExtensionPhase.Failed
                : !enabled ? ExtensionPhase.Disabled
                : status.TryGetValue(ModuleId(package.Id), out var node) && node.State == ModuleState.Active ? ExtensionPhase.Active
                : ExtensionPhase.Waiting;
            return new ExtensionStatus(package, enabled, State.Explicit(package.Id) is not null, offered, phase, error);
        }).ToArray();
    }

    /// <summary>会话绑定：宿主服务即本运行时的服务表，扩展工具与扩展 System 段实时拉取。</summary>
    public ChatKernelBinding Bind(KernelHost host) =>
        new(host with { ApplicationServices = Services }, () => Tools.Capabilities, ComposePrompt);

    public ExtensionStatus? Status(string id) => List().FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    public bool IsActive(string id) => Status(id)?.IsActive == true;

    /// <summary>当前激活扩展的 System 片段：清单 prompt 与动态段，按扩展 id 稳定排序，供会话尾部拉取。</summary>
    public string? ComposePrompt()
    {
        var active = List().Where(s => s.IsActive).ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var parts = new List<(string Id, string Name, string Text)>();
        foreach (var status in active.Values)
            if (!string.IsNullOrWhiteSpace(status.Manifest.Prompt)) parts.Add((status.Id, status.Manifest.Name, status.Manifest.Prompt));
        foreach (var (id, section) in Prompts.Entries)
            if (active.TryGetValue(id, out var owner) && section.Build() is { Length: > 0 } text) parts.Add((id, owner.Manifest.Name, text));
        if (parts.Count == 0) return null;
        parts.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
        if (parts.Count == 1) return parts[0].Text;
        var builder = new StringBuilder();
        foreach (var (_, name, text) in parts)
        {
            if (builder.Length > 0) builder.Append("\n\n");
            builder.Append("## 扩展：").Append(name).Append('\n').Append(text);
        }
        return builder.ToString();
    }

    private void OnStateChanged()
    {
        if (!_started || _disposed) return;
        _ = Task.Run(async () =>
        {
            try { await ConvergeAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("扩展收敛失败：{0}", error); }
        });
    }

    private async Task ConvergeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var desired = Desired();
            foreach (var id in StopOrder(_active.Keys.Where(id => !desired.ContainsKey(id)).ToArray()))
                await StopLockedAsync(id).ConfigureAwait(false);
            lock (_errors)
                foreach (var id in _errors.Keys.Where(id => !desired.ContainsKey(id)).ToArray()) _errors.Remove(id);
            foreach (var package in StartOrder(desired.Values))
            {
                if (_active.ContainsKey(package.Id)) continue;
                lock (_errors) if (_errors.ContainsKey(package.Id)) continue;
                await StartLockedAsync(package, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>启用、本端可用、依赖全部满足的扩展（迭代到不动点）。</summary>
    private Dictionary<string, ExtensionPackage> Desired()
    {
        var desired = _catalog.All.Where(p => p.Manifest.IsOfferedOn(Face) && State.IsEnabled(p.Manifest) &&
                                              (_options.ActivationFilter is null || _options.ActivationFilter(p)))
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        bool removed;
        do
        {
            removed = false;
            foreach (var package in desired.Values.ToArray())
            {
                if (package.Manifest.Requires.All(desired.ContainsKey)) continue;
                desired.Remove(package.Id);
                removed = true;
            }
        } while (removed);
        return desired;
    }

    private static IEnumerable<ExtensionPackage> StartOrder(IEnumerable<ExtensionPackage> packages)
    {
        var pending = packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count > 0)
        {
            var ready = pending.Values.Where(p => p.Manifest.Requires.All(r => done.Contains(r) || !pending.ContainsKey(r)))
                .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            if (ready.Length == 0) yield break; // 依赖成环：都不启动。
            foreach (var package in ready)
            {
                pending.Remove(package.Id);
                done.Add(package.Id);
                yield return package;
            }
        }
    }

    /// <summary>依赖方先停。</summary>
    private IEnumerable<string> StopOrder(IReadOnlyList<string> ids) =>
        StartOrder(ids.Select(id => _active[id].Package)).Reverse().Select(p => p.Id).ToArray();

    private static string ModuleId(string id) => "ext:" + id;

    private async Task StartLockedAsync(ExtensionPackage package, CancellationToken cancellationToken)
    {
        ExtensionLoadContext? loadContext = null;
        try
        {
            IReadOnlyList<IExtension> parts;
            if (_options.Factories is { } factories && factories.TryGetValue(package.Id, out var factory))
            {
                parts = factory();
            }
            else
            {
                loadContext = new ExtensionLoadContext(package.Id, package.Directory);
                var list = new List<IExtension>();
                if (_options.LoadFumoParts && package.Manifest.Fumo is { } fumo) list.Add(loadContext.CreatePart(fumo));
                if (package.Manifest.FaceAssembly(Face) is { } face &&
                    (!_options.LoadFumoParts || !string.Equals(face, package.Manifest.Fumo, StringComparison.OrdinalIgnoreCase)))
                    list.Add(loadContext.CreatePart(face));
                parts = list;
            }

            var interaction = _options.Interaction?.Invoke();
            var module = new ServiceModule(ModuleId(package.Id),
                parts.SelectMany(p => p.Provides).Distinct().Select(type => new ServiceSlot(type)).ToArray(),
                parts.SelectMany(p => p.Requires).Distinct().ToArray(),
                parts.SelectMany(p => p.Optional).Distinct().ToArray(),
                async (life, token) =>
                {
                    var context = new ExtensionContext(package.Id, package.Directory, DataRoot, Face, Project, interaction);
                    var scope = new ExtensionScope(context, life, Resolve);
                    foreach (var part in parts) await part.ActivateAsync(scope, token).ConfigureAwait(false);
                });
            var registration = await Services.RegisterAsync(module, cancellationToken).ConfigureAwait(false);
            if (Services.Status.FirstOrDefault(s => s.Id == module.Id)?.Error is { } failure)
            {
                await registration.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException(failure);
            }
            _active[package.Id] = new Active(package, registration, loadContext);
            lock (_errors) _errors.Remove(package.Id);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            loadContext?.Unload();
            lock (_errors) _errors[package.Id] = error is AggregateException { InnerExceptions.Count: 1 } single ? single.InnerExceptions[0].Message : error.Message;
        }
    }

    private async Task StopLockedAsync(string id)
    {
        if (!_active.Remove(id, out var active)) return;
        try { await active.Registration.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { lock (_errors) _errors[id] = "停用时清理失败：" + error.Message; }
        active.LoadContext?.Unload();
    }

    /// <summary>作用域取用顺序：运行时挂载点、宿主服务表本身（工作区服务等需要它），再是已发布的服务。</summary>
    private object? Resolve(Type type) =>
        _registries.TryGetValue(type, out var registry) ? registry
        : type == typeof(KernelServices) ? Services
        : Services.Get(type);

    /// <summary>重试先前激活失败的扩展（例如用户修好了外部依赖）。</summary>
    public async Task RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_errors) _errors.Remove(id);
        await ConvergeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        State.Changed -= OnStateChanged;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var id in StopOrder(_active.Keys.ToArray()).ToArray()) await StopLockedAsync(id).ConfigureAwait(false);
            await Services.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            State.Dispose();
        }
    }
}
