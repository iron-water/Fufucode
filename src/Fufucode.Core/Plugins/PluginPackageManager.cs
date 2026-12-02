using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Tasks;

namespace Fufucode.Core.Plugins;

/// <summary>校验载荷后安装并激活；失败恢复旧版本，状态和加载错误不伪装为成功。</summary>
public sealed class PluginPackageManager : IAsyncDisposable
{
    /// <summary>
    /// 协同核心（唯一路由/去重/审计点）。作为宿主服务常驻，不依赖任何连接插件是否启用。
    /// 两个连接插件在激活时注册自己；未注册时核心只是空转，不影响既有功能。
    /// </summary>
    public static CompanionCore CompanionCore { get; } = new();

    /// <summary>
    /// 当前激活的语音朗读服务（service.speech-synthesis 插件注册）。
    /// 未安装或已停用时为 null，宿主据此隐藏朗读入口，而不是显示一个不可用的替身。
    /// </summary>
    public static ISpeechService? ActiveSpeechService { get; set; }

    // 进程级工厂登记表：键是插件 id，数量受市场目录限制；提供注销入口供测试/卸载清理，
    // 避免宿主生命周期内重复登记留下无法回收的闭包。
    private static readonly ConcurrentDictionary<string, Func<IPluginPackage>> _registeredFactories = new(StringComparer.OrdinalIgnoreCase);

    private sealed record ActivePluginEntry(
        PluginManifest Manifest,
        IPluginPackage? Package,
        IPluginViewAdapter? Adapter,
        PluginScope Scope,
        PluginPackageContext Context,
        bool AdapterLoaded);

    private readonly AppDataLayout _layout;
    private readonly PluginToolRegistry _toolRegistry;
    private readonly PluginStateStore _stateStore;
    private readonly PluginDependencyStore _dependencyStore;
    private readonly string? _hostAdapter;
    private readonly bool _toolHostOnly;
    private volatile Func<Type, object?>? _serviceResolver;
    private volatile IPluginInteraction? _interaction;
    private volatile Func<IPluginInteraction?>? _interactionResolver;

    /// <summary>
    /// 宿主服务解析器：组合根可以在构造后注入（例如性能监控插件需要的宿主桥）。
    /// 插件激活时通过 <see cref="PluginPackageContext.GetService{T}"/> 取得。
    /// </summary>
    public Func<Type, object?>? ServiceResolver
    {
        get => _serviceResolver;
        set => _serviceResolver = value;
    }

    /// <summary>宿主无关交互原语实例；激活时注入到 <see cref="PluginPackageContext.Interaction"/>。</summary>
    public IPluginInteraction? Interaction
    {
        get => _interaction;
        set => _interaction = value;
    }

    /// <summary>宿主无关交互原语延迟解析器（优先级高于静态 <see cref="Interaction"/>）。</summary>
    public Func<IPluginInteraction?>? InteractionResolver
    {
        get => _interactionResolver;
        set => _interactionResolver = value;
    }

    /// <summary>当前宿主声明的视图适配器标识（如 "avalonia"），无头宿主为 null。</summary>
    public string? HostAdapter => _hostAdapter;

    private readonly Dictionary<string, ActivePluginEntry> _activePlugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hostViewOnlyPlugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PluginPageContribution> _pageContributions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PluginComposerContribution> _composerContributions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssemblyLoadContext> _loadContexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _loadErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _changing;

    /// <summary>
    /// 页面贡献装饰钩子：宿主可包装插件返回的贡献（例如把页面包装进自己的持久化层、
    /// 为设置页提供额外内容）。Core 不引用任何具体插件。
    /// </summary>
    public static Func<string, IPluginPackage?, PluginPageContribution?, PluginPageContribution?>? PageDecorator { get; set; }

    /// <summary>已激活插件的页面贡献发生变化（激活、停用、更新）。宿主据此挂载/卸载页面。</summary>
    public event Action? PagesChanged;

    /// <summary>页面贡献集合发生变化（插件激活/停用/更新）。事件可能在非 UI 线程触发。</summary>
    public event Action? PageContributionsChanged;

    /// <summary>已激活插件的输入栏贡献发生变化（激活、停用、更新）。宿主据此刷新输入栏菜单。</summary>
    public event Action? ComposerContributionsChanged;

    public PluginPackageManager(
        AppDataLayout layout,
        PluginToolRegistry toolRegistry,
        PluginStateStore? stateStore = null,
        Func<Type, object?>? serviceResolver = null,
        bool hostSupportsUi = true,
        bool toolHostOnly = false,
        string? hostAdapter = null,
        IPluginInteraction? interaction = null,
        Func<IPluginInteraction?>? interactionResolver = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _stateStore = stateStore ?? new(layout);
        _dependencyStore = new(layout.PluginsDirectory);
        _serviceResolver = serviceResolver;
        _toolHostOnly = toolHostOnly;
        _hostAdapter = hostAdapter is not null
            ? (string.IsNullOrWhiteSpace(hostAdapter) ? null : hostAdapter.Trim())
            : (hostSupportsUi ? "avalonia" : null);
        _interaction = interaction;
        _interactionResolver = interactionResolver;
        _stateStore.Changed += SyncActivePlugins;
        PluginStateNotifier.Changed += OnNotifiedStateChanged;
    }

    private void OnNotifiedStateChanged()
    {
        // 设置页、浏览器和工作区宿主各自持有一个管理器；跨实例写入后先刷新
        // 本地快照，再让统一 Changed 链路收敛工具和页面贡献。
        _stateStore.Reload();
    }

    public AppDataLayout Layout => _layout;
    public PluginStateStore StateStore => _stateStore;
    public PluginDependencyStore DependencyStore => _dependencyStore;
    public IReadOnlyDictionary<string, string> LoadErrors => _loadErrors;

    /// <summary>当前活动插件贡献的工作区页面；宿主据此动态注册/移除页面，不在应用里静态写死。</summary>
    public IReadOnlyDictionary<string, PluginPageContribution> PageContributions
    {
        get { lock (_gate) return new Dictionary<string, PluginPageContribution>(_pageContributions, StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>诊断：当前已激活的插件 id。</summary>
    public IReadOnlyCollection<string> GetActivePluginIds()
    {
        lock (_gate) return _activePlugins.Keys.ToArray();
    }

    /// <summary>诊断：当前仅提供宿主视图适配器、因此在当前宿主跳过的插件 id。</summary>
    public IReadOnlyCollection<string> GetHostViewOnlyPluginIds()
    {
        lock (_gate) return _hostViewOnlyPlugins.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>当前已装载插件（含仅视图跳过项）的真实运行快照。</summary>
    public IReadOnlyList<PluginRuntimeSnapshot> GetActivePluginSnapshots()
    {
        lock (_gate)
        {
            var snapshots = new List<PluginRuntimeSnapshot>(_activePlugins.Count + _hostViewOnlyPlugins.Count);
            foreach (var entry in _activePlugins)
            {
                snapshots.Add(new PluginRuntimeSnapshot(
                    entry.Key,
                    entry.Value.Scope.ToolCount,
                    entry.Value.Scope.HasPageContribution,
                    entry.Value.Scope.HasComposerContribution,
                    entry.Value.Scope.HasSettingsSection,
                    entry.Value.Scope.HasDataPanel,
                    IsHostViewOnly: false,
                    AdapterLoaded: entry.Value.AdapterLoaded));
            }
            foreach (var id in _hostViewOnlyPlugins)
            {
                if (_activePlugins.ContainsKey(id)) continue;
                snapshots.Add(new PluginRuntimeSnapshot(
                    id,
                    ToolCount: 0,
                    HasPageContribution: false,
                    HasComposerContribution: false,
                    HasSettingsSection: false,
                    HasDataPanel: false,
                    IsHostViewOnly: true,
                    AdapterLoaded: false));
            }
            snapshots.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
            return snapshots;
        }
    }

    /// <summary>页面贡献被宿主就地替换后，让页面宿主重新同步（不触发插件激活/停用事件）。</summary>
    public void RequestPageResync() => PageContributionsChanged?.Invoke();

    /// <summary>指定插件的页面贡献；未激活或未贡献页面时返回 null。</summary>
    public PluginPageContribution? PageContribution(string pluginId)
    {
        lock (_gate) return _pageContributions.TryGetValue(pluginId, out var page) ? page : null;
    }

    public bool TryGetComposerContribution(string pluginId, out PluginComposerContribution contribution)
    {
        lock (_gate) return _composerContributions.TryGetValue(pluginId, out contribution!);
    }

    public static void RegisterPackageFactory(string pluginId, Func<IPluginPackage> factory)
    {
        PluginPathGuard.Segment(pluginId);
        _registeredFactories[pluginId] = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <summary>注销进程级包工厂；未登记时为空操作。</summary>
    public static void UnregisterPackageFactory(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        _registeredFactories.TryRemove(pluginId, out _);
    }

    private string Target(string id) => PluginPathGuard.Within(_layout.PluginsDirectory, PluginPathGuard.Segment(id));

    private static void Known(string id)
    {
        PluginPathGuard.Segment(id);
        if (PluginMarketplaceCatalog.Find(id) is null) throw new ArgumentException($"未知插件 '{id}'。");
    }

    public bool HasPhysicalPayload(string pluginId) => File.Exists(Path.Combine(Target(pluginId), "manifest.json"));

    public void InstallPackage(string pluginId, string? sourcePayloadDirectory = null)
    {
        Known(pluginId);
        lock (_gate)
        {
            var definition = PluginMarketplaceCatalog.Find(pluginId)!;
            if (definition.IsEmbedded)
            {
                if (_stateStore.GetState(pluginId).IsInstalled)
                    throw new InvalidOperationException("插件已安装，请使用启用或停用操作。");
                _stateStore.Install(pluginId);
                return;
            }
            if (_stateStore.GetState(pluginId).IsInstalled && HasPhysicalPayload(pluginId))
                throw new InvalidOperationException("插件已安装，请使用更新操作。");
            Deploy(pluginId, sourcePayloadDirectory, update: false);
        }
    }

    public void UpdatePackage(string pluginId, string? newSourcePayloadDirectory = null)
    {
        Known(pluginId);
        lock (_gate)
        {
            if (!_stateStore.GetState(pluginId).IsInstalled || !HasPhysicalPayload(pluginId))
                throw new InvalidOperationException($"插件 '{pluginId}' 尚未安装。");
            Deploy(pluginId, newSourcePayloadDirectory, update: true);
        }
    }

    private void Deploy(string id, string? sourceDirectory, bool update)
    {
        var target = Target(id);
        var staging = PluginPathGuard.Within(_layout.PluginsDirectory, ".staging", id + "-" + Guid.NewGuid().ToString("N"));
        var backup = staging + ".backup";
        // 只有用户显式写过的状态才能在失败时回滚；默认/计算状态回写会伪造“用户已卸载”，
        // 使后续启动不再自动播种默认插件。
        var hadExplicitState = _stateStore.TryGetStoredState(id, out var storedState);
        var previous = hadExplicitState ? storedState : _stateStore.GetState(id);
        var wasActive = _activePlugins.ContainsKey(id);
        var oldDeps = wasActive && _activePlugins[id].Package is { } oldPackage
            ? oldPackage.Dependencies.ToArray()
            : Array.Empty<PluginDependencyDeclaration>();
        var acquired = new List<PluginDependencyDeclaration>();
        PluginManifest? manifest = null;
        IPluginPackage? preparedPackage = null;
        IPluginViewAdapter? preparedAdapter = null;
        AssemblyLoadContext? preparedContext = null;
        bool adapterLoaded = false;
        var swapped = false;
        _changing = true;
        try
        {
            var source = ResolveSourceDirectory(id, sourceDirectory);
            Directory.CreateDirectory(staging);
            if (source is not null)
            {
                CopyDirectory(source, staging);
            }
            else if (_registeredFactories.TryGetValue(id, out var factory))
            {
                File.WriteAllText(Path.Combine(staging, "manifest.json"),
                    JsonSerializer.Serialize(new { id, version = factory().Version, entryAssembly = id + ".dll" }));
            }
            else
            {
                throw new FileNotFoundException($"无法安装插件 '{id}'：没有可用的分发载荷。");
            }

            (manifest, preparedPackage, preparedAdapter, preparedContext, adapterLoaded) = ResolveFromDirectory(id, staging, validatePhysicalAdapters: true);
            var newDeps = preparedPackage?.Dependencies ?? Array.Empty<PluginDependencyDeclaration>();
            foreach (var dep in newDeps)
            {
                _dependencyStore.ResolveAndAcquire(dep, id, source);
                if (!oldDeps.Any(old => DependencyKey(old) == DependencyKey(dep))) acquired.Add(dep);
            }

            DeactivatePluginLocked(id);
            if (Directory.Exists(target)) Directory.Move(target, backup);
            Directory.Move(staging, target);
            swapped = true;

            if (!update || previous.IsEnabled)
            {
                ActivateResolved(id, manifest, preparedPackage, preparedAdapter, target, preparedContext, adapterLoaded);
            }
            else
            {
                preparedContext?.Unload();
            }
            preparedContext = null;

            _stateStore.RestoreState(previous with { IsInstalled = true, IsEnabled = !update || previous.IsEnabled, LastUpdatedUtc = DateTime.UtcNow });
        }
        catch (Exception error)
        {
            var recoveryErrors = new List<Exception>();
            try { DeactivatePluginLocked(id); } catch (Exception e) { recoveryErrors.Add(e); }
            preparedContext?.Unload();
            try
            {
                if (swapped && Directory.Exists(target)) Directory.Delete(target, true);
                if (Directory.Exists(backup)) Directory.Move(backup, target);
            }
            catch (Exception e) { recoveryErrors.Add(e); }
            try { _dependencyStore.ReleaseDependencies(id, acquired); } catch (Exception e) { recoveryErrors.Add(e); }
            try
            {
                if (hadExplicitState) _stateStore.RestoreState(previous);
                if (wasActive) ActivatePluginLocked(id);
            }
            catch (Exception e) { recoveryErrors.Add(e); }
            if (recoveryErrors.Count > 0)
                throw new AggregateException($"插件 '{id}' 操作失败，恢复未完成；保留目录 '{backup}' 供恢复。", new[] { error }.Concat(recoveryErrors));
            throw new InvalidOperationException($"插件 '{id}' 操作失败：{error.Message}。" +
                (update ? "已自动回滚并恢复上一版本可用状态。" : "未安装新插件，原状态已保留。"), error);
        }
        finally
        {
            _changing = false;
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }

        // Cleanup failures are reported as cleanup failures, never roll back a committed installation.
        try
        {
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            var keptDeps = preparedPackage?.Dependencies ?? Array.Empty<PluginDependencyDeclaration>();
            _dependencyStore.ReleaseDependencies(id, oldDeps.Where(old => !keptDeps.Any(dep => DependencyKey(dep) == DependencyKey(old))));
        }
        catch (Exception e) { throw new IOException($"插件已更新，但旧载荷/依赖清理未完成：{e.Message}", e); }
    }

    private static string DependencyKey(PluginDependencyDeclaration d) =>
        $"{d.PackageId}@{d.Version}/{d.TargetFileName ?? d.PackageId + ".dll"}".ToUpperInvariant();

    public void UninstallPackage(string pluginId)
    {
        Known(pluginId);
        if (PluginMarketplaceCatalog.Find(pluginId)!.IsEmbedded)
        {
            _stateStore.Uninstall(pluginId);
            return;
        }
        SetBackendEnabledFor(pluginId, false);
        if (PluginMarketplaceCatalog.Find(pluginId)!.IsCoreBuiltin) throw new InvalidOperationException("核心内置组件不可卸载。");
        lock (_gate)
        {
            var previous = _stateStore.GetState(pluginId);
            var deps = _activePlugins.TryGetValue(pluginId, out var entry) && entry.Package is { } pkg
                ? pkg.Dependencies
                : Array.Empty<PluginDependencyDeclaration>();
            _changing = true;
            try
            {
                DeactivatePluginLocked(pluginId);
                // Disable first: a file lock must not leave callable tools labelled uninstalled.
                _stateStore.RestoreState(previous with { IsEnabled = false });
                var target = Target(pluginId);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                _dependencyStore.ReleaseDependencies(pluginId, deps);
                _stateStore.Uninstall(pluginId);
            }
            finally { _changing = false; }
        }
    }

    public void SetPackageEnabled(string pluginId, bool enabled)
    {
        Known(pluginId);
        lock (_gate)
        {
            var previous = _stateStore.GetState(pluginId);
            if (!previous.IsInstalled) throw new InvalidOperationException("插件尚未安装。");
            if (!enabled && PluginMarketplaceCatalog.Find(pluginId)!.IsCoreBuiltin)
                throw new InvalidOperationException("核心内置组件不可禁用。");
            _changing = true;
            try
            {
                var embedded = PluginMarketplaceCatalog.Find(pluginId)!.IsEmbedded;
                if (!embedded && enabled)
                {
                    SetBackendEnabledFor(pluginId, true);
                    ActivatePluginLocked(pluginId);
                }
                else if (!embedded)
                {
                    DeactivatePluginLocked(pluginId);
                    SetBackendEnabledFor(pluginId, false);
                }
                _stateStore.SetEnabled(pluginId, enabled);
            }
            catch
            {
                if (!previous.IsEnabled) DeactivatePluginLocked(pluginId);
                throw;
            }
            finally { _changing = false; }
        }
    }

    public void InitializeInstalledPlugins(string? projectPath = null) =>
        InitializeInstalledPlugins(projectPath, seedDefaults: true);

    /// <summary>A standalone host with no bundled packages activates installed plugins without installing defaults.</summary>
    public void InitializeInstalledPlugins(string? projectPath, bool seedDefaults)
    {
        lock (_gate)
        {
            if (seedDefaults)
            {
                foreach (var def in PluginMarketplaceCatalog.All.Where(d => d.DefaultInstalled && !d.IsCoreBuiltin &&
                             !_stateStore.HasExplicitState(d.Id) && IsOffered(d, _layout.Root)))
                {
                    if (HasPhysicalPayload(def.Id)) continue;
                    if (!def.IsEmbedded && !_registeredFactories.ContainsKey(def.Id) &&
                        FindDistributionPayload(def.Id, _layout.Root) is null)
                    {
                        continue;
                    }
                    try
                    {
                        InstallPackage(def.Id);
                        if (def.DefaultEnabled) _stateStore.SetEnabled(def.Id, true);
                    }
                    catch (Exception error) { _loadErrors[def.Id] = error.Message; }
                }
            }

            foreach (var def in PluginMarketplaceCatalog.All.Where(d => _stateStore.IsActive(d.Id) && HasPhysicalPayload(d.Id)))
                TryActivatePluginForHostLocked(def, projectPath);
        }
    }

    private void SyncActivePlugins()
    {
        lock (_gate)
        {
            if (_changing) return;
            foreach (var def in PluginMarketplaceCatalog.All)
            {
                if (!HasPhysicalPayload(def.Id) && HasDistributionPayload(def.Id) &&
                    _stateStore.TryGetStoredState(def.Id, out var stored) && stored.IsInstalled)
                {
                    try
                    {
                        InstallPackage(def.Id, DistributionDirectory(def.Id));
                        _stateStore.RestoreState(stored with
                        {
                            IsInstalled = true,
                            IsEnabled = stored.IsEnabled,
                            LastUpdatedUtc = DateTime.UtcNow,
                        });
                    }
                    catch (Exception e) { _loadErrors[def.Id] = e.Message; }
                }

                if (_stateStore.IsActive(def.Id) &&
                    !_activePlugins.ContainsKey(def.Id) &&
                    !_hostViewOnlyPlugins.Contains(def.Id) &&
                    HasPhysicalPayload(def.Id))
                {
                    TryActivatePluginForHostLocked(def);
                }
                else if (!_stateStore.IsActive(def.Id) &&
                         (_activePlugins.ContainsKey(def.Id) || _hostViewOnlyPlugins.Contains(def.Id)))
                {
                    DeactivatePluginLocked(def.Id);
                }
            }
        }
    }

    private void TryActivatePluginForHostLocked(PluginDefinition def, string? projectPath = null)
    {
        try
        {
            ActivatePluginLocked(def.Id, projectPath);
            _loadErrors.Remove(def.Id);
        }
        catch (Exception error)
        {
            _loadErrors[def.Id] = error.Message;
        }
    }

    private string DistributionDirectory(string pluginId) =>
        Path.Combine(_layout.Root, "distribution", PluginPathGuard.Segment(pluginId));

    /// <summary>分发目录里是否有可直接部署的载荷（CLI 安装落点）。</summary>
    private bool HasDistributionPayload(string pluginId) =>
        File.Exists(Path.Combine(DistributionDirectory(pluginId), "manifest.json"));

    /// <summary>把插件 id 映射到后端标识，并同步 BackendPluginLoader 的启用状态。</summary>
    private static void SetBackendEnabledFor(string pluginId, bool enabled)
    {
        if (!pluginId.StartsWith("backend.", StringComparison.OrdinalIgnoreCase)) return;
        if (!Backend.EngineIdMap.TryParse(pluginId["backend.".Length..], out var engine)) return;
        var backend = BackendCapabilities.FromEngineId(engine);
        if (backend is null) return;
        BackendPluginLoader.SetBackendEnabled(backend.Value, enabled);
    }

    private string? ResolveSourceDirectory(string id, string? source)
    {
        if (source is not null)
        {
            PluginPathGuard.RejectLinks(source);
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"分发目录不存在：{source}");
            return Path.GetFullPath(source);
        }
        return FindDistributionPayload(id, _layout.Root);
    }

    /// <summary>插件的分发载荷目录：依次探测 ext/、plugins-dist/、plugins/、out/ 与数据根 distribution/。</summary>
    public static string? FindDistributionPayload(string id, string dataRoot) =>
        PluginPayloadLocator.FindPayload(id, dataRoot);

    /// <summary>
    /// 该插件是否应出现在市场与默认播种中：普通插件总是；<see cref="PluginDefinition.LocalBuildOnly"/> 的插件
    /// 只有已安装或本机存在分发载荷时才出现。
    /// </summary>
    public static bool IsOffered(PluginDefinition definition, string dataRoot) =>
        !definition.LocalBuildOnly
        || File.Exists(Path.Combine(dataRoot, "plugins", definition.Id, "manifest.json"))
        || FindDistributionPayload(definition.Id, dataRoot) is not null;

    private static void CopyDirectory(string source, string target)
    {
        PluginPathGuard.RejectLinks(source);
        PluginPathGuard.RejectLinks(target);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            PluginPathGuard.RejectLinks(file);
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    private void ActivatePluginLocked(string id, string? projectPath = null)
    {
        if (_activePlugins.ContainsKey(id)) return;
        Diagnostics.StartupProbe.Mark("plugin.activate.begin", id);
        try
        {
            var directory = Target(id);
            var (manifest, package, adapter, loadContext, adapterLoaded) =
                ResolveFromDirectory(id, directory, validatePhysicalAdapters: false);
            Diagnostics.StartupProbe.Mark("plugin.activate.resolved", id);
            ActivateResolved(id, manifest, package, adapter, directory, loadContext, adapterLoaded, projectPath);
        }
        finally
        {
            Diagnostics.StartupProbe.Mark("plugin.activate.end", id);
        }
    }

    private void ActivateResolved(
        string id,
        PluginManifest manifest,
        IPluginPackage? package,
        IPluginViewAdapter? adapter,
        string directory,
        AssemblyLoadContext? loadContext,
        bool adapterLoaded,
        string? projectPath = null)
    {
        var hasFactory = _registeredFactories.ContainsKey(id);
        if (!hasFactory && _toolHostOnly && manifest.IsAdapterOnly)
        {
            loadContext?.Unload();
            _hostViewOnlyPlugins.Remove(id);
            _loadErrors.Remove(id);
            return;
        }

        if (!hasFactory && manifest.IsAdapterOnly && (_hostAdapter is null || !manifest.TryGetAdapter(_hostAdapter, out _)))
        {
            loadContext?.Unload();
            _hostViewOnlyPlugins.Add(id);
            _loadErrors.Remove(id);
            return;
        }

        _hostViewOnlyPlugins.Remove(id);
        if (loadContext is PackageLoadContext packageContext) packageContext.Directory = directory;

        var interaction = _interactionResolver?.Invoke() ?? _interaction;
        var context = new PluginPackageContext(id, directory, projectPath, _serviceResolver, _layout.Root, interaction);
        var suppressingEvents = true;
        var composerUpdated = false;

        var scope = new PluginScope(
            context,
            _toolRegistry,
            registerPage: rawPage =>
            {
                var decorated = PageDecorator is { } decorator ? decorator(id, package, rawPage) : rawPage;
                if (decorated is not null)
                {
                    _pageContributions[id] = decorated;
                    if (!suppressingEvents)
                    {
                        PagesChanged?.Invoke();
                        PageContributionsChanged?.Invoke();
                    }
                }
                return decorated;
            },
            unregisterPage: page =>
            {
                var removed = _pageContributions.TryGetValue(id, out var existing) &&
                              ReferenceEquals(existing, page) &&
                              _pageContributions.Remove(id);
                if (removed && !suppressingEvents)
                {
                    PagesChanged?.Invoke();
                    PageContributionsChanged?.Invoke();
                }
            },
            registerComposer: composer =>
            {
                _composerContributions[id] = composer;
                composerUpdated = true;
                if (!suppressingEvents) ComposerContributionsChanged?.Invoke();
            },
            unregisterComposer: composer =>
            {
                var removed = _composerContributions.TryGetValue(id, out var existing) &&
                              ReferenceEquals(existing, composer) &&
                              _composerContributions.Remove(id);
                if (removed && !suppressingEvents) ComposerContributionsChanged?.Invoke();
            });

        try
        {
            if (package is not null)
            {
                package.ActivateAsync(scope).GetAwaiter().GetResult();
                Diagnostics.StartupProbe.Mark("plugin.activate.initialized", id);
            }
            if (adapter is not null)
            {
                adapter.AttachAsync(scope).GetAwaiter().GetResult();
            }

            _activePlugins.Add(id, new ActivePluginEntry(manifest, package, adapter, scope, context, adapterLoaded));
            if (loadContext is not null) _loadContexts[id] = loadContext;
            suppressingEvents = false;
        }
        catch (Exception error)
        {
            _activePlugins.Remove(id);
            _loadContexts.Remove(id);
            try
            {
                scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("插件激活和副作用恢复均失败。", error, cleanup);
            }
            finally
            {
                loadContext?.Unload();
            }
            throw;
        }

        if (scope.HasPageContribution)
        {
            PagesChanged?.Invoke();
            PageContributionsChanged?.Invoke();
        }
        if (composerUpdated)
        {
            ComposerContributionsChanged?.Invoke();
        }
    }

    private void DeactivatePluginLocked(string id)
    {
        _hostViewOnlyPlugins.Remove(id);
        if (!_activePlugins.Remove(id, out var entry))
        {
            var removedPage = _pageContributions.Remove(id);
            var removedComposer = _composerContributions.Remove(id);
            if (removedPage) { PagesChanged?.Invoke(); PageContributionsChanged?.Invoke(); }
            if (removedComposer) ComposerContributionsChanged?.Invoke();
            return;
        }

        var hadPage = _pageContributions.ContainsKey(id);
        var hadComposer = _composerContributions.ContainsKey(id);
        try
        {
            entry.Scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            _pageContributions.Remove(id);
            _composerContributions.Remove(id);
            if (_loadContexts.Remove(id, out var context)) context.Unload();
            if (hadPage) { PagesChanged?.Invoke(); PageContributionsChanged?.Invoke(); }
            if (hadComposer) ComposerContributionsChanged?.Invoke();
        }
    }

    private (PluginManifest Manifest, IPluginPackage? Package, IPluginViewAdapter? Adapter, AssemblyLoadContext? Context, bool AdapterLoaded)
        ResolveFromDirectory(string id, string directory, bool validatePhysicalAdapters)
    {
        var manifestPath = PluginPathGuard.Within(directory, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("插件清单不存在。", manifestPath);

        var manifest = PluginManifest.Load(manifestPath);
        if (!string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件清单ID与请求不一致。");

        if (_registeredFactories.TryGetValue(id, out var factory))
        {
            var fixture = factory();
            if (!string.Equals(fixture.Id, id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件工厂ID与请求不一致。");
            return (manifest, fixture, null, null, false);
        }

        if (validatePhysicalAdapters && manifest.IsAdapterOnly)
        {
            foreach (var dll in manifest.Adapters.Values)
            {
                var dllPath = PluginPathGuard.Within(directory, dll);
                if (!File.Exists(dllPath))
                    throw new FileNotFoundException("插件视图适配器程序集不存在。", dllPath);
            }
        }

        var adapterDll = string.Empty;
        var needsAdapter = !_toolHostOnly && _hostAdapter is not null && manifest.TryGetAdapter(_hostAdapter, out adapterDll);
        if (!manifest.HasHeadlessEntry && !needsAdapter)
        {
            return (manifest, null, null, null, false);
        }

        var context = new PackageLoadContext(directory, _dependencyStore.SharedPoolDirectory);
        try
        {
            Assembly? entryAsm = null;
            IPluginPackage? package = null;
            IPluginViewAdapter? adapter = null;
            var adapterLoaded = false;

            if (manifest.HasHeadlessEntry)
            {
                var entryPath = PluginPathGuard.Within(directory, manifest.EntryAssembly!);
                if (!File.Exists(entryPath))
                    throw new FileNotFoundException("插件入口程序集不存在。", entryPath);

                entryAsm = LoadAssemblyFromStream(context, entryPath);
                package = InstantiatePackage(entryAsm, manifest.PackageType, id, manifest.Version);
                context.Dependencies = package.Dependencies;
            }

            if (needsAdapter)
            {
                var adapterFile = PluginPathGuard.Segment(adapterDll!);
                var adapterPath = PluginPathGuard.Within(directory, adapterFile);
                if (!File.Exists(adapterPath))
                    throw new FileNotFoundException("插件视图适配器程序集不存在。", adapterPath);

                var adapterAsm = entryAsm is not null &&
                                 string.Equals(adapterFile, manifest.EntryAssembly, StringComparison.OrdinalIgnoreCase)
                    ? entryAsm
                    : LoadAssemblyFromStream(context, adapterPath);

                adapterLoaded = true;
                var adapterType = ResolveAdapterType(adapterAsm, manifest.PackageType, !manifest.HasHeadlessEntry);
                if (adapterType is not null)
                {
                    if (Activator.CreateInstance(adapterType) is not IPluginViewAdapter resolvedAdapter ||
                        !string.Equals(resolvedAdapter.PluginId, id, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(resolvedAdapter.HostAdapter, _hostAdapter, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("插件视图适配器不符合宿主契约或身份。");
                    }
                    adapter = resolvedAdapter;
                }
                else if (!manifest.HasHeadlessEntry)
                {
                    // 单 DLL 仅适配器包：允许 adapters["avalonia"] 直接承载 IPluginPackage 实现。
                    package = InstantiatePackage(adapterAsm, manifest.PackageType, id, manifest.Version);
                    context.Dependencies = package.Dependencies;
                }
                else
                {
                    throw new InvalidDataException("插件视图适配器程序集未实现 IPluginViewAdapter。");
                }
            }

            return (manifest, package, adapter, context, adapterLoaded);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    private static Assembly LoadAssemblyFromStream(PackageLoadContext context, string assemblyPath)
    {
        var simpleName = Path.GetFileNameWithoutExtension(assemblyPath);
        var loaded = context.Assemblies.FirstOrDefault(a =>
            string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
        if (loaded is not null) return loaded;

        using var stream = File.OpenRead(assemblyPath);
        return context.LoadFromStream(stream);
    }

    private static IPluginPackage InstantiatePackage(Assembly asm, string? packageType, string expectedId, string expectedVersion)
    {
        var type = !string.IsNullOrWhiteSpace(packageType)
            ? asm.GetType(packageType, throwOnError: true)
            : asm.GetTypes().SingleOrDefault(t => typeof(IPluginPackage).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);

        if (type is null || !typeof(IPluginPackage).IsAssignableFrom(type) ||
            Activator.CreateInstance(type) is not IPluginPackage package ||
            !string.Equals(package.Id, expectedId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("插件入口不符合宿主契约或身份。");
        }

        if (!string.Equals(package.Version, expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException("插件版本与清单不一致。");

        return package;
    }

    private static Type? ResolveAdapterType(Assembly asm, string? explicitType, bool allowExplicitLookup)
    {
        if (allowExplicitLookup && !string.IsNullOrWhiteSpace(explicitType))
        {
            var named = asm.GetType(explicitType, throwOnError: true);
            if (named is not null && typeof(IPluginViewAdapter).IsAssignableFrom(named) && !named.IsAbstract && !named.IsInterface)
                return named;
        }
        return asm.GetTypes().SingleOrDefault(t => typeof(IPluginViewAdapter).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);
    }

    private sealed class PackageLoadContext(string directory, string pool) : AssemblyLoadContext(isCollectible: true)
    {
        public string Directory { get; set; } = directory;
        public IReadOnlyList<PluginDependencyDeclaration> Dependencies { get; set; } = Array.Empty<PluginDependencyDeclaration>();

        protected override Assembly? Load(AssemblyName name)
        {
            if (string.IsNullOrWhiteSpace(name.Name)) return null;

            var existing = Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing;

            var host = Default.Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase));
            if (host is not null) return host;

            var fileName = PluginPathGuard.Segment(name.Name + ".dll");
            var local = PluginPathGuard.Within(Directory, fileName);
            var shared = Dependencies.FirstOrDefault(d =>
                string.Equals(d.TargetFileName ?? d.PackageId + ".dll", fileName, StringComparison.OrdinalIgnoreCase));
            if (!File.Exists(local) && shared is not null)
                local = PluginPathGuard.Within(pool, shared.PackageId, shared.Version, fileName);
            if (File.Exists(local))
            {
                using var stream = File.OpenRead(local);
                return LoadFromStream(stream);
            }

            // 宿主程序集回退：在发布目录或运行目录查找宿主共享程序集，并加载进 Default 上下文保持类型同一性。
            var candidateApp = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(candidateApp))
                return Default.LoadFromAssemblyPath(candidateApp);

            return null;
        }

        /// <summary>
        /// 插件自带的原生库（例如 PDF 渲染用的 pdfium）从插件目录解析：先找目录根，再找 runtimes/&lt;rid&gt;/native。
        /// 找不到时交回运行时的默认探测（程序目录），宿主自己的原生库不受影响。
        /// </summary>
        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var file = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName
                : unmanagedDllName + ".dll";
            foreach (var candidate in new[]
                     {
                         Path.Combine(Directory, file),
                         Path.Combine(Directory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file),
                         Path.Combine(Directory, "runtimes", "win-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "native", file),
                     })
            {
                if (File.Exists(candidate)) return LoadUnmanagedDllFromPath(candidate);
            }
            return IntPtr.Zero;
        }
    }

    public ValueTask DisposeAsync() => DisposeAsyncCore();

    private async ValueTask DisposeAsyncCore()
    {
        PluginStateNotifier.Changed -= OnNotifiedStateChanged;
        _stateStore.Changed -= SyncActivePlugins;

        List<(PluginScope Scope, AssemblyLoadContext? LoadContext, bool HadPage, bool HadComposer)> toDispose = [];
        lock (_gate)
        {
            _hostViewOnlyPlugins.Clear();
            foreach (var id in _activePlugins.Keys.ToArray())
            {
                if (_activePlugins.Remove(id, out var entry))
                {
                    var hadPage = _pageContributions.Remove(id);
                    var hadComposer = _composerContributions.Remove(id);
                    _loadContexts.Remove(id, out var alc);
                    toDispose.Add((entry.Scope, alc, hadPage, hadComposer));
                }
            }
        }

        var anyPage = false;
        var anyComposer = false;
        List<Exception>? errors = null;
        foreach (var item in toDispose)
        {
            if (item.HadPage) anyPage = true;
            if (item.HadComposer) anyComposer = true;
            try
            {
                await item.Scope.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors ??= [];
                errors.Add(error);
            }
            finally
            {
                item.LoadContext?.Unload();
            }
        }

        if (anyPage) { PagesChanged?.Invoke(); PageContributionsChanged?.Invoke(); }
        if (anyComposer) ComposerContributionsChanged?.Invoke();

        if (errors is { Count: 1 })
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 })
            throw new AggregateException("插件管理器释放期间发生多个异常。", errors);
    }
}
