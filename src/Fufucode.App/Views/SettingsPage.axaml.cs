using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

public partial class SettingsPage : UserControl
{
    private readonly Dictionary<Grid, RowLayout> _rowLayouts = new();
    private readonly Dictionary<string, Vector> _categoryOffsets = new();
    private readonly Dictionary<string, Control> _sectionCache = new(StringComparer.Ordinal);
    private SettingsPageViewModel? _viewModel;
    private NotificationDeliveryViewModel? _notificationDelivery;
    private BrowserSettingsViewModel? _browserSettings;
    private WorkbenchSectionsView? _workbenchSections;
    private SecurityCenterView? _securityCenter;
    private AdvancedSettingsView? _advancedSettings;
    private MemorySettingsView? _memorySettings;
    private SettingsAboutView? _aboutView;
    private string? _displayedCategory;
    private bool _restoringScroll;
    private int _scrollGeneration;
    private bool? _compactNavigation;
    private bool _syncingNav;
    private CancellationTokenSource? _contentAnimCts;

    private sealed record Position(Control Control, int Column, int Row, int ColumnSpan, int RowSpan,
        Thickness Margin, HorizontalAlignment Alignment);
    private sealed record RowLayout(ColumnDefinitions Columns, RowDefinitions Rows, IReadOnlyList<Position> Positions);

    public SettingsPage()
    {
        InitializeComponent();
        InitializeNavigationMarker();
        // 侧栏选中项不双向绑定：搜索/升降级会重建条目实例，双向绑定会把选中写回成 null。
        SettingsCategoryList.SelectionChanged += OnNavSelectionChanged;
        CompactSettingsCategories.SelectionChanged += OnNavSelectionChanged;
        Loaded += (_, _) =>
        {
            AttachViewModel();
            _viewModel?.RefreshNavPreference();
            SyncActiveSection();
            UpdateResponsiveLayout();
            Dispatcher.UIThread.Post(SyncNavSelection, DispatcherPriority.Loaded);
        };
        DataContextChanged += (_, _) => AttachViewModel();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        SettingsScroller.ScrollChanged += (_, _) =>
        {
            if (!_restoringScroll && _displayedCategory is { } id) _categoryOffsets[id] = SettingsScroller.Offset;
        };
    }

    /// <summary>三个通知渠道共用一份已持久化偏好。</summary>
    internal void AttachNotificationDelivery(NotificationDeliveryViewModel delivery)
    {
        _notificationDelivery = delivery;
        _workbenchSections?.AttachNotificationDelivery(delivery);
    }

    /// <summary>浏览器设置真源（BRW-1）：设置页只做投影，真源由组合根创建并落盘。</summary>
    internal void AttachBrowserSettings(BrowserSettingsViewModel browserSettings)
    {
        _browserSettings = browserSettings;
        _workbenchSections?.AttachBrowserSettings(browserSettings);
    }

    private void AttachViewModel()
    {
        if (ReferenceEquals(_viewModel, DataContext)) return;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel.NavigationRebuilt -= OnNavigationRebuilt;
        }
        _viewModel = DataContext as SettingsPageViewModel;
        _categoryOffsets.Clear();
        _displayedCategory = _viewModel?.SelectedCategory?.Id;
        _scrollGeneration++;
        _restoringScroll = false;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
            _viewModel.NavigationRebuilt += OnNavigationRebuilt;
        }
        SyncNavSelection();
        SyncActiveSection();
    }

    private void OnNavigationRebuilt(object? sender, EventArgs args) => SyncNavSelection();

    private void OnNavSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_syncingNav || _viewModel is null) return;
        if (sender is ListBox { SelectedItem: SettingsCategoryViewModel category })
            _viewModel.SelectCategory(category.Id);
    }

    private void SyncNavSelection()
    {
        if (_viewModel is null) return;
        _syncingNav = true;
        try
        {
            var id = _viewModel.SelectedCategory?.Id;
            var selected = FindNavItem(SettingsCategoryList, id);
            if (id is not null && selected is null)
                selected = FindNavItem(SettingsCategoryList, SettingsPageViewModel.OtherHubId);
            SettingsCategoryList.SelectedItem = selected;

            var compactSelected = FindNavItem(CompactSettingsCategories, id);
            if (id is not null && compactSelected is null)
                compactSelected = FindNavItem(CompactSettingsCategories, SettingsPageViewModel.OtherHubId);
            CompactSettingsCategories.SelectedItem = compactSelected;
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private static SettingsCategoryViewModel? FindNavItem(ListBox list, string? id) =>
        id is null ? null : list.ItemsSource?.OfType<SettingsCategoryViewModel>().FirstOrDefault(item => item.Id == id);

    private void SyncActiveSection()
    {
        var vm = _viewModel;
        var categoryId = vm?.SelectedCategory?.Id;
        if (vm is null || string.IsNullOrEmpty(categoryId) || categoryId == SettingsPageViewModel.OtherHubId)
        {
            ActiveSectionHost.Content = null;
            return;
        }

        object? content = categoryId switch
        {
            "appearance" or "functions" or "config" or "browser" or "terminal" or "files" => GetOrCreateWorkbenchSections(vm),
            "models" => GetOrCreateSection("models", () => new SettingsModelsView()),
            "network" => GetOrCreateSection("network", () => new SettingsNetworkView()),
            "marketplace" => GetOrCreateSection("extensions", () => new SettingsExtensionsView()),
            "security" => GetOrCreateSecurityCenter(vm),
            "advanced" => GetOrCreateAdvancedSettings(vm),
            "memory" => GetOrCreateMemorySettings(vm),
            "storage" or "performance" or "perf-monitor" or "notifications" or "background" or "modules" =>
                GetOrCreateSection("system", () => new SettingsSystemView()),
            "about" => GetOrCreateAboutView(),
            "shortcuts" => vm.ShortcutsContent,
            "automation" => vm.GraphSettingsContent,
            _ => null,
        };

        if (!ReferenceEquals(ActiveSectionHost.Content, content))
        {
            ActiveSectionHost.Content = content;
        }

        SyncSubSectionProperties(vm);
    }

    private Control GetOrCreateSection(string key, Func<Control> factory)
    {
        if (!_sectionCache.TryGetValue(key, out var control))
        {
            control = factory();
            _sectionCache[key] = control;
        }
        return control;
    }

    private Control GetOrCreateWorkbenchSections(SettingsPageViewModel vm)
    {
        if (_workbenchSections is null)
        {
            var view = new WorkbenchSectionsView();
            view.ActionRequested += id =>
            {
                if (TopLevel.GetTopLevel(this) is MainWindow window) _ = window.ExecuteWorkbenchActionAsync(id);
            };
            view.PageRequested += id => _viewModel?.NavigateTo(id);
            if (_notificationDelivery is not null) view.AttachNotificationDelivery(_notificationDelivery);
            if (_browserSettings is not null) view.AttachBrowserSettings(_browserSettings);
            _workbenchSections = view;
            _sectionCache["workbench"] = view;
        }
        return _workbenchSections;
    }

    private Control GetOrCreateSecurityCenter(SettingsPageViewModel vm)
    {
        if (_securityCenter is null)
        {
            _securityCenter = new SecurityCenterView { DataContext = vm.Security };
            _sectionCache["security"] = _securityCenter;
        }
        return _securityCenter;
    }

    private Control GetOrCreateAdvancedSettings(SettingsPageViewModel vm)
    {
        if (_advancedSettings is null)
        {
            _advancedSettings = new AdvancedSettingsView { DataContext = vm.Advanced };
            _sectionCache["advanced"] = _advancedSettings;
        }
        return _advancedSettings;
    }

    private Control GetOrCreateMemorySettings(SettingsPageViewModel vm)
    {
        if (_memorySettings is null)
        {
            _memorySettings = new MemorySettingsView { DataContext = vm.Memory };
            _sectionCache["memory"] = _memorySettings;
        }
        return _memorySettings;
    }

    private Control GetOrCreateAboutView()
    {
        if (_aboutView is null)
        {
            _aboutView = new SettingsAboutView();
            _sectionCache["about"] = _aboutView;
        }
        return _aboutView;
    }

    private void SyncSubSectionProperties(SettingsPageViewModel vm)
    {
        if (_workbenchSections is not null)
        {
            if (!ReferenceEquals(_workbenchSections.DataContext, vm.Customization))
                _workbenchSections.DataContext = vm.Customization;
            _workbenchSections.Page = vm.ActivePageId;
            _workbenchSections.SearchActive = vm.IsSearching;
            _workbenchSections.SearchText = vm.SearchText;
        }
        if (_securityCenter is not null)
        {
            if (!ReferenceEquals(_securityCenter.DataContext, vm.Security))
                _securityCenter.DataContext = vm.Security;
            _securityCenter.Page = vm.ActivePageId;
        }
        if (_advancedSettings is not null && !ReferenceEquals(_advancedSettings.DataContext, vm.Advanced))
            _advancedSettings.DataContext = vm.Advanced;
        if (_memorySettings is not null && !ReferenceEquals(_memorySettings.DataContext, vm.Memory))
            _memorySettings.DataContext = vm.Memory;
    }

    private void AnimateContentIn()
    {
        _contentAnimCts?.Cancel();
        _contentAnimCts = new CancellationTokenSource();
        var host = SettingsContentHost;
        host.Opacity = 0;
        host.RenderTransform = TransformOperations.Parse("translate(0px,12px)");
        Dispatcher.UIThread.Post(() =>
        {
            if (_contentAnimCts.IsCancellationRequested) return;
            host.Opacity = 1;
            host.RenderTransform = TransformOperations.Parse("translate(0px,0px)");
        }, DispatcherPriority.Render);
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_viewModel is null) return;

        switch (args.PropertyName)
        {
            case nameof(SettingsPageViewModel.Customization):
            case nameof(SettingsPageViewModel.SearchText):
            case nameof(SettingsPageViewModel.IsSearching):
                SyncSubSectionProperties(_viewModel);
                return;

            case nameof(SettingsPageViewModel.ShortcutsContent):
            case nameof(SettingsPageViewModel.GraphSettingsContent):
                SyncActiveSection();
                return;

            case nameof(SettingsPageViewModel.ActivePageId):
                SyncActiveSection();
                Dispatcher.UIThread.Post(() =>
                {
                    SettingsScroller.Offset = default;
                    AnimateContentIn();
                    UpdateResponsiveLayout();
                }, DispatcherPriority.Loaded);
                return;

            case nameof(SettingsPageViewModel.SelectedCategory):
                SyncNavSelection();
                SyncActiveSection();
                if (!_restoringScroll && _displayedCategory is { } previous) _categoryOffsets[previous] = SettingsScroller.Offset;
                _displayedCategory = _viewModel.SelectedCategory?.Id;
                var id = _displayedCategory;
                var generation = ++_scrollGeneration;
                _restoringScroll = true;
                AnimateContentIn();
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scrollGeneration) return;
                    SettingsScroller.Offset = id is not null && _categoryOffsets.TryGetValue(id, out var offset) ? offset : default;
                    _restoringScroll = false;
                    UpdateResponsiveLayout();
                }, DispatcherPriority.Loaded);
                return;
        }
    }

    internal void UpdateResponsiveLayout()
    {
        if (Bounds.Width <= 0) return;
        var compact = Bounds.Width < 720;
        if (_compactNavigation != compact)
        {
            _compactNavigation = compact;
            SettingsCategoryList.IsVisible = !compact;
            SettingsSearchBox.IsVisible = !compact;
            CompactSettingsCategories.IsVisible = compact;
            SettingsBody.ColumnDefinitions = new ColumnDefinitions(compact ? "*" : "300,*");
            SettingsBody.RowDefinitions = new RowDefinitions(compact ? "Auto,*" : "*");
            Grid.SetColumn(SettingsContentHost, compact ? 0 : 1);
            Grid.SetRow(SettingsContentHost, compact ? 1 : 0);
        }

        var controlBudget = Bounds.Width - 32 - (compact ? 0 : 196) - 48;
        var narrowRows = controlBudget < 640;
        foreach (var grid in this.GetVisualDescendants().OfType<Grid>().Where(x => x.Classes.Contains("settingsControlRow") || x.Classes.Contains("settingsPathRow")))
        {
            if (!_rowLayouts.TryGetValue(grid, out var original))
            {
                original = new RowLayout(grid.ColumnDefinitions, grid.RowDefinitions, grid.Children.Select(child => new Position(
                    child, Grid.GetColumn(child), Grid.GetRow(child), Grid.GetColumnSpan(child), Grid.GetRowSpan(child), child.Margin, child.HorizontalAlignment)).ToArray());
                _rowLayouts.Add(grid, original);
            }
            if (!narrowRows)
            {
                grid.ColumnDefinitions = original.Columns;
                grid.RowDefinitions = original.Rows;
                foreach (var position in original.Positions) RestorePosition(position);
                continue;
            }
            var isPath = grid.Classes.Contains("settingsPathRow");
            grid.ColumnDefinitions = new ColumnDefinitions(isPath ? "*,Auto" : "28,*");
            grid.RowDefinitions = new RowDefinitions("Auto,Auto");
            foreach (var position in original.Positions)
            {
                if (isPath)
                {
                    Grid.SetRow(position.Control, position.Column == 0 ? 0 : 1);
                    Grid.SetColumn(position.Control, position.Column == 2 ? 1 : 0);
                    Grid.SetColumnSpan(position.Control, position.Column == 0 ? 2 : 1);
                }
                else
                {
                    Grid.SetRow(position.Control, position.Column >= 2 ? 1 : 0);
                    Grid.SetColumn(position.Control, position.Column >= 2 ? 0 : position.Column);
                    Grid.SetColumnSpan(position.Control, position.Column >= 2 ? 2 : 1);
                }
                if (position.Column >= 2) position.Control.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
        }
        _aboutView?.SetNarrowRows(narrowRows);
    }

    private static void RestorePosition(Position position)
    {
        Grid.SetColumn(position.Control, position.Column);
        Grid.SetRow(position.Control, position.Row);
        Grid.SetColumnSpan(position.Control, position.ColumnSpan);
        Grid.SetRowSpan(position.Control, position.RowSpan);
        position.Control.Margin = position.Margin;
        position.Control.HorizontalAlignment = position.Alignment;
    }
}
