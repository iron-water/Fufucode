using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置页工作台分区内容区。按分组标题 + 行式条目组织；
/// 切换页面时重建，同一页面内配置变化只刷新取值，不重建控件树。
/// 具体页面拆在 <c>Views/Settings/WorkbenchSectionsView.*.cs</c>。
/// </summary>
public sealed partial class WorkbenchSectionsView : UserControl
{
    private bool _refreshing;
    private bool _attached;
    private bool _firstGroup = true;
    private WorkbenchCustomizationViewModel? _vm;
    private NotificationDeliveryViewModel? _delivery;
    private BrowserSettingsViewModel? _browserSettings;
    private StackPanel? _rows;
    private string? _builtPage;
    private readonly List<Action<WorkbenchAppearance>> _bindings = new();
    private readonly Dictionary<Control, bool> _searchBaseline = new();

    public static readonly StyledProperty<string> PageProperty =
        AvaloniaProperty.Register<WorkbenchSectionsView, string>(nameof(Page), "appearance");
    public static readonly StyledProperty<bool> SearchActiveProperty =
        AvaloniaProperty.Register<WorkbenchSectionsView, bool>(nameof(SearchActive));
    public static readonly StyledProperty<string> SearchTextProperty =
        AvaloniaProperty.Register<WorkbenchSectionsView, string>(nameof(SearchText), "");

    public string Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public bool SearchActive
    {
        get => GetValue(SearchActiveProperty);
        set => SetValue(SearchActiveProperty, value);
    }

    public string SearchText
    {
        get => GetValue(SearchTextProperty);
        set => SetValue(SearchTextProperty, value);
    }

    public void AttachNotificationDelivery(NotificationDeliveryViewModel? delivery)
    {
        _delivery = delivery;
        if (delivery is not null)
        {
            delivery.Changed += () => Dispatcher.UIThread.Post(Refresh);
            delivery.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(NotificationDeliveryViewModel.WindowsDeliveryStatus))
                    Dispatcher.UIThread.Post(Refresh);
            };
        }
        if (Page.StartsWith("functions", StringComparison.Ordinal)) Render();
    }

    public void AttachBrowserSettings(BrowserSettingsViewModel? browserSettings)
    {
        _browserSettings = browserSettings;
        if (browserSettings is not null)
            browserSettings.Changed += _ => Dispatcher.UIThread.Post(Refresh);
        if (string.Equals(Page, "browser", StringComparison.Ordinal)) Render();
    }

    public event Action<string>? PageRequested;
    public event Action<string>? ActionRequested;

    public WorkbenchSectionsView()
    {
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.PropertyChanged -= Changed;
                _vm.ActionsChanged -= RebuildFromHost;
                _vm.PagesChanged -= RebuildFromHost;
            }
            _vm = DataContext as WorkbenchCustomizationViewModel;
            if (_vm is not null)
            {
                _vm.PropertyChanged += Changed;
                _vm.ActionsChanged += RebuildFromHost;
                _vm.PagesChanged += RebuildFromHost;
            }
            Render();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ClearRenderedContent();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PageProperty || change.Property == SearchActiveProperty ||
            change.Property == SearchTextProperty || change.Property == IsVisibleProperty)
            Render();
    }

    private void ClearRenderedContent()
    {
        Content = null;
        _rows = null;
        _builtPage = null;
        _bindings.Clear();
        _searchBaseline.Clear();
    }

    private void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkbenchCustomizationViewModel.Current)) return;
        Dispatcher.UIThread.Post(Refresh);
    }

    private void RebuildFromHost() => Dispatcher.UIThread.Post(Render);

    private void Render()
    {
        if (_vm is not { } vm) { ClearRenderedContent(); return; }
        if (!_attached || !IsVisible) return;
        var rows = new StackPanel { Spacing = 0 };
        _bindings.Clear();
        _searchBaseline.Clear();
        _firstGroup = true;
        switch (Page)
        {
            case "appearance": RenderAppearance(vm, rows); break;
            case "appearance.arrange": RenderArrangement(vm, rows); break;
            case "appearance.arrange.aux": RenderAuxiliary(vm, rows); break;
            case "functions": RenderConversation(vm, rows); break;
            case "functions.names": RenderNames(vm, rows); break;
            case "functions.floating": RenderFloating(vm, rows); break;
            case "browser": RenderBrowserSettings(vm, rows); break;
            case "terminal" or "files" or "automation": RenderFeatureStatus(vm, rows); break;
            default: RenderConfig(vm, rows); break;
        }
        _rows = rows;
        _builtPage = Page;
        RefreshValues(vm.Current);
        Content = rows;
    }

    private void Refresh()
    {
        if (!_attached || !IsVisible || _vm is not { } vm) return;
        if (_rows is null || !string.Equals(_builtPage, Page, StringComparison.Ordinal)) { Render(); return; }
        RefreshValues(vm.Current);
    }

    private void RefreshValues(WorkbenchAppearance current)
    {
        _refreshing = true;
        try
        {
            foreach (var binding in _bindings) binding(current);
            ApplySearchFilter();
        }
        finally { _refreshing = false; }
    }

    private void ApplySearchFilter()
    {
        if (_rows is null) return;
        var query = SearchText.Trim();
        if (query.Length == 0)
        {
            foreach (var child in _rows.Children.OfType<Control>()) RestoreVisibility(child);
            return;
        }

        var pendingHeaders = new List<Control>();
        foreach (var child in _rows.Children.OfType<Control>())
        {
            if (child.Classes.Contains("settingsGroupHeader") || child.Classes.Contains("settingsGroupToggle"))
            {
                pendingHeaders.Add(child);
                continue;
            }

            var visible = FilterSearchControl(child, query);
            child.IsVisible = visible;
            foreach (var header in pendingHeaders) header.IsVisible = visible;
            pendingHeaders.Clear();
        }
        foreach (var header in pendingHeaders) header.IsVisible = false;
    }

    private bool FilterSearchControl(Control control, string query)
    {
        if (!_searchBaseline.TryGetValue(control, out var baseline))
        {
            baseline = control.IsVisible;
            _searchBaseline[control] = baseline;
        }

        if (control.Classes.Contains("settingsRow"))
        {
            var terms = SettingsLayout.GetSearchTerms(control) ?? "";
            return baseline && terms.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        if (control is Border { Child: Control grouped } && control.Classes.Contains("settingsGroup"))
        {
            var visible = FilterSearchControl(grouped, query);
            grouped.IsVisible = visible;
            return visible && baseline;
        }

        if (control is Panel panel && panel.Classes.Contains("settingsGroupList"))
        {
            var visible = false;
            foreach (var child in panel.Children.OfType<Control>())
            {
                var childVisible = FilterSearchControl(child, query);
                child.IsVisible = childVisible;
                visible |= childVisible;
            }
            return visible;
        }

        return baseline;
    }

    private void RestoreVisibility(Control control)
    {
        if (_searchBaseline.TryGetValue(control, out var baseline)) control.IsVisible = baseline;
        if (control is Border { Child: Control grouped } && control.Classes.Contains("settingsGroup"))
            RestoreVisibility(grouped);
        if (control is Panel panel)
            foreach (var child in panel.Children.OfType<Control>()) RestoreVisibility(child);
    }

    private void Group(StackPanel rows, string title, params Control[] groupRows)
    {
        if (groupRows.Length == 0) return;
        if (!string.IsNullOrEmpty(title))
        {
            foreach (var row in groupRows)
            {
                var terms = SettingsLayout.GetSearchTerms(row);
                SettingsLayout.SetSearchTerms(row, string.Join(" ", new[] { terms, title }.Where(value => !string.IsNullOrWhiteSpace(value))));
            }
        }
        if (!string.IsNullOrEmpty(title))
            rows.Children.Add(SettingsLayout.GroupHeader(title, _firstGroup));
        _firstGroup = false;
        rows.Children.Add(SettingsLayout.Group(groupRows));
    }
}

internal static class WorkbenchErrors
{
    internal static void Report(Control control, Exception error)
    {
        if (TopLevel.GetTopLevel(control)?.DataContext is MainViewModel vm)
            vm.Timeline.AddNotification(error.GetBaseException().Message);
    }
}
