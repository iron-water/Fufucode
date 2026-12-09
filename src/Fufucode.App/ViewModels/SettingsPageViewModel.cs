using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fufucode.App.Features.SettingsExperience;
using Fufucode.App.Integration;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.App.ViewModels;

/// <summary>关于页键值行。</summary>
public sealed record KeyValueRow(string Key, string Value);

/// <summary>
/// 侧栏条目。Tier 是当前生效层级（含升降级），OriginTier 是目录中的原始层级；
/// 两者不同即表示该条目已被升降级，<see cref="TierActionLabel"/> 给出反向操作文案。
/// </summary>
public sealed record SettingsCategoryViewModel(string Id, string Title, string SearchTerms,
    string Icon = "Settings", string IconColor = "",
    SettingsNavTier Tier = SettingsNavTier.Other, SettingsNavTier OriginTier = SettingsNavTier.Other)
{
    /// <summary>基础类固定，不参与升降级。</summary>
    public bool CanMoveTier => OriginTier != SettingsNavTier.Basic;
    public bool IsAutoDev => Id == "automation";

    /// <summary>当前在「其他」时显示升级文案，否则显示收纳文案。</summary>
    public string TierActionLabel => Tier == SettingsNavTier.Other ? "升级到一级侧栏" : "收纳进「其他」";

    public string TierActionTooltip => Tier == SettingsNavTier.Other
        ? "提升为一级侧栏条目"
        : "收纳进「其他」分类";

    /// <summary>升降级方向：true = 升级到一级侧栏（向上箭头）。</summary>
    public bool TierActionToFeatures => Tier == SettingsNavTier.Other;
}

/// <summary>二级设置页：分类内的一层子页（Windows 设置式导航）。</summary>
public sealed record SettingsSubPageViewModel(string Id, string Title, string Description, string SearchTerms = "");

public enum SettingSaveState { Unchanged, Saved, Applied, RestartRequired, Failed }

/// <summary>设置面包屑的一级（标题 + 跳转目标 + 是否当前页）。</summary>
public sealed record SettingsCrumb(string Title, string TargetId, bool IsCurrent);

/// <summary>
/// 设置页主协调 VM：负责导航路由、页显隐、生命周期挂载与主题同步；
/// 模型、提供商、网络与草稿、关于/性能/后台、扩展管理、更新、侧栏偏好分别拆在独立 partial 文件中。
/// 密钥绝不进入任何 VM 字符串属性。
/// </summary>
public sealed partial class SettingsPageViewModel : ViewModelBase
{
    public SettingsPageViewModel()
    {
        SubPages = SettingsNavCatalog.SubPages
            .Select(p => new SettingsSubPageViewModel(p.Id, p.Title, string.Empty, p.SearchTerms))
            .ToArray();
        // “跟随默认”始终可选：模型查询失败或尚未返回时下拉也不该是空白。
        ModelChoices.Add(new ModelChoice(null, "跟随默认"));
        SelectedModel = ModelChoices[0];
        ModelChoices.CollectionChanged += (_, _) => RebuildFilteredModels();
        RebuildCategories();
        SyncPlugins(null);
    }

    /// <summary>侧栏条目（唯一真源）：搜索过滤、升降级重排都只改这一份集合。</summary>
    public ObservableCollection<SettingsCategoryViewModel> FilteredCategories { get; } = new();

    /// <summary>与 <see cref="FilteredCategories"/> 指向同一集合。</summary>
    public ObservableCollection<SettingsCategoryViewModel> Categories => FilteredCategories;

    public IReadOnlyList<SettingsSubPageViewModel> SubPages { get; }

    [ObservableProperty] private WorkbenchCustomizationViewModel? _customization;
    [ObservableProperty] private IReadOnlyList<BuiltInModuleViewModel> _builtInModules = Array.Empty<BuiltInModuleViewModel>();
    public void AttachBuiltInModules(IReadOnlyList<BuiltInModuleViewModel> modules) => BuiltInModules = modules;

    public event EventHandler? ReturnRequested;
    public event EventHandler? DraftsDiscarded;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private SettingsCategoryViewModel? _selectedCategory;
    [ObservableProperty] private NotificationPreferencesViewModel? _notificationPreferences;
    [ObservableProperty] private SettingSaveState _appearanceState;
    [ObservableProperty] private string? _appearanceStateText;
    [ObservableProperty] private SettingSaveState _modelsState;
    [ObservableProperty] private string? _modelsStateText;
    [ObservableProperty] private SettingSaveState _networkState;
    [ObservableProperty] private string? _networkStateText;
    [ObservableProperty] private bool _isModelApplying;
    [ObservableProperty] private bool _isEndpointSaving;

    private int _attachmentGeneration;
    private Context? _context;
    private bool _suppressThemeApply;

    /// <summary>自测接缝：读取当前注入的运行上下文。</summary>
    internal Context? AttachedContext => _context;

    public bool IsMock => _context?.IsMock ?? true;
    public string? DataRoot => _context?.DataRoot ?? Program.SelfTestDataRoot;
    public string WorkspaceStatus => DataRoot is { } data ? WorkspacePool.For(data).Status : "不可用";
    internal void RefreshWorkspaceStatus() => OnPropertyChanged(nameof(WorkspaceStatus));

    public bool HasNotificationPreferences => NotificationPreferences is not null;
    public bool HasSearchResults => FilteredCategories.Count > 0;
    public string SearchSummary => SearchText.Trim().Length == 0 ? string.Empty : $"找到 {FilteredCategories.Count} 个分类";
    public string CategoryTitle => SelectedCategory?.Title ?? "没有匹配的设置";

    /// <summary>当前二级页 id；空串表示停在分类首页。</summary>
    [ObservableProperty] private string _currentPageId = "";

    public string PageTitle => CurrentPageId.Length == 0
        ? CategoryTitle
        : SubPages.FirstOrDefault(p => p.Id == CurrentPageId)?.Title
            ?? SubPageFallbackTitle(CurrentPageId)
            ?? CategoryTitle;

    public string Breadcrumb
    {
        get
        {
            if (CurrentPageId.Length == 0) return CategoryTitle;
            var parts = new List<string> { CategoryTitle };
            var prefix = "";
            foreach (var segment in CurrentPageId.Split('.'))
            {
                prefix = prefix.Length == 0 ? segment : prefix + "." + segment;
                var page = SubPages.FirstOrDefault(p => p.Id == prefix);
                if (page is not null) parts.Add(page.Title);
                else if (SubPageFallbackTitle(prefix) is { } fallback) parts.Add(fallback);
            }
            return string.Join(" › ", parts);
        }
    }

    public IReadOnlyList<SettingsCrumb> BreadcrumbTrail
    {
        get
        {
            var crumbs = new List<SettingsCrumb>();
            if (CurrentPageId.Length == 0)
            {
                crumbs.Add(new(CategoryTitle, "", true));
                return crumbs;
            }
            crumbs.Add(new(CategoryTitle, "", false));
            var prefix = "";
            foreach (var segment in CurrentPageId.Split('.'))
            {
                prefix = prefix.Length == 0 ? segment : prefix + "." + segment;
                var title = SubPages.FirstOrDefault(p => p.Id == prefix)?.Title
                    ?? SubPageFallbackTitle(prefix);
                if (title is { Length: > 0 }) crumbs.Add(new(title, prefix, false));
            }
            if (crumbs.Count > 1) crumbs[^1] = crumbs[^1] with { IsCurrent = true };
            return crumbs;
        }
    }

    [RelayCommand]
    private void OpenCrumb(string? id)
    {
        if (string.IsNullOrEmpty(id)) GoBack();
        else OpenPage(id);
    }

    private string? SubPageFallbackTitle(string id) =>
        id.StartsWith("shortcuts.", StringComparison.Ordinal)
            ? Uri.UnescapeDataString(id["shortcuts.".Length..])
            : ExtensionPageTitle(id);

    public bool IsSubPage => CurrentPageId.Length > 0;
    public string ActivePageId => CurrentPageId.Length > 0 ? CurrentPageId : SelectedCategory?.Id ?? "appearance";
    public bool IsSearching => SearchText.Trim().Length > 0;

    public IReadOnlyList<SettingsSubPageViewModel> CategorySubPages =>
        SubPages.Where(page => page.Id == SelectedCategory?.Id ||
            page.Id.StartsWith((SelectedCategory?.Id ?? "") + ".", StringComparison.Ordinal)).ToArray();

    public bool HasSubPages => CategorySubPages.Count > 1;

    public void OpenPage(string id)
    {
        CurrentPageId = id;
        NotifyPageState();
    }

    public void GoBack()
    {
        CurrentPageId = "";
        NotifyPageState();
    }

    private void NotifyPageState()
    {
        foreach (var name in new[]
                 {
                     nameof(CurrentPageId), nameof(Breadcrumb), nameof(BreadcrumbTrail), nameof(PageTitle),
                     nameof(ShowDraftBanner), nameof(BackToolTip), nameof(IsSubPage), nameof(CategorySubPages),
                     nameof(HasSubPages), nameof(ActivePageId), nameof(IsSearching), nameof(ShowMarketplace),
                     nameof(ShowMarketplaceGroup), nameof(ShowExtensionDetail), nameof(MarketplaceGroupId),
                     nameof(MarketplaceGroupPlugins), nameof(ShowPinSection),
                 })
            OnPropertyChanged(name);
        NotifyCategoryVisibility();
    }

    [RelayCommand] private void BackToCategory() => GoBack();

    public bool ShowAppearance => SelectedCategory?.Id == "appearance" && CurrentPageId.Length == 0;
    public bool ShowBrowserSettings => SelectedCategory?.Id == "browser";
    public bool ShowFunctions => SelectedCategory?.Id == "functions" && CurrentPageId.Length == 0;
    public bool ShowConfigSection => SelectedCategory?.Id == "config";

    public bool ShowWorkbenchSection => SelectedCategory?.Id is
        "appearance" or "functions" or "config" or "browser" or "terminal" or "files";

    public string WorkbenchSectionId => SelectedCategory?.Id switch
    {
        "functions" => "functions", "config" => "config", "browser" => "browser",
        "terminal" or "files" or "automation" => SelectedCategory.Id,
        _ => "appearance",
    };

    public bool ShowModels => SelectedCategory?.Id == "models" && CurrentPageId.Length == 0;
    public bool ShowProviderList => IsModelsCategory && CurrentPageId == "models.providers";
    public bool ShowProviderEditor => IsModelsCategory && CurrentPageId == "models.providers.edit";
    public bool ShowPresetPicker => IsModelsCategory && CurrentPageId == "models.providers.add";
    private bool IsModelsCategory => SelectedCategory?.Id == "models";
    public bool IsProviderPageOpen => IsModelsCategory
        && CurrentPageId is "models.providers" or "models.providers.add" or "models.providers.edit";

    public bool ShowSecurity => SelectedCategory?.Id == "security";
    public SecurityCenterViewModel Security { get; } = new();
    public bool ShowNetwork => SelectedCategory?.Id == "network";
    public bool ShowNotifications => SelectedCategory?.Id == "notifications";
    public bool ShowBackground => SelectedCategory?.Id == "background";
    public bool ShowAbout => SelectedCategory?.Id == "about";
    public bool ShowModules => SelectedCategory?.Id == "modules";
    public bool ShowShortcuts => SelectedCategory?.Id == "shortcuts";
    [ObservableProperty] private Avalonia.Controls.Control? _shortcutsContent;

    public void OpenShortcutsGroup(string group) => OpenPage("shortcuts." + Uri.EscapeDataString(group));
    public void CloseShortcutsGroup() => GoBack();

    public string? ShortcutsGroupId =>
        ShowShortcuts && CurrentPageId.StartsWith("shortcuts.", StringComparison.Ordinal)
            ? Uri.UnescapeDataString(CurrentPageId["shortcuts.".Length..])
            : null;

    public bool ShowStorage => SelectedCategory?.Id == "storage" && CurrentPageId.Length == 0;
    public bool ShowPerformanceMemory => SelectedCategory?.Id == "performance";
    [ObservableProperty] private Avalonia.Controls.Control? _storageContent;
    public bool ShowPerformance => SelectedCategory?.Id == "perf-monitor";
    public bool ShowPerformanceHint => ShowPerformance && (!PerformancePluginAvailable || PerformanceContent is null);
    public string PerformanceHintText => PerformanceDiagnostic ?? "性能监控扩展未安装或未启用。";
    [ObservableProperty] private Avalonia.Controls.Control? _performanceContent;
    [ObservableProperty] private bool _performancePluginAvailable;
    [ObservableProperty] private string? _performanceDiagnostic;
    partial void OnPerformancePluginAvailableChanged(bool value) => OnPropertyChanged(nameof(ShowPerformanceHint));
    partial void OnPerformanceDiagnosticChanged(string? value) => OnPropertyChanged(nameof(PerformanceHintText));

    public bool ShowArchive => SelectedCategory?.Id == "storage" && CurrentPageId == "storage.archive";
    [RelayCommand] public void OpenArchivePage() => OpenPage("storage.archive");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowArchiveEmpty))]
    private Avalonia.Controls.Control? _archiveContent;
    public bool ShowArchiveEmpty => ShowArchive && ArchiveContent is null;

    public bool ShowOtherHub => SelectedCategory?.Id == OtherHubId;
    public bool ShowModelRow => ShowModels && MatchesOption("模型与思考 模型 默认 model");
    public bool ShowThinkingRow => ShowModels && MatchesOption("模型与思考 思考 等级 默认 thinking");
    public bool ShowProxyRow => ShowNetwork && MatchesOption("网络与端点 代理 网络 proxy URL");
    public bool ShowEndpointRow => ShowNetwork && MatchesOption("网络与端点 自定义端点 API Key 环境变量 endpoint provider URL");
    public bool ShowEndpointForm => ShowEndpointRow && EndpointFormOpen;
    public bool CanChangeModel => !IsMock && !IsModelApplying;
    public bool IsSettingsBusy => IsModelApplying || IsEndpointSaving;

    public void AttachNotificationPreferences(NotificationPreferencesViewModel preferences) => NotificationPreferences = preferences;
    partial void OnNotificationPreferencesChanged(NotificationPreferencesViewModel? value) => OnPropertyChanged(nameof(HasNotificationPreferences));
    partial void OnIsModelApplyingChanged(bool value) { OnPropertyChanged(nameof(CanChangeModel)); OnPropertyChanged(nameof(IsSettingsBusy)); }
    partial void OnIsEndpointSavingChanged(bool value) => OnPropertyChanged(nameof(IsSettingsBusy));
    partial void OnSearchTextChanged(string value) => UpdateCategoryFilter();

    partial void OnSelectedCategoryChanged(SettingsCategoryViewModel? value)
    {
        if (value is not null && CurrentPageId.Length > 0 &&
            !(CurrentPageId == value.Id || CurrentPageId.StartsWith(value.Id + ".", StringComparison.Ordinal)))
            CurrentPageId = "";
        NotifyPageState();
        RebuildRelatedLinks();
        OnPropertyChanged(nameof(CurrentCategoryCanPin));
        OnPropertyChanged(nameof(CurrentCategoryIsPinned));
    }

    private void UpdateCategoryFilter()
    {
        var term = SearchText.Trim();
        var previousId = SelectedCategory?.Id ?? SettingsNavCatalog.DefaultCategoryId;
        FilteredCategories.Clear();
        if (term.Length == 0)
        {
            foreach (var item in EnumerateSidebarItems(_navStore.Current, IsCategoryAvailable))
                FilteredCategories.Add(item);
        }
        else
        {
            foreach (var definition in SettingsNavCatalog.All)
            {
                if (!IsCategoryAvailable(definition.Id) || !SettingsNavLayout.Matches(definition, term)) continue;
                FilteredCategories.Add(ToCategory(definition, _navStore.Current));
            }
        }
        SelectedCategory = FilteredCategories.FirstOrDefault(category => category.Id == previousId)
            ?? FilteredCategories.FirstOrDefault();
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(SearchSummary));
        NotifyCategoryVisibility();
        RaiseNavigationRebuilt();
    }

    private bool MatchesOption(string terms) =>
        SearchText.Trim().Length == 0 || terms.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase);

    private void NotifyCategoryVisibility()
    {
        foreach (var name in new[]
                 {
                     nameof(CategoryTitle), nameof(ShowAppearance), nameof(ShowFunctions), nameof(ShowConfigSection),
                     nameof(ShowWorkbenchSection), nameof(ShowGraphSettings), nameof(WorkbenchSectionId),
                     nameof(ShowModels), nameof(ShowProviderList), nameof(ShowProviderEditor), nameof(ShowPresetPicker),
                     nameof(IsProviderPageOpen), nameof(ProviderSummary), nameof(ShowSecurity), nameof(ShowAdvanced),
                     nameof(ShowAgentMemory), nameof(ShowNetwork), nameof(ShowNotifications), nameof(ShowBackground),
                     nameof(ShowAbout), nameof(ShowModules), nameof(ShowStorage), nameof(ShowPerformanceMemory),
                     nameof(ShowPerformance), nameof(ShowPerformanceHint), nameof(ShowArchive), nameof(ShowArchiveEmpty),
                     nameof(ShowShortcuts), nameof(ShowOtherHub), nameof(OtherHubItems), nameof(ShowModelRow),
                     nameof(ShowThinkingRow), nameof(ShowProxyRow), nameof(ShowEndpointRow), nameof(ShowEndpointForm),
                     nameof(ShowMarketplace), nameof(ShowMarketplaceGroup), nameof(ShowExtensionDetail),
                     nameof(MarketplaceGroupId), nameof(MarketplaceGroupPlugins),
                 })
            OnPropertyChanged(name);
    }

    [RelayCommand] private void ReturnToWorkspace() => ReturnRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void BackOrReturn()
    {
        if (IsSubPage) { GoBack(); return; }
        ReturnRequested?.Invoke(this, EventArgs.Empty);
    }

    public string BackToolTip => IsSubPage ? "返回上一级" : "返回工作区";

    /// <summary>设置页的运行时依赖；mock 模式下只读数据不可得的回调为 null。</summary>
    public sealed record Context(
        AppSettingsStore Store,
        bool IsMock,
        Func<string?> CurrentModel,
        Func<CancellationToken, Task<RpcResponse>>? QueryModels,
        string? AgentDirectory,
        string? DataRoot,
        string? LogsDirectory,
        Func<string?> ApprovalText,
        Func<string?> ApprovalDiagnostic,
        Func<string?> LastStartupFailure,
        Func<string> ProjectPath,
        Func<string, Task> OpenFolder,
        Func<string, Task> CopyText,
        Func<bool>? IsTurnActive = null,
        Func<string, string, CancellationToken, Task<RpcResponse>>? SetModel = null,
        Func<string, CancellationToken, Task<RpcResponse>>? SetThinkingLevel = null,
        Func<CancellationToken, Task<ThinkingLevelAvailability>>? QueryThinkingLevels = null,
        Func<CancellationToken, Task<RpcResponse>>? QueryState = null,
        Func<Task>? RestartSession = null,
        Action<string, string>? SaveCredential = null,
        Func<string, ValueTask<string?>>? ResolveCredential = null,
        Action<string?>? ModelApplied = null,
        bool UsesEndpointModelIds = false);

    // ── 外观主题 ──
    [ObservableProperty] private int _themeIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAppearanceError))]
    private string? _appearanceError;

    public bool HasAppearanceError => AppearanceError is not null;

    partial void OnThemeIndexChanged(int value)
    {
        if (_suppressThemeApply || _context is null) return;

        var theme = value switch { 1 => "light", 2 => "dark", _ => "system" };
        try
        {
            var next = _context.Store.Update(current => current with { Theme = theme });
            if (Avalonia.Application.Current is { } app)
                app.RequestedThemeVariant = ThemeVariantFor(next.Theme);
            if (Customization is { } customization && customization.Current.Theme != next.Theme)
                customization.Change(settings => settings with { Theme = next.Theme });

            AppearanceError = null;
            AppearanceState = SettingSaveState.Applied;
            AppearanceStateText = "已保存 · 当前已应用";
        }
        catch (Exception ex)
        {
            AppearanceError = $"主题保存失败：{ex.GetBaseException().Message}";
            AppearanceState = SettingSaveState.Failed;
            AppearanceStateText = "失败回退 · 沿用已保存的主题";
            _suppressThemeApply = true;
            ThemeIndex = IndexFor(_context.Store.Current.Theme);
            _suppressThemeApply = false;
        }
    }

    public static ThemeVariant ThemeVariantFor(string theme) => theme switch
    {
        "light" => ThemeVariant.Light,
        "dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    private static int IndexFor(string theme) => theme switch
    {
        "light" => 1,
        "dark" => 2,
        _ => 0,
    };

    /// <summary>组合根注入运行上下文并触发首次填充。</summary>
    public void Attach(Context context)
    {
        _attachmentGeneration++;
        _queryCts?.Cancel();
        _thinkingCts?.Cancel();
        _context = context;
        ConfirmedModel = context.IsMock ? null : context.CurrentModel();
        Security.Navigate = OpenPage;
        Security.Attach(context.DataRoot ?? context.Store.DataRoot, path => _ = context.OpenFolder(path));
        RebuildSearchKeywords();
        AttachNavPreference(context.DataRoot);
        Advanced.Attach(context.Store, Security);
        SyncPlugins(context.DataRoot);
        AttachMemory(context);

        _suppressDraftTracking = true;
        _suppressThemeApply = true;
        ThemeIndex = IndexFor(context.Store.Current.Theme);
        _suppressThemeApply = false;

        var current = context.Store.Current;
        AttachBackgroundAndPerformance(current);
        AttachNetworkAndProviders(current);
        AttachModelsState(context, current);
        AttachAboutState(context);

        AppearanceState = SettingSaveState.Unchanged;
        AppearanceStateText = null;
        OnPropertyChanged(nameof(IsMock));
        OnPropertyChanged(nameof(ModelSectionAvailable));
        OnPropertyChanged(nameof(CanChangeModel));
        OnPropertyChanged(nameof(CanOpenFolders));
        _suppressDraftTracking = false;
        DraftsDiscarded?.Invoke(this, EventArgs.Empty);
        NotifyDraftState();

        if (!context.IsMock && context.QueryModels is not null) _ = RefreshModelsAsync();
        if (!context.IsMock && context.QueryThinkingLevels is not null) _ = RefreshThinkingLevelsAsync();
        _ = CheckPendingOrInterruptedUpdateAsync();
        if (context.Store.Current.AutoCheckUpdates) _ = CheckForUpdatesAsync();
    }

    private bool TryUpdateStore(Func<AppSettings, AppSettings> change, out string? error)
    {
        try
        {
            _context!.Store.Update(change);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
