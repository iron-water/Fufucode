using Fufucode.Core.Services;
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
public sealed partial class PluginPackageManager : IAsyncDisposable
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
    private readonly Dictionary<string, IAsyncDisposable> _modules = new(StringComparer.OrdinalIgnoreCase);
    public KernelServices Services { get; } = new();
    private volatile IPluginInteraction? _interaction;
    private volatile Func<IPluginInteraction?>? _interactionResolver;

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
}
