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

public sealed partial class PluginPackageManager
{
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
                    !_modules.ContainsKey(def.Id) &&
                    !_hostViewOnlyPlugins.Contains(def.Id) &&
                    HasPhysicalPayload(def.Id))
                {
                    TryActivatePluginForHostLocked(def);
                }
                else if (!_stateStore.IsActive(def.Id) &&
                         (_modules.ContainsKey(def.Id) || _hostViewOnlyPlugins.Contains(def.Id)))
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
        if (_modules.ContainsKey(id)) return;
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

        var module = new ServiceModule(id, package?.Provides ?? [], package?.Requires ?? [],
            (package?.Optional ?? []).Concat(adapter?.Optional ?? []).Distinct().ToArray(), (life, token) =>
            {
                ActivateContributions(life, token);
                return ValueTask.CompletedTask;
            });
        var registration = Services.RegisterAsync(module).AsTask().GetAwaiter().GetResult();
        var status = Services.Status.Single(n => n.Id == id);
        if (status.Error is { } failure)
        {
            registration.DisposeAsync().AsTask().GetAwaiter().GetResult();
            loadContext?.Unload();
            throw new InvalidOperationException(failure);
        }
        _modules[id] = registration;
        if (loadContext is not null) _loadContexts[id] = loadContext;

        void ActivateContributions(ServiceLifetime life, CancellationToken token)
        {
            var interaction = _interactionResolver?.Invoke() ?? _interaction;
            var context = new PluginPackageContext(id, directory, projectPath, Services, _layout.Root, interaction) { Lifetime = life };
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
                    package.ActivateAsync(scope, token).GetAwaiter().GetResult();
                    Diagnostics.StartupProbe.Mark("plugin.activate.initialized", id);
                }
                if (adapter is not null)
                {
                    adapter.AttachAsync(scope).GetAwaiter().GetResult();
                }

                _activePlugins.Add(id, new ActivePluginEntry(manifest, package, adapter, scope, context, adapterLoaded));
                life.OnDispose(async () => { _activePlugins.Remove(id); await scope.DisposeAsync(); });
                suppressingEvents = false;
            }
            catch (Exception error)
            {
                _activePlugins.Remove(id);
                try
                {
                    scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception cleanup)
                {
                    throw new AggregateException("插件激活和副作用恢复均失败。", error, cleanup);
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
    }

    private void DeactivatePluginLocked(string id)
    {
        _hostViewOnlyPlugins.Remove(id);
        if (_modules.Remove(id, out var lease)) lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (_loadContexts.Remove(id, out var context)) context.Unload();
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

        await Services.DisposeAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _modules.Clear();
            foreach (var context in _loadContexts.Values) context.Unload();
            _loadContexts.Clear();
            _hostViewOnlyPlugins.Clear();
        }
    }
}
