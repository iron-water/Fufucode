using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fufucode.App.Features.Backend;
using Fufucode.App.Features.Plugins;
using Fufucode.App.Integration;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;
using CoreExtensionCatalog = Fufucode.Core.Extensions.ExtensionCatalog;

namespace Fufucode.App.ViewModels;

public sealed partial class PluginItemViewModel : ObservableObject
{
    public ExtensionManifest Manifest { get; }
    public string Id => Manifest.Id;
    public string Name => Manifest.Name;
    public string Description => Manifest.Description;
    public string Version => Manifest.Version;
    public string Author => Manifest.Author;
    public string CategoryName => Manifest.Category switch
    {
        ExtensionCategories.Backend => "后端内核",
        ExtensionCategories.Agent => "智能体能力",
        ExtensionCategories.Service => "后台服务",
        ExtensionCategories.Automation => "工作流与自动化",
        ExtensionCategories.Workspace => "工作区",
        _ => "工具扩展",
    };
    [ObservableProperty] private string _statusMessage = "";

    private bool _isOffered;
    public bool IsOffered
    {
        get => _isOffered;
        set
        {
            if (SetProperty(ref _isOffered, value))
            {
                OnPropertyChanged(nameof(StatusBadgeText));
                OnPropertyChanged(nameof(CanToggle));
                OnPropertyChanged(nameof(CanAction));
            }
        }
    }

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                OnPropertyChanged(nameof(StatusBadgeText));
            }
        }
    }

    private bool _explicitChoice;
    public bool ExplicitChoice
    {
        get => _explicitChoice;
        set
        {
            if (SetProperty(ref _explicitChoice, value))
            {
                OnPropertyChanged(nameof(ActionButtonText));
                OnPropertyChanged(nameof(CanAction));
            }
        }
    }

    private ExtensionPhase _phase;
    public ExtensionPhase Phase
    {
        get => _phase;
        set
        {
            if (SetProperty(ref _phase, value))
            {
                OnPropertyChanged(nameof(StatusBadgeText));
                OnPropertyChanged(nameof(ActionButtonText));
                OnPropertyChanged(nameof(CanAction));
            }
        }
    }

    public string StatusBadgeText => !IsOffered ? "当前端不可用" : Phase switch
    {
        ExtensionPhase.Active => "已启用",
        ExtensionPhase.Waiting => "等待依赖",
        ExtensionPhase.Failed => "加载失败",
        _ => IsEnabled ? "已启用" : "已停用",
    };

    public bool CanToggle => IsOffered;
    public string ActionButtonText => Phase == ExtensionPhase.Failed ? "重试" : "恢复默认";
    public bool CanAction => IsOffered && (Phase == ExtensionPhase.Failed || ExplicitChoice);

    public PluginItemViewModel(ExtensionManifest manifest, bool isOffered, bool isEnabled, bool explicitChoice,
        ExtensionPhase phase, string? error = null)
    {
        Manifest = manifest;
        _isOffered = isOffered;
        _isEnabled = isEnabled;
        _explicitChoice = explicitChoice;
        _phase = phase;
        _statusMessage = error ?? "";
    }
}

/// <summary>扩展管理一级页的分类入口卡：分类名 + 总数 + 已启用数。</summary>
public sealed record MarketplaceGroupViewModel(string Title, int Count, int EnabledCount)
{
    /// <summary>分类 id（进二级页的路由段），与 MarketplaceGroupTitle 反向对应。</summary>
    public string Id => Title switch
    {
        "后端内核" => "backend",
        "智能体能力" => "capability",
        "后台服务" => "service",
        "工作流与自动化" => "automation",
        "工作区" => "workspace",
        _ => "tools",
    };
    public string Summary => $"{Count} 个扩展（已启用 {EnabledCount} 个）";
}

public sealed partial class SettingsPageViewModel
{
    // ════════════════════ 默认 Agent 内核后端（NativeCSharp 为原生核心，其余后端为扩展） ════════════════════
    [ObservableProperty] private int _selectedBackendIndex = 0; // 0=NativeCSharp, 1=Pi, 2=OMP, 3=Codex, 4=DSH, 5=Claude
    [ObservableProperty] private string _backendStatusText = "当前默认：FUMO（原生内核，纯 C# 实现，零外部依赖）";

    /// <summary>默认 Agent 内核只在「扩展管理 → 后端内核」二级页出现；
    /// 新建会话不再弹窗，直接使用这里的默认值。</summary>
    public bool ShowBackendCard => ShowMarketplaceGroup && MarketplaceGroupId == "backend";

    public IReadOnlyList<string> BackendEngineChoices { get; } =
    [
        "FUMO（默认原生内核，纯 C#）",
        "Pi (后端扩展)",
        "OMP (后端扩展)",
        "Codex (后端扩展)",
        "DSH (后端扩展)",
        "Claude (后端扩展)",
    ];

    private static EngineId EngineForIndex(int value) => value switch
    {
        1 => EngineId.Pi,
        2 => EngineId.Omp,
        3 => EngineId.Codex,
        4 => EngineId.Dsh,
        5 => EngineId.Claude,
        _ => EngineId.NativeCSharp,
    };

    partial void OnSelectedBackendIndexChanged(int value)
    {
        var engine = EngineForIndex(value);
        UpdateBackendStatus(engine);

        if (_context?.DataRoot is { } root && Directory.Exists(root))
        {
            try
            {
                var store = new BackendPreferenceStore(new AppDataLayout(root));
                store.SetDefault(engine);
            }
            catch { }
        }
    }

    private void UpdateBackendStatus(EngineId engine)
    {
        var badge = BackendBadgeCatalog.For(engine);
        BackendStatusText = $"当前默认：{badge.DisplayName}" + BackendExtensionSuffix(engine);
    }

    /// <summary>后端选择如实反映扩展状态；外部后端未启用时明确说明不可用，不假装可运行。</summary>
    private string BackendExtensionSuffix(EngineId engine)
    {
        if (engine == EngineId.NativeCSharp) return "；原生内置";
        var extensionId = engine switch
        {
            EngineId.Pi => "backend.pi",
            EngineId.Omp => "backend.omp",
            EngineId.Codex => "backend.codex",
            EngineId.Dsh => "backend.dsh",
            EngineId.Claude => "backend.claude",
            _ => null,
        };
        if (extensionId is null) return "";
        var runtime = ResolveExtensionRuntime();
        if (runtime is not null)
        {
            var status = runtime.Status(extensionId);
            if (status is null) return "；未发现扩展载荷";
            return status.Phase switch
            {
                ExtensionPhase.Active => "；扩展已启用",
                ExtensionPhase.Waiting => "；扩展等待依赖",
                ExtensionPhase.Failed => $"；扩展加载失败（{status.Error ?? "未知错误"}）",
                ExtensionPhase.Unavailable => "；当前端不可用",
                _ => "；扩展已停用",
            };
        }
        if (_extensionState is null) return "；扩展状态未接线";
        var package = _extensionCatalog?.Find(extensionId);
        if (package is null) return "；未发现扩展载荷";
        return _extensionState.IsEnabled(package.Manifest) ? "；扩展已启用" : "；扩展已停用";
    }

    private void SyncBackendPreference(string? dataRoot)
    {
        if (dataRoot is not null && Directory.Exists(dataRoot))
        {
            try
            {
                var store = new BackendPreferenceStore(new AppDataLayout(dataRoot));
                SelectedBackendIndex = store.DefaultBackend switch
                {
                    EngineId.Pi => 1,
                    EngineId.Omp => 2,
                    EngineId.Codex => 3,
                    EngineId.Dsh => 4,
                    EngineId.Claude => 5,
                    _ => 0,
                };
            }
            catch { }
        }
    }

    // ════════════════════ 扩展管理（Extensions） ════════════════════
    private ExtensionStateStore? _extensionState;
    private CoreExtensionCatalog? _extensionCatalog;
    private ExtensionRuntime? _observedRuntime;
    public ObservableCollection<PluginItemViewModel> MarketplacePlugins { get; } = new();

    internal Func<ExtensionRuntime?>? ExtensionRuntimeAccessor { get; set; }

    /// <summary>扩展管理首页（一级）：状态与分类入口卡。</summary>
    public bool ShowMarketplace => SelectedCategory?.Id == "marketplace" && CurrentPageId.Length == 0;
    /// <summary>扩展管理二级页：单个分类的扩展列表。</summary>
    public bool ShowMarketplaceGroup => SelectedCategory?.Id == "marketplace" && CurrentPageId.StartsWith("marketplace.", StringComparison.Ordinal);

    /// <summary>当前二级页的分类 id（marketplace.{category} 的后缀）。</summary>
    public string? MarketplaceGroupId =>
        ShowMarketplaceGroup ? CurrentPageId["marketplace.".Length..] : null;

    /// <summary>一级页的分类入口卡：按扩展目录顺序（后端内核→能力→服务→自动化→工作区→工具）。</summary>
    public IReadOnlyList<MarketplaceGroupViewModel> MarketplaceGroups =>
        MarketplacePlugins
            .GroupBy(p => p.CategoryName)
            .OrderBy(g => GroupOrder(g.Key))
            .Select(g => new MarketplaceGroupViewModel(g.Key, g.Count(), g.Count(p => p.IsEnabled && p.IsOffered)))
            .ToArray();

    private static int GroupOrder(string title) => title switch
    {
        "后端内核" => 0,
        "智能体能力" => 1,
        "后台服务" => 2,
        "工作流与自动化" => 3,
        "工作区" => 4,
        _ => 5,
    };

    /// <summary>二级页当前分类的扩展列表。</summary>
    public IEnumerable<PluginItemViewModel> MarketplaceGroupPlugins =>
        MarketplaceGroupId is { } id
            ? MarketplacePlugins.Where(p => p.CategoryName == MarketplaceGroupTitle(id))
            : Enumerable.Empty<PluginItemViewModel>();

    /// <summary>分类 id → 中文分类名（与 PluginItemViewModel.CategoryName 同口径）。</summary>
    private static string MarketplaceGroupTitle(string id) => id switch
    {
        "backend" => "后端内核",
        "capability" => "智能体能力",
        "service" => "后台服务",
        "automation" => "工作流与自动化",
        "workspace" => "工作区",
        _ => "工具扩展",
    };

    [RelayCommand]
    public void OpenMarketplaceGroup(MarketplaceGroupViewModel? group)
    {
        if (group is null) return;
        OpenPage("marketplace." + group.Id);
    }

    internal ExtensionStateStore? ExtensionState => ResolveExtensionRuntime()?.State ?? _extensionState;

    private AppExtensionHost? ResolveExtensionHost()
    {
        if (_context?.DataRoot is { } root && AppExtensionHost.TryGet(root) is { } host &&
            string.Equals(host.DataRoot, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
            return host;
        return null;
    }

    private ExtensionRuntime? ResolveExtensionRuntime() =>
        ExtensionRuntimeAccessor?.Invoke() ?? ResolveExtensionHost()?.Runtime;

    private AppExtensionHost? _observedHost;

    private void OnExtensionRuntimeOrStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) ProjectMarketplace();
        else Dispatcher.UIThread.Post(ProjectMarketplace);
    }

    private void ProjectMarketplace()
    {
        var host = ResolveExtensionHost();
        var runtime = ResolveExtensionRuntime();
        var statuses = host is not null ? host.ListExtensions() : runtime?.List();
        if (statuses is not null)
        {
            if (MarketplacePlugins.Count == statuses.Count &&
                MarketplacePlugins.Select(i => i.Id).SequenceEqual(statuses.Select(s => s.Id), StringComparer.OrdinalIgnoreCase))
            {
                for (var i = 0; i < statuses.Count; i++)
                {
                    var item = MarketplacePlugins[i];
                    var s = statuses[i];
                    item.IsOffered = s.Offered;
                    item.IsEnabled = s.Enabled;
                    item.ExplicitChoice = s.ExplicitChoice;
                    item.Phase = s.Phase;
                    item.StatusMessage = s.Error ?? "";
                }
            }
            else
            {
                MarketplacePlugins.Clear();
                foreach (var s in statuses)
                    MarketplacePlugins.Add(new PluginItemViewModel(s.Manifest, s.Offered, s.Enabled, s.ExplicitChoice, s.Phase, s.Error));
            }
        }
        else if (_extensionCatalog is not null)
        {
            var packages = _extensionCatalog.All;
            if (MarketplacePlugins.Count == packages.Count &&
                MarketplacePlugins.Select(i => i.Id).SequenceEqual(packages.Select(p => p.Id), StringComparer.OrdinalIgnoreCase))
            {
                for (var i = 0; i < packages.Count; i++)
                {
                    var item = MarketplacePlugins[i];
                    var pkg = packages[i];
                    var offered = pkg.Manifest.IsOfferedOn(ExtensionFaces.App);
                    var enabled = _extensionState?.IsEnabled(pkg.Manifest) ?? pkg.Manifest.EnabledByDefault;
                    var explicitChoice = _extensionState?.Explicit(pkg.Id) is not null;
                    item.IsOffered = offered;
                    item.IsEnabled = enabled;
                    item.ExplicitChoice = explicitChoice;
                    item.Phase = !offered ? ExtensionPhase.Unavailable : enabled ? ExtensionPhase.Active : ExtensionPhase.Disabled;
                }
            }
            else
            {
                MarketplacePlugins.Clear();
                foreach (var pkg in packages)
                {
                    var offered = pkg.Manifest.IsOfferedOn(ExtensionFaces.App);
                    var enabled = _extensionState?.IsEnabled(pkg.Manifest) ?? pkg.Manifest.EnabledByDefault;
                    var explicitChoice = _extensionState?.Explicit(pkg.Id) is not null;
                    var phase = !offered ? ExtensionPhase.Unavailable : enabled ? ExtensionPhase.Active : ExtensionPhase.Disabled;
                    MarketplacePlugins.Add(new PluginItemViewModel(pkg.Manifest, offered, enabled, explicitChoice, phase));
                }
            }
        }
        NotifyCapabilityState();
        UpdateBackendStatus(EngineForIndex(SelectedBackendIndex));
        OnPropertyChanged(nameof(MarketplaceGroups));
        OnPropertyChanged(nameof(MarketplaceGroupPlugins));
        Memory.Refresh();
    }

    private void NotifyCapabilityState()
    {
        OnPropertyChanged(nameof(IsBrowserUseInstalled));
        OnPropertyChanged(nameof(BrowserUseAdvancedEnabled));
        OnPropertyChanged(nameof(BrowserUseUnavailableMessage));
        OnPropertyChanged(nameof(BrowserUseStatusText));
        OnPropertyChanged(nameof(IsComputerUseInstalled));
        OnPropertyChanged(nameof(ComputerUseStatusText));
        OnPropertyChanged(nameof(IsCdpActive));
        OnPropertyChanged(nameof(CdpStatusText));
    }

    private void SyncPlugins(string? dataRoot)
    {
        if (_observedHost is not null)
        {
            _observedHost.StateChanged -= OnExtensionRuntimeOrStateChanged;
            _observedHost = null;
        }
        if (_observedRuntime is not null)
        {
            _observedRuntime.Changed -= OnExtensionRuntimeOrStateChanged;
            _observedRuntime = null;
        }
        if (_extensionState is not null)
        {
            _extensionState.Changed -= OnExtensionRuntimeOrStateChanged;
            _extensionState.Dispose();
            _extensionState = null;
        }

        _observedHost = ResolveExtensionHost();
        if (_observedHost is not null)
        {
            _observedHost.StateChanged += OnExtensionRuntimeOrStateChanged;
            _extensionCatalog = _observedHost.Runtime.Catalog;
        }
        else if (ResolveExtensionRuntime() is { } rt)
        {
            _observedRuntime = rt;
            _observedRuntime.Changed += OnExtensionRuntimeOrStateChanged;
            _extensionCatalog = _observedRuntime.Catalog;
        }
        else
        {
            _extensionCatalog = CoreExtensionCatalog.ScanDefault();
            if (dataRoot is not null && Directory.Exists(dataRoot))
            {
                _extensionState = new ExtensionStateStore(new AppDataLayout(dataRoot).Root, watch: false);
                _extensionState.Changed += OnExtensionRuntimeOrStateChanged;
            }
        }

        ProjectMarketplace();
    }

    // ════════════════════ 能力门禁（Browser Use / Computer Use） ════════════════════

    private bool IsExtensionAvailable(string extensionId)
    {
        if (_context?.DataRoot is not { } root || !Directory.Exists(root)) return false;
        if (ResolveExtensionHost() is { } host)
            return host.IsExtensionAvailable(extensionId);
        var runtime = ResolveExtensionRuntime();
        if (runtime is not null)
            return runtime.Status(extensionId) is { Enabled: true, Offered: true, Phase: not ExtensionPhase.Failed };
        if (_extensionState is null || _extensionCatalog?.Find(extensionId) is not { } pkg) return false;
        return pkg.Manifest.IsOfferedOn(ExtensionFaces.App) && _extensionState.IsEnabled(pkg.Manifest);
    }

    private string DescribeExtension(string extensionId, string displayName)
    {
        if (_context?.DataRoot is not { } root || !Directory.Exists(root))
            return $"未启用：请在扩展管理中启用 {displayName}";
        var live = ResolveExtensionHost()?.GetExtensionStatus(extensionId)
            ?? ResolveExtensionRuntime()?.Status(extensionId);
        if (live is not null)
        {
            return live.Phase switch
            {
                ExtensionPhase.Active => $"已启用：{live.Manifest.Name}（{live.Manifest.Version}）",
                ExtensionPhase.Waiting => $"等待依赖：{live.Manifest.Name}",
                ExtensionPhase.Failed => $"加载失败：{live.Error ?? "未知错误"}",
                ExtensionPhase.Unavailable => $"当前端不可用：{live.Manifest.Name}",
                _ => $"已停用：请在扩展管理中启用 {live.Manifest.Name}",
            };
        }
        if (_extensionCatalog?.Find(extensionId) is not { } pkg)
            return $"缺载荷：未在扩展目录找到 {displayName}";
        return _extensionState?.IsEnabled(pkg.Manifest) == true
            ? $"已启用：{pkg.Manifest.Name}（{pkg.Manifest.Version}）"
            : $"已停用：请在扩展管理中启用 {pkg.Manifest.Name}";
    }

    /// <summary>Browser Use 扩展是否已启用。</summary>
    public bool IsBrowserUseInstalled => IsExtensionAvailable(PluginAccess.BrowserUsePluginId);

    /// <summary>CDP 接口与 Browser Use 动作契约是否真的解锁。</summary>
    public bool IsCdpActive => IsBrowserUseInstalled;

    /// <summary>浏览器高级控制专栏是否可交互；未启用时为 false，不渲染假开关。</summary>
    public bool BrowserUseAdvancedEnabled => IsCdpActive;

    /// <summary>未解锁时解释真实原因。</summary>
    public string? BrowserUseUnavailableMessage =>
        IsCdpActive ? null : PluginAccess.BrowserUseNotInstalledMessage;

    /// <summary>浏览器控制的真实状态文本。</summary>
    public string BrowserUseStatusText =>
        DescribeExtension(PluginAccess.BrowserUsePluginId, "Browser Use 扩展");

    /// <summary>Computer Use 扩展是否已启用。</summary>
    public bool IsComputerUseInstalled => IsExtensionAvailable(PluginAccess.ComputerUsePluginId);

    /// <summary>电脑操控的真实状态文本。</summary>
    public string ComputerUseStatusText =>
        DescribeExtension(PluginAccess.ComputerUsePluginId, "Computer Use 扩展");

    /// <summary>CDP 访问真实状态文本。</summary>
    public string CdpStatusText => BrowserUseStatusText;

    [RelayCommand]
    public void ResetOrRetryPlugin(PluginItemViewModel? item)
    {
        if (item is null || !item.IsOffered) return;
        var host = ResolveExtensionHost();
        var runtime = ResolveExtensionRuntime();
        try
        {
            if (host is not null)
            {
                if (item.Phase == ExtensionPhase.Failed)
                {
                    Task.Run(() => host.RetryExtensionAsync(item.Id)).GetAwaiter().GetResult();
                    item.StatusMessage = "已重试加载";
                }
                else
                {
                    Task.Run(() => host.ResetExtensionAsync(item.Id)).GetAwaiter().GetResult();
                    item.StatusMessage = "已恢复默认";
                }
            }
            else if (runtime is not null)
            {
                if (item.Phase == ExtensionPhase.Failed)
                {
                    Task.Run(() => runtime.RetryAsync(item.Id)).GetAwaiter().GetResult();
                    item.StatusMessage = "已重试加载";
                }
                else
                {
                    runtime.State.Reset(item.Id);
                    Task.Run(() => runtime.RetryAsync(item.Id)).GetAwaiter().GetResult();
                    item.StatusMessage = "已恢复默认";
                }
            }
            else if (_extensionState is not null)
            {
                _extensionState.Reset(item.Id);
                item.StatusMessage = "已恢复默认";
            }
        }
        catch (Exception ex)
        {
            item.StatusMessage = "操作失败：" + ex.GetBaseException().Message;
        }
        ProjectMarketplace();
    }

    [RelayCommand]
    public void TogglePluginEnabled(PluginItemViewModel? item)
    {
        if (item is null || !item.IsOffered) return;
        var next = !item.IsEnabled;
        var host = ResolveExtensionHost();
        var runtime = ResolveExtensionRuntime();
        try
        {
            if (host is not null)
            {
                Task.Run(() => host.SetExtensionEnabledAsync(item.Id, next)).GetAwaiter().GetResult();
            }
            else if (runtime is not null)
            {
                Task.Run(() => runtime.SetEnabledAsync(item.Id, next)).GetAwaiter().GetResult();
            }
            else if (_extensionState is not null)
            {
                _extensionState.SetEnabled(item.Id, next);
            }
            else if (_context?.DataRoot is { } root && Directory.Exists(root))
            {
                using var state = new ExtensionStateStore(new AppDataLayout(root).Root, watch: false);
                state.SetEnabled(item.Id, next);
            }
            item.IsEnabled = next;
            item.StatusMessage = next ? "已启用" : "已停用";
        }
        catch (Exception ex)
        {
            item.StatusMessage = "操作失败：" + ex.GetBaseException().Message;
        }
        ProjectMarketplace();
    }
}
