using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Fufucode.App.Infrastructure;
using Fufucode.App.Views;

namespace Fufucode.App.Views;

/// <summary>浮动停靠窗：把页面或区域浮出、停回，同步宿主与渲染浮窗。</summary>
internal sealed class FloatingDocks(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal sealed record FloatingDockHost(Window Window, DockRegionView Dock);
    internal Dictionary<string, FloatingDockHost> Windows { get; } = new(StringComparer.Ordinal);
    internal bool RenderingDockPages { get; set; }
    private DispatcherTimer? _floatingDimensionDebounce;

    private void DebounceSaveWorkspaceDimensions()
    {
        if (_floatingDimensionDebounce is null)
        {
            _floatingDimensionDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _floatingDimensionDebounce.Tick += (_, _) =>
            {
                _floatingDimensionDebounce.Stop();
                _shell.SaveWorkspaceDimensions();
            };
        }
        _floatingDimensionDebounce.Stop();
        _floatingDimensionDebounce.Start();
    }

    internal IEnumerable<DockRegionView> AllDockHosts() => _shell.Docks().Concat(Windows.Values.Select(host => host.Dock));
    internal Window? FloatingDockWindowForTesting(string id) => Windows.GetValueOrDefault(id)?.Window;

    internal string? FloatDockPage(string id, double? preferredWidth = null, double? preferredHeight = null)
    {
        if (!_shell.CanOpenDockPage(id)) return null;
        var floating = _shell.DockLayout.FloatPage(id);
        if (floating is null) return null;
        // 性能页等信息密集型页面需要在首次显示前就有足够画布；已有更大尺寸时保留用户设置。
        if (preferredWidth is { } width) floating.Width = Math.Max(floating.Width, width);
        if (preferredHeight is { } height) floating.Height = Math.Max(floating.Height, height);
        _shell.RenderDockPages(); _shell.SaveWorkspaceDimensions();
        return floating.Id;
    }

    internal string? FloatDockRegion(DockZone zone)
    {
        var floating = _shell.DockLayout.FloatRegion(zone);
        if (floating is null) return null;
        _shell.RenderDockPages(); _shell.SaveWorkspaceDimensions();
        return floating.Id;
    }

    internal void DockFloatingRegion(string id, DockZone? destination = null)
    {
        _shell.DockLayout.DockFloating(id, destination);
        _shell.RenderDockPages(); _shell.SaveWorkspaceDimensions();
    }

    /// <summary>停靠回主窗时先让浮动窗淡出，再交给停靠区展开动画，避免窗口瞬间消失。</summary>
    private void DockFloatingRegionAnimated(string id, DockZone? destination = null)
    {
        if (!Windows.TryGetValue(id, out var host) || !host.Window.IsVisible || Motion.Reduced)
        { DockFloatingRegion(id, destination); return; }
        var window = host.Window;
        var committed = false;
        _ = Motion.AnimateValue(1, 0, Motion.Fast, value => window.Opacity = value, () =>
        {
            if (committed) return;
            committed = true;
            window.Opacity = 1;
            _shell.AnimateNextLayout = true;
            DockFloatingRegion(id, destination);
        });
    }

    private void HideFloatingRegion(string id)
    {
        if (_shell.DockLayout.Floating.FirstOrDefault(item => item.Id == id) is not { } floating) return;
        floating.Hidden = true;
        if (Windows.TryGetValue(id, out var host)) host.Window.Hide();
        _shell.SynchronizeAuxiliaryPageVisibility();
        _shell.SaveWorkspaceDimensions();
    }

    internal void SynchronizeFloatingHosts()
    {
        foreach (var id in Windows.Keys.Where(id => !_shell.DockLayout.Floating.Any(item => item.Id == id)).ToArray())
        {
            var host = Windows[id];
            foreach (var page in _shell.WorkbenchPages.Values) host.Dock.DetachPage(page.Content);
            Windows.Remove(id);
            host.Window.Content = null; host.Window.Close();
        }
        foreach (var floating in _shell.DockLayout.Floating)
        {
            if (Windows.ContainsKey(floating.Id)) continue;
            var id = floating.Id;
            var dock = new DockRegionView { FloatingId = id, Zone = floating.HomeZone };
            var window = new Window
            {
                Title = "Fufucode · 辅助栏", Width = floating.Width, Height = floating.Height,
                // 单行标题栏需同时容纳标题、停靠工具与三枚窗口键；420 是它们不挤压的最小宽度。
                MinWidth = 420, MinHeight = 200, ShowInTaskbar = false,
                WindowDecorations = WindowDecorations.BorderOnly,
                WindowStartupLocation = WindowStartupLocation.Manual,
                RequestedThemeVariant = _shell.Window.RequestedThemeVariant, Topmost = floating.Topmost
            };
            window.Bind(Window.BackgroundProperty, new DynamicResourceExtension("AppWindowBackground"));
            // 单行标题栏：标题（拖动区）+ 两个紧凑图标键 + 窗口按钮。
            // 文字按钮与自绘复选框夹在 32px 标题栏里会互相挤压、裁切；
            // “停靠回原栏”保留一键直达，其余停靠目标与置顶收进 ⋯ 菜单。
            var title = new TextBlock { Text = window.Title, Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
            title.Bind(TextBlock.TextProperty, window.GetObservable(Window.TitleProperty));
            var titleDrag = new Border { Name = "FloatingDockDragHandle", Child = title, Background = Avalonia.Media.Brushes.Transparent };
            PixelPoint? dragStart = null;
            PixelPoint windowStart = default;
            titleDrag.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(window).Properties.IsLeftButtonPressed) return;
                if (e.ClickCount == 2)
                {
                    window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    return;
                }
                dragStart = window.PointToScreen(e.GetPosition(window));
                windowStart = window.Position;
                e.Pointer.Capture(titleDrag);
                e.Handled = true;
            };
            titleDrag.PointerMoved += (_, e) =>
            {
                if (dragStart is not { } start) return;
                var cursor = window.PointToScreen(e.GetPosition(window));
                window.Position = new PixelPoint(windowStart.X + cursor.X - start.X, windowStart.Y + cursor.Y - start.Y);
                _shell.UpdateDockDropTargetFromScreen(cursor);
            };
            titleDrag.PointerReleased += (_, e) =>
            {
                if (dragStart is null) return;
                var cursor = window.PointToScreen(e.GetPosition(window));
                dragStart = null;
                e.Pointer.Capture(null);
                _shell.UpdateDockDropTargetFromScreen(null);
                if (_shell.DockTargetAtScreen(cursor) is { } destination)
                    DockFloatingRegionAnimated(id, destination);
                e.Handled = true;
            };
            titleDrag.PointerCaptureLost += (_, _) =>
            {
                dragStart = null;
                _shell.UpdateDockDropTargetFromScreen(null);
            };
            var dockBack = Views.WorkbenchUi.IconButton("ArrowEnterLeft", "停靠回原栏");
            dockBack.Classes.Add("toolButton");
            dockBack.Width = dockBack.Height = 28;
            dockBack.Click += (_, _) => DockFloatingRegionAnimated(id);
            var optionsMenu = new MenuFlyout();
            foreach (var zone in Enum.GetValues<DockZone>())
            {
                var target = zone;
                var item = new MenuItem { Header = zone switch { DockZone.Left => "停靠到左栏", DockZone.Right => "停靠到右栏", _ => "停靠到底栏" } };
                item.Click += (_, _) => DockFloatingRegionAnimated(id, target);
                optionsMenu.Items.Add(item);
            }
            optionsMenu.Items.Add(new Separator());
            var topmostItem = new MenuItem
            {
                Header = "置顶窗口", ToggleType = MenuItemToggleType.CheckBox, IsChecked = floating.Topmost
            };
            topmostItem.Click += (_, _) =>
            {
                if (FindState() is not { } state) return;
                state.Topmost = window.Topmost = topmostItem.IsChecked;
                _shell.SaveWorkspaceDimensions();
            };
            optionsMenu.Items.Add(topmostItem);
            var options = Views.WorkbenchUi.IconButton("More", "更多停靠选项与置顶");
            options.Classes.Add("toolButton");
            options.Width = options.Height = 28;
            options.Flyout = optionsMenu;
            var dockActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
                Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
            dockActions.Children.Add(dockBack); dockActions.Children.Add(options);
            var captionActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var minimize = new CaptionAssetButton { Kind = "minimize" };
            var maximize = new CaptionAssetButton { Kind = "maximize" };
            var close = new CaptionAssetButton { Kind = "close" };
            minimize.Click += (_, _) => window.WindowState = WindowState.Minimized;
            maximize.Click += (_, _) => window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            window.PropertyChanged += (_, e) => { if (e.Property == Window.WindowStateProperty) maximize.Kind = window.WindowState == WindowState.Maximized ? "restore" : "maximize"; };
            close.Click += (_, _) => HideFloatingRegion(id);
            Avalonia.Automation.AutomationProperties.SetName(minimize, "最小化辅助栏");
            Avalonia.Automation.AutomationProperties.SetName(maximize, "最大化或还原辅助栏");
            Avalonia.Automation.AutomationProperties.SetName(close, "隐藏辅助栏");
            captionActions.Children.Add(minimize); captionActions.Children.Add(maximize); captionActions.Children.Add(close);
            // 与主窗一致：窗口按钮在标题行内垂直居中（32px 按钮 + 40px 行高，上下各 4px）。
            var captionGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Height = 40 };
            captionGrid.Children.Add(titleDrag);
            Grid.SetColumn(dockActions, 1); captionGrid.Children.Add(dockActions);
            Grid.SetColumn(captionActions, 2); captionGrid.Children.Add(captionActions);
            var captionBar = new Border { Child = captionGrid, Height = 40 }; captionBar.Classes.Add("chromeBar");
            var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            root.Children.Add(captionBar);
            Grid.SetRow(dock, 1); root.Children.Add(dock); window.Content = root;
            dock.OpenRequested += (pageId, _) =>
            {
                if (!_shell.CanOpenDockPage(pageId)) return;
                _shell.DockLayout.OpenInFloating(pageId, id); _shell.RenderDockPages(); _shell.SaveWorkspaceDimensions();
            };
            dock.SelectRequested += pageId => _shell.OpenDockPage(pageId, dock.Zone);
            dock.MoveRequested += _shell.MoveDockPage;
            dock.CloseRequested += _shell.CloseDockPage;
            dock.HideRequested += _ => HideFloatingRegion(id);
            dock.FloatPageRequested += pageId => FloatDockPage(pageId);
            dock.FloatRegionRequested += () => DockFloatingRegionAnimated(id);
            // 浮动窗口里的页签同样可以拖回主窗停靠区：屏幕坐标统一交给主窗命中。
            dock.DragPositionChanged += _shell.UpdateDockDropTargetFromScreen;
            dock.PageDragged += _shell.DropDockPageAtScreen;
            dock.PinRequested += pageId =>
            {
                if (!_shell.DockLayout.PinnedPages.Remove(pageId)) _shell.DockLayout.PinnedPages.Add(pageId);
                _shell.RenderDockPages(); _shell.SaveWorkspaceDimensions();
            };
            dock.ReorderRequested += (pageId, index) => { _shell.DockLayout.Reorder(pageId, index); _shell.RenderDockPages(); _shell.SaveWorkspaceDimensions(); };
            // Local controls keep their own input semantics. Configured actions use _shell.Window window's focus.
            window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Handled || _shell.ShortcutsPage?.IsRecording == true) return;
                var focused = window.FocusManager?.GetFocusedElement() as Control;
                if (_shell.IsShortcutCompositionActive(focused)) return;
                if (_shell.RouteConfiguredShortcut(e, focused)) e.Handled = true;
            }, RoutingStrategies.Tunnel);
            window.Closing += (_, e) =>
            {
                // Avalonia checks owned windows before raising the owner's Closing event.
                // Hiding/cancelling that check would prevent the main shutdown handler from running.
                if (_shell.IsClosed || !Windows.ContainsKey(id) || e.CloseReason != WindowCloseReason.WindowClosing) return;
                e.Cancel = true; HideFloatingRegion(id);
            };
            window.SizeChanged += (_, _) => Capture();
            window.PositionChanged += (_, _) => Capture();
            window.Activated += (_, _) => _shell.Notifications?.SetWindowFocused(true);
            window.Deactivated += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(_shell.RefreshNotificationFocus);
            Windows.Add(id, new(window, dock));
            void Capture()
            {
                if (RenderingDockPages || FindState() is not { } state) return;
                state.Width = window.Width; state.Height = window.Height;
                state.X = window.Position.X; state.Y = window.Position.Y;
                DebounceSaveWorkspaceDimensions();
            }
            FloatingDockState? FindState() => _shell.DockLayout.Floating.FirstOrDefault(item => item.Id == id);
        }
    }

    internal void RenderFloatingWindows()
    {
        // Restoring the layout happens in the main-window constructor, before its native owner is shown.
        if (_shell.IsClosed || !_shell.Window.IsVisible) return;
        foreach (var floating in _shell.DockLayout.Floating)
        {
            var host = Windows[floating.Id];
            host.Window.RequestedThemeVariant = _shell.Window.RequestedThemeVariant;
            host.Window.Topmost = floating.Topmost;
            var appearance = _shell.Customization?.Current ?? new();
            host.Window.FontSize = appearance.FontSize;
            host.Window.FontFamily = _shell.Window.FontFamily;
            foreach (var resource in _shell.Window.Resources) host.Window.Resources[resource.Key] = resource.Value;
            host.Window.Classes.Set("fluentWorkbench", true);
            host.Dock.ApplyAppearance(appearance);
            host.Window.Title = "Fufucode · " + string.Join(" / ", floating.Pages
                .Where(_shell.WorkbenchPages.ContainsKey).Select(id => _shell.WorkbenchPages[id].Title));
            if (floating.Hidden) { host.Window.Hide(); continue; }
            if (!host.Window.IsVisible)
            {
                host.Window.Position = VisibleFloatingPosition(floating, host.Window);
                host.Window.Opacity = 0;
                host.Window.Show(_shell.Window);
                AnimateFloatingWindowIn(host.Window);
            }
        }
    }

    /// <summary>新出现的独立页面淡入并从下方轻抬，替代直接闪现。</summary>
    private static void AnimateFloatingWindowIn(Window window)
    {
        if (Motion.Reduced || Integration.MemoryProfile.DisableVisualEffects || window.Content is not Control content)
        { window.Opacity = 1; return; }
        var transform = new TranslateTransform(0, 10);
        content.RenderTransform = transform;
        _ = Motion.AnimateValue(0, 1, Motion.StandardDuration,
            value => { window.Opacity = value; transform.Y = 10 * (1 - value); },
            () => { window.Opacity = 1; transform.Y = 0; });
    }

    private PixelPoint VisibleFloatingPosition(FloatingDockState state, Window window)
    {
        var candidate = state.X is { } x && state.Y is { } y ? new PixelPoint(x, y) : new PixelPoint(_shell.Window.Position.X + 48, _shell.Window.Position.Y + 48);
        var screens = window.Screens.All;
        var screen = screens.FirstOrDefault(item => item.WorkingArea.Contains(candidate)) ?? window.Screens.ScreenFromWindow(_shell.Window) ?? window.Screens.Primary;
        if (screen is null) return candidate;
        var area = screen.WorkingArea;
        var width = (int)Math.Ceiling(state.Width * screen.Scaling);
        var height = (int)Math.Ceiling(state.Height * screen.Scaling);
        return new PixelPoint(Math.Clamp(candidate.X, area.X, Math.Max(area.X, area.Right - width)),
            Math.Clamp(candidate.Y, area.Y, Math.Max(area.Y, area.Bottom - height)));
    }

    internal void DisposeFloatingDocks()
    {
        if (_floatingDimensionDebounce?.IsEnabled == true)
        {
            _floatingDimensionDebounce.Stop();
            _shell.SaveWorkspaceDimensions();
        }
        foreach (var host in Windows.Values.ToArray())
        {
            foreach (var page in _shell.WorkbenchPages.Values) host.Dock.DetachPage(page.Content);
            host.Window.Content = null; host.Window.Close();
        }
        Windows.Clear();
    }
}
