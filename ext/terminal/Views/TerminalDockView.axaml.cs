using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.Infrastructure;
using Fufucode.Extensions.Terminal.Features.TerminalExperience;
using Fufucode.Extensions.Terminal.Infrastructure;
using Fufucode.Extensions.Terminal.ViewModels;

namespace Fufucode.Extensions.Terminal.Views;

public partial class TerminalDockView : UserControl
{
    private readonly ImeEnterGuard _imeGuard = new();
    private readonly TerminalCompositionState _composition = new();
    private TerminalDockViewModel? _dock;
    private TerminalTabViewModel? _tab;
    private bool _preeditHooked;
    private bool _followOutput = true;
    private bool _restoringScroll;
    private long _scrollGeneration;
    // A resize causes a full asynchronous ConPTY repaint. Commit the settled viewport, not every
    // intermediate splitter/animation frame (whose repaint can arrive after the next shrink).
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private bool _confirmingClose;
    internal Func<TerminalTabViewModel, Task<bool>>? ConfirmCloseForTesting { get; set; }

    /// <summary>Ctrl+Click on an OSC 8 hyperlink; the host decides whether to open it.</summary>
    public event Action<string>? LinkActivated;

    /// <summary>输入法组合预览状态；组合未提交时输入条显示临时文本。</summary>
    internal TerminalCompositionState Composition => _composition;

    /// <summary>宿主用于“复制或中断”快捷键判断命令框是否持有文本选区。</summary>
    internal TextBox CommandInputControl => TerminalInput;

    /// <summary>当前设置（由插件页面注入并持久化）；设置对话框从这里取值。</summary>
    public TerminalSettings CurrentSettings { get; private set; } = TerminalSettings.Default;

    /// <summary>设置对话框点击“应用”后触发；插件页面负责持久化。</summary>
    public event Action<TerminalSettings>? SettingsChanged;

    /// <summary>应用插件设置中的显示与交互选项（主题、字号、闪烁光标、链接）。</summary>
    public void ApplyDisplaySettings(TerminalSettings settings)
    {
        CurrentSettings = settings.Normalize();
        TerminalSurface.DefaultFontSizeDip = CurrentSettings.FontSize;
        TerminalSurface.FontSizeDip = CurrentSettings.FontSize;
        TerminalSurface.BlinkCursor = CurrentSettings.BlinkCursor;
        TerminalSurface.OpenLinks = CurrentSettings.OpenLinks;
        TerminalInput.FontSize = CurrentSettings.FontSize;
        CommandBar.Height = Math.Max(36, Math.Ceiling(CurrentSettings.FontSize * 2.1));
        TerminalThemeScope.RequestedThemeVariant = CurrentSettings.Theme switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        ApplyTerminalColors();
    }

    private void ApplyTerminalColors()
    {
        var scheme = TerminalThemeScope.ActualThemeVariant == ThemeVariant.Light
            ? TerminalColorScheme.Light : TerminalColorScheme.Dark;
        TerminalSurface.ApplyColorScheme(scheme);
        OutputScroller.Background = CommandBar.Background = TerminalSurface.SurfaceBrush;
        TerminalInput.Foreground = TerminalInput.CaretBrush = TerminalSurface.TextBrush;
        TerminalInput.SelectionBrush = TerminalSurface.SelectionFill;
    }

    private async void Settings_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var profiles = ShellProfiles.All;
        var autoLabel = "自动（" + ShellProfiles.ResolveAuto().DisplayName + "）";
        var shell = new ComboBox
        {
            ItemsSource = new[] { autoLabel }.Concat(profiles.Select(profile => ShellProfiles.Resolve(profile) is null
                ? profile.DisplayName + "（未安装）"
                : profile.DisplayName)).ToArray(),
            SelectedIndex = string.Equals(ShellProfiles.NormalizeId(CurrentSettings.ShellProfile), ShellProfiles.AutoId, StringComparison.Ordinal)
                ? 0
                : Math.Max(1, profiles.ToList().FindIndex(profile => profile.Id == CurrentSettings.ShellProfile) + 1),
            MinWidth = 300
        };
        var overrideBox = new TextBox { Text = CurrentSettings.CommandOverride, PlaceholderText = "留空使用所选 shell 的默认命令" };
        var theme = new ComboBox
        {
            ItemsSource = new[] { "跟随应用", "浅色", "深色" },
            SelectedIndex = Math.Max(0, Array.IndexOf(TerminalSettings.ThemeModes, CurrentSettings.Theme)),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        var font = new NumericUpDown { Minimum = 9, Maximum = 28, Value = (decimal)CurrentSettings.FontSize, Increment = 1 };
        var scrollback = new NumericUpDown { Minimum = 0, Maximum = 100000, Value = CurrentSettings.ScrollbackLines, Increment = 500 };
        var bell = new ComboBox
        {
            ItemsSource = TerminalSettings.BellModes,
            SelectedItem = CurrentSettings.Bell
        };
        var blink = new CheckBox { Content = "光标闪烁", IsChecked = CurrentSettings.BlinkCursor };
        var links = new CheckBox { Content = "Ctrl+Click 打开 OSC 8 链接", IsChecked = CurrentSettings.OpenLinks };
        var confirm = new CheckBox { Content = "关闭运行中的终端前确认", IsChecked = CurrentSettings.ConfirmClose };
        var cancel = new Button { Content = "取消", MinWidth = 80 };
        var apply = new Button { Content = "应用", MinWidth = 80, IsDefault = true };
        var dialog = new Window
        {
            Title = "终端设置", Width = 460, Height = 620, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = TerminalThemeScope.ActualThemeVariant,
            Content = new DockPanel
            {
                Margin = new Thickness(20), LastChildFill = true, Children =
                {
                    new StackPanel
                    {
                        [DockPanel.DockProperty] = Dock.Bottom,
                        Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Margin = new Thickness(0, 16, 0, 0), Children = { cancel, apply }
                    },
                    new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                        Content = new StackPanel
                        {
                            Spacing = 10, Children =
                            {
                                new TextBlock { Text = "默认 shell（新终端生效）" }, shell, overrideBox,
                                new TextBlock { Text = "主题" }, theme,
                                new TextBlock { Text = "字号（DIP）" }, font,
                                new TextBlock { Text = "回滚行数" }, scrollback,
                                new TextBlock { Text = "响铃" }, bell,
                                blink, links, confirm
                            }
                        }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        apply.Click += (_, _) => dialog.Close(true);
        if (!await ShowTerminalDialogAsync(dialog, owner)) return;
        // Index 0 is the automatic profile; the rest map one-to-one to ShellProfiles.All.
        var shellId = shell.SelectedIndex <= 0
            ? ShellProfiles.AutoId
            : profiles[Math.Clamp(shell.SelectedIndex - 1, 0, profiles.Count - 1)].Id;
        var settings = (CurrentSettings with
        {
            ShellProfile = shellId,
            Theme = TerminalSettings.ThemeModes[Math.Clamp(theme.SelectedIndex, 0, TerminalSettings.ThemeModes.Length - 1)],
            CommandOverride = overrideBox.Text ?? string.Empty,
            FontSize = (double)(font.Value ?? 13),
            ScrollbackLines = (int)(scrollback.Value ?? 1500),
            Bell = bell.SelectedItem as string ?? "visual",
            BlinkCursor = blink.IsChecked == true,
            OpenLinks = links.IsChecked == true,
            ConfirmClose = confirm.IsChecked == true
        }).Normalize();
        ApplyDisplaySettings(settings);
        SettingsChanged?.Invoke(settings);
    }

    internal Func<string, KeyEventArgs, bool>? ShortcutMatches
    {
        get => TerminalSurface.ShortcutMatches;
        set => TerminalSurface.ShortcutMatches = value;
    }
    internal Task PasteToDraftAsync() => TerminalSurface.PasteToDraftAsync();
    internal void UpdateShortcutLabels(Func<string, string> binding)
    {
        Avalonia.Automation.AutomationProperties.SetHelpText(CopyOutputButton, Label("复制选中的输出", "terminal.copy"));
        Avalonia.Automation.AutomationProperties.SetHelpText(FindButton, Label("查找输出", "terminal.find"));
        string Label(string text, string id) => string.IsNullOrEmpty(binding(id)) ? text : text + "（" + binding(id) + "）";
    }
    internal void FindOutput() => OpenFind();
    internal Task CopyOrInterruptAsync()
    {
        if (TerminalInput.IsFocused) { _dock?.SelectedTab?.Interrupt(); return Task.CompletedTask; }
        if (TerminalSurface.HasSelection) return TerminalSurface.CopySelectionAsync();
        _dock?.SelectedTab?.Interrupt(); return Task.CompletedTask;
    }

    private void RestartTab_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TerminalTabViewModel tab }) tab.Restart();
    }

    private async void RenameTab_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TerminalTabViewModel tab }) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var box = new TextBox { Text = tab.Title, MinWidth = 260 };
        var cancel = new Button { Content = "取消", MinWidth = 80 };
        var apply = new Button { Content = "重命名", MinWidth = 96, IsDefault = true };
        var dialog = new Window
        {
            Title = "重命名终端页签", Width = 380, Height = 170, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 14, Children =
                {
                    box,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Children = { cancel, apply }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        apply.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        if (await ShowTerminalDialogAsync(dialog, owner) && !string.IsNullOrWhiteSpace(box.Text))
            tab.Title = box.Text.Trim();
    }

    private void RestartTerminal_Click(object? sender, RoutedEventArgs e)
    {
        _dock?.SelectedTab?.RestartSessionCommand.Execute(null);
        TerminalSurface.FocusForInput();
    }

    private async void CloseTerminal_Click(object? sender, RoutedEventArgs e) => await CloseSelectedAsync();
    private async void CloseTab_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: TerminalTabViewModel tab }) await CloseTabAsync(tab);
    }
    internal Task CloseSelectedAsync() => CloseTabAsync(_dock?.SelectedTab);
    private async Task CloseTabAsync(TerminalTabViewModel? tab)
    {
        if (_confirmingClose || tab is null || _dock is not { } dock || !dock.Tabs.Contains(tab)) return;
        _confirmingClose = true;
        try
        {
            var generation = tab.SessionGeneration;
            if (tab.IsRunning && CurrentSettings.ConfirmClose && !await ConfirmCloseAsync(tab)) return;
            if (!tab.IsDisposed && tab.SessionGeneration == generation) dock.CloseTerminal(tab);
        }
        finally { _confirmingClose = false; }
    }

    private Task<bool> ConfirmCloseAsync(TerminalTabViewModel tab)
    {
        if (ConfirmCloseForTesting is { } test) return test(tab);
        if (TopLevel.GetTopLevel(this) is not Window owner) return Task.FromResult(false);
        var cancel = new Button { Content = "取消", MinWidth = 80 };
        var close = new Button { Content = "结束并关闭", MinWidth = 100 };
        var dialog = new Window { Title = "关闭终端", Width = 400, Height = 190, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(20), Spacing = 16, Children =
            {
                new TextBlock { Text = $"关闭 {tab.Title} 将结束该终端及其运行进程。", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { cancel, close } }
            } } };
        cancel.Click += (_, _) => dialog.Close(false);
        close.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        return ShowTerminalDialogAsync(dialog, owner);
    }

    public TerminalDockView()
    {
        InitializeComponent();
        TerminalInput.AddHandler(InputElement.KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        TerminalInput.TemplateApplied += (_, _) => HookPreedit();
        FindBox.AddHandler(InputElement.KeyDownEvent, OnFindKeyDown, RoutingStrategies.Tunnel);
        // 焦点确立与字符捕获原子同步：字符先到、焦点后到时由输出面在同一个处理里接手，
        // 快速输入不会丢首字符；命令框/查找框自己的文本输入不受影响。
        AddHandler(InputElement.TextInputEvent, OnDockTextInput, RoutingStrategies.Tunnel);
        // 点击停靠页空白处（页签条留白、面板底）同样把键盘焦点交给输出面，
        // 使“点击终端面板后立刻输入”不因焦点停留在别处而丢首字符。
        AddHandler(InputElement.PointerPressedEvent, OnDockPointerPressed, RoutingStrategies.Tunnel);
        TerminalSurface.SelectionChanged += (_, _) => { _dock?.RefreshOutputSelection(); TerminalSurface.InvalidateVisual(); };
        TerminalSurface.FindRequested += (_, _) => OpenFind();
        TerminalSurface.FindDismissRequested += (_, _) => CloseFind();
        TerminalSurface.PasteCompleted += (_, _) => TerminalInput.Focus();
        TerminalSurface.LinkActivated += (_, uri) => _ = OpenLinkAsync(uri);
        TerminalSurface.ConfirmMultilinePaste = () => ConfirmAsync("直接粘贴到终端", "粘贴包含多行，当前程序未启用括号粘贴。换行可能立即执行命令。", "取消", "粘贴并发送");
        _composition.Changed += UpdateCompositionPreview;
        TerminalContextMenu.Opening += OnContextMenuOpening;
        TerminalSurface.PointerPressed += (_, e) => _surfacePointer = e.GetPosition(TerminalSurface);
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); ResizeTerminal(); };
        TerminalSurface.CellMetricsChanged += () => { TerminalInput.FontSize = TerminalSurface.FontSizeDip; CommandBar.Height = Math.Max(36, Math.Ceiling(TerminalSurface.FontSizeDip * 2.1)); ScheduleResize(); };
        TerminalSurface.InputSent += (_, _) => ReturnToBottom();
        TerminalThemeScope.ActualThemeVariantChanged += (_, _) => ApplyTerminalColors();
        ApplyDisplaySettings(CurrentSettings);
        OutputScroller.SizeChanged += (_, _) => ScheduleResize();
        Loaded += (_, _) => { HookPreedit(); ScheduleResize(); };
        DataContextChanged += (_, _) => AttachDock();
        AttachedToVisualTree += (_, _) => AttachDock();
        DetachedFromVisualTree += (_, _) => DetachDock();
        OutputScroller.ScrollChanged += (_, e) =>
        {
            if (e.ViewportDelta != default) ScheduleResize();
            // An extent/viewport change is not a user scroll. Do not turn off following just
            // because new output or a shorter panel temporarily moved the bottom away.
            if (!_restoringScroll && e.OffsetDelta.Y != 0 && e.ViewportDelta == default && e.ExtentDelta == default)
            {
                _followOutput = OutputScroller.Extent.Height - OutputScroller.Viewport.Height - OutputScroller.Offset.Y < 36;
                if (_tab is not null) { _tab.FollowOutput = _followOutput; _tab.ScrollOffsetY = OutputScroller.Offset.Y; }
            }
            TerminalSurface.InvalidateVisual();
        };
    }
    private void AttachDock()
    {
        DetachDock();
        _dock = DataContext as TerminalDockViewModel;
        if (_dock is null) return;
        _dock.PropertyChanged += OnDockChanged;
        ApplyDisplaySettings(_dock.Settings);
        AttachTab();
    }
    private void DetachDock()
    {
        _scrollGeneration++;
        _resizeTimer.Stop();
        if (_tab is not null && !_restoringScroll)
        {
            _tab.ScrollOffsetY = OutputScroller.Offset.Y;
            _tab.FollowOutput = _followOutput;
        }
        if (_dock is not null) _dock.PropertyChanged -= OnDockChanged;
        if (_tab is not null) { _tab.Buffer.Changed -= OnOutputChanged; _tab.PropertyChanged -= OnTabChanged; _tab.BellRequested -= OnBellRequested; }
        _restoringScroll = false;
        _dock = null; _tab = null;
    }
    private void OnDockChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TerminalDockViewModel.SelectedTab)) AttachTab();
        if (e.PropertyName == nameof(TerminalDockViewModel.IsVisible)) ScheduleResize();
    }
    private void AttachTab()
    {
        if (_tab is not null)
        {
            if (!_restoringScroll)
            {
                _tab.ScrollOffsetY = OutputScroller.Offset.Y;
                _tab.FollowOutput = _followOutput;
            }
            _tab.Buffer.Changed -= OnOutputChanged;
            _tab.PropertyChanged -= OnTabChanged;
            _tab.BellRequested -= OnBellRequested;
        }
        _tab = _dock?.SelectedTab;
        if (_tab is not null) { _tab.Buffer.Changed += OnOutputChanged; _tab.PropertyChanged += OnTabChanged; _tab.BellRequested += OnBellRequested; }
        _followOutput = _tab?.FollowOutput ?? true;
        // Find bar and output-selection state are per tab; re-project them after every switch.
        SyncFindState();
        _dock?.RefreshOutputSelection();
        _restoringScroll = true;
        var targetTab = _tab;
        var generation = ++_scrollGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _scrollGeneration || !ReferenceEquals(targetTab, _tab)) return;
            ScheduleResize();
            if (targetTab?.FollowOutput == true) OutputScroller.ScrollToEnd();
            else OutputScroller.Offset = new Vector(0, targetTab?.ScrollOffsetY ?? 0);
            _restoringScroll = false;
        }, DispatcherPriority.Loaded);
    }
    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TerminalTabViewModel.SearchStatus)) return;
        if (_dock?.SelectedTab is not { } tab || !tab.IsSearchOpen) return;
        if (tab.Search.Current is { } match) ScrollToRow(match.Row);
    }
    private void OnBellRequested()
    {
        switch (_tab?.Settings.Bell)
        {
            case "beep": if (OperatingSystem.IsWindows()) Console.Beep(880, 90); break;
            case "none": break;
            default: TerminalSurface.FlashBell(); break; // “visual”
        }
    }

    private void OnOutputChanged()
    {
        var targetTab = _tab;
        var generation = _scrollGeneration;
        if (targetTab?.FollowOutput != true) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == _scrollGeneration && ReferenceEquals(targetTab, _tab) && targetTab.FollowOutput) OutputScroller.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }
    private void ScheduleResize()
    {
        _resizeTimer.Stop();
        if (_dock?.IsVisible == true && IsEffectivelyVisible) _resizeTimer.Start();
    }

    private void ResizeTerminal()
    {
        if (_dock?.IsVisible != true || !IsEffectivelyVisible || TerminalSurface.GridForViewport(OutputScroller.Viewport) is not { } grid) return;
        _dock.SelectedTab?.Resize(grid.Columns, grid.Rows);
    }
    private void HookPreedit()
    {
        if (_preeditHooked) return;
        var presenter = TerminalInput.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (presenter is null) return;
        _preeditHooked = true;
        _imeGuard.OnPreeditChanged(presenter.PreeditText);
        _composition.Update(presenter.PreeditText);
        presenter.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextPresenter.PreeditTextProperty) return;
            var preedit = e.NewValue as string;
            _imeGuard.OnPreeditChanged(preedit);
            _composition.Update(preedit);
        };
    }

    /// <summary>
    /// 终端输入接收端的捕获路径：字符到达时输出面还不是焦点元素（焦点仍在停靠条按钮、
    /// 页签或尚未提交的焦点切换中）时，在同一步里聚焦输出面并写入该字符。
    /// 命令框/查找框的文本输入与输出面自己已聚焦的情况一律放行，避免重复写入或抢占编辑器。
    /// </summary>
    private void OnDockTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Handled || string.IsNullOrEmpty(e.Text)) return;
        if (e.Source is TextBox) return;
        if (TerminalSurface.IsFocused) return;
        if (TerminalSurface.CaptureInput(e.Text)) e.Handled = true;
    }

    /// <summary>
    /// 停靠页空白处的左键点击把键盘焦点交给输出面。命令框、查找框、按钮与页签保留自己的
    /// 焦点语义（编辑器、键盘可达性、页签切换），不在此处抢占。
    /// </summary>
    private void OnDockPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is not Visual source) return;
        if (source is TextBox || source.FindAncestorOfType<TextBox>() is not null) return;
        if (source is Button || source.FindAncestorOfType<Button>() is not null) return;
        if (source is ListBoxItem || source.FindAncestorOfType<ListBoxItem>() is not null) return;
        TerminalSurface.FocusForInput();
    }

    private void UpdateCompositionPreview()
    {
        CompositionPreview.IsVisible = _composition.IsComposing;
        CompositionPreviewText.Text = _composition.IsComposing ? "组合中：" + _composition.PreviewText : string.Empty;
    }

    /// <summary>右键菜单开启时同步各项可用性：无选区不可复制，链接菜单只在链节上出现。</summary>
    internal void SyncContextMenuState()
    {
        ContextCopyItem.IsEnabled = TerminalSurface.HasSelection;
        ContextOpenLinkItem.IsVisible = CurrentSettings.OpenLinks && IsWebLink(_contextLink);
        ContextPasteShellItem.IsEnabled = _dock?.SelectedTab?.IsRunning == true;
    }

    private string? _contextLink;

    /// <summary>记录右键位置上的 OSC 8 链接：菜单打开时按输出面自己的坐标解析。</summary>
    private void OnContextMenuOpening(object? sender, CancelEventArgs e)
    {
        _contextLink = TerminalSurface.LinkAt(_surfacePointer);
        SyncContextMenuState();
    }

    private Point _surfacePointer;

    private void ContextSelectAll_Click(object? sender, RoutedEventArgs e) => TerminalSurface.SelectAll();

    private void ContextOpenLink_Click(object? sender, RoutedEventArgs e)
    {
        if (_contextLink is { Length: > 0 } link) _ = OpenLinkAsync(link);
    }

    internal static bool IsWebLink(string? link) => Uri.TryCreate(link, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && !string.IsNullOrEmpty(uri.Host);

    internal Func<Uri, Task<bool>>? LinkLauncherForTesting { get; set; }

    internal async Task<bool> OpenLinkAsync(string link)
    {
        if (!CurrentSettings.OpenLinks || !IsWebLink(link)) return false;
        var uri = new Uri(link, UriKind.Absolute);
        try
        {
            var opened = LinkLauncherForTesting is { } launch
                ? await launch(uri)
                : TopLevel.GetTopLevel(this)?.Launcher is { } launcher && await launcher.LaunchUriAsync(uri);
            if (opened) LinkActivated?.Invoke(link);
            return opened;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private void ContextCopy_Click(object? sender, RoutedEventArgs e) => _ = TerminalSurface.CopySelectionAsync();

    private void ContextPaste_Click(object? sender, RoutedEventArgs e) => _ = TerminalSurface.PasteToDraftAsync();

    private async void ContextPasteShell_Click(object? sender, RoutedEventArgs e)
    {
        if (await TerminalSurface.PasteToShellAsync()) TerminalSurface.FocusForInput();
    }

    private async Task<bool> ShowTerminalDialogAsync(Window dialog, Window owner)
    {
        void ApplyTheme(object? sender, EventArgs args) => dialog.RequestedThemeVariant = TerminalThemeScope.ActualThemeVariant;
        dialog.Opened += ApplyTheme;
        try { return await Fufucode.App.Features.Extensions.HostDialogs.ShowAsync<bool>(dialog, owner); }
        finally { dialog.Opened -= ApplyTheme; }
    }

    private Task<bool> ConfirmAsync(string title, string message, string cancelText, string acceptText)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return Task.FromResult(false);
        var cancel = new Button { Content = cancelText, MinWidth = 80 };
        var accept = new Button { Content = acceptText, MinWidth = 110 };
        var dialog = new Window
        {
            Title = title, Width = 420, Height = 190, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16, Children =
                {
                    new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Children = { cancel, accept }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        accept.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        return ShowTerminalDialogAsync(dialog, owner);
    }

    /// <summary>清屏是纯本地操作：清空屏幕与滚动缓冲并把光标归位，不向 shell 写入任何字节。</summary>
    private void ContextClear_Click(object? sender, RoutedEventArgs e)
    {
        _dock?.SelectedTab?.Buffer.Append(TerminalControlSequences.ClearScreen);
        TerminalSurface.FocusForInput();
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!_imeGuard.ShouldSwallowEnter()) _dock?.SelectedTab?.SendInput();
        }
        else if ((ShortcutMatches?.Invoke("terminal.copy-or-interrupt", e) ??
            (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)) && string.IsNullOrEmpty(TerminalInput.SelectedText))
        {
            _dock?.SelectedTab?.Interrupt(); e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down && _dock?.SelectedTab is { } tab)
        {
            HandleHistoryKey(e, tab);
        }
    }
    private void HandleHistoryKey(KeyEventArgs e, TerminalTabViewModel tab)
    {
        // Only the command draft browses local history; the surface still forwards arrows to the shell.
        // Multi-line drafts keep caret movement unless the caret already sits on the first/last line.
        var text = tab.InputText ?? string.Empty;
        var caret = Math.Clamp(TerminalInput.CaretIndex, 0, text.Length);
        var onFirstLine = text.AsSpan(0, caret).IndexOf('\n') < 0;
        var onLastLine = text.AsSpan(caret).IndexOf('\n') < 0;
        var handled = e.Key == Key.Up ? onFirstLine && tab.HistoryPrevious() : onLastLine && tab.HistoryNext();
        if (!handled) return;
        TerminalInput.CaretIndex = TerminalInput.Text?.Length ?? 0;
        e.Handled = true;
    }

    private void CopyOutput_Click(object? sender, RoutedEventArgs e) => _ = TerminalSurface.CopySelectionAsync();
    internal Task CopySelectionAsync() => TerminalSurface.CopySelectionAsync();

    private void ToggleFind_Click(object? sender, RoutedEventArgs e)
    {
        if (_dock?.SelectedTab is not { } tab) return;
        if (tab.IsSearchOpen) CloseFind(); else OpenFind();
    }

    private void OpenFind()
    {
        if (_dock?.SelectedTab is not { } tab) return;
        tab.IsSearchOpen = true;
        SyncFindState();
        if (tab.SearchQuery.Length > 0) { tab.RunSearch(); if (tab.Search.Current is { } match) ScrollToRow(match.Row); }
        Dispatcher.UIThread.Post(() => { if (tab.IsSearchOpen) { FindBox.Focus(); FindBox.SelectAll(); } }, DispatcherPriority.Loaded);
    }

    private void CloseFind()
    {
        if (_dock?.SelectedTab is { } tab)
        {
            tab.IsSearchOpen = false;
            tab.Search.Clear();
            tab.SearchStatus = string.Empty;
        }
        SyncFindState();
        TerminalSurface.InvalidateVisual();
        TerminalSurface.Focus();
    }

    private void SyncFindState()
    {
        var tab = _dock?.SelectedTab;
        var open = tab?.IsSearchOpen == true;
        TerminalSurface.FindActive = open;
        FindButton.Classes.Set("active", open);
        FindCaseButton.Classes.Set("active", tab?.SearchMatchCase == true);
    }

    private void CloseFind_Click(object? sender, RoutedEventArgs e) => CloseFind();

    private void ToggleFindCase_Click(object? sender, RoutedEventArgs e)
    {
        if (_dock?.SelectedTab is not { } tab) return;
        tab.SearchMatchCase = !tab.SearchMatchCase;
        SyncFindState();
        if (tab.Search.Current is { } match) ScrollToRow(match.Row);
        TerminalSurface.InvalidateVisual();
    }

    private void FindPrevious_Click(object? sender, RoutedEventArgs e) => FindStep(-1);
    private void FindNext_Click(object? sender, RoutedEventArgs e) => FindStep(1);

    private void FindStep(int direction)
    {
        if (_dock?.SelectedTab is not { } tab || !tab.IsSearchOpen) return;
        var match = tab.MoveSearch(direction);
        if (match is { } hit) ScrollToRow(hit.Row);
        TerminalSurface.InvalidateVisual();
    }

    private void OnFindKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; CloseFind(); return; }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        FindStep(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
    }

    private void ReturnToBottom_Click(object? sender, RoutedEventArgs e) => ReturnToBottom();

    internal void ReturnToBottom()
    {
        var tab = _dock?.SelectedTab ?? _tab;
        if (tab is not null) tab.FollowOutput = true;
        _followOutput = true;
        OutputScroller.ScrollToEnd();
        if (tab is not null) tab.ScrollOffsetY = OutputScroller.Offset.Y;
        TerminalSurface.InvalidateVisual();
    }

    /// <summary>Scroll a fixed-cell row into view; programmatic scrolling never re-enables follow output.</summary>
    internal void ScrollToRow(int row)
    {
        var centered = TerminalScreenControl.OriginY + row * TerminalSurface.CellHeight - Math.Max(0, (OutputScroller.Viewport.Height - TerminalSurface.CellHeight) / 2);
        var max = Math.Max(0, OutputScroller.Extent.Height - OutputScroller.Viewport.Height);
        OutputScroller.Offset = new Vector(0, Math.Clamp(centered, 0, max));
        if (_tab is not null) _tab.ScrollOffsetY = OutputScroller.Offset.Y;
        TerminalSurface.InvalidateVisual();
    }
}
