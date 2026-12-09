using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.Platform;
using Fufucode.App.Infrastructure;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

/// <summary>工作台定制的落地：主题与字体、Fluent 配色覆盖、顶栏/状态栏动作面与计时。</summary>
internal sealed class CustomizationModule(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    private Styles? _customStyles;
    private readonly Dictionary<string, object?> _fluentColorOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TextBlock>> _statusLabels = new(StringComparer.Ordinal);
    internal DispatcherTimer StatusTimer { get; } = new() { Interval = TimeSpan.FromSeconds(1) };
    internal DateTimeOffset TurnStarted { get; set; }
    // AttachCustomization 挂的会话事件处理器：持引用以便换会话/关闭时解除。
    private Abstractions.IChatSession? _customizationSession;
    private EventHandler<Abstractions.SessionEvent>? _customizationSessionHandler;

    internal void InitializeCustomization()
    {
        var root = Program.SelfTestMode ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata") : _shell.Options.CreateAppDataLayout().Root;
        _shell.Customization = new(new WorkbenchAppearanceStore(root));
        _shell.Customization.LayoutSnapshot = () => _shell.DockLayout;
        _shell.Customization.PageCatalog = () => _shell.ModePages
            .Select(page => new WorkbenchPageChoice(page.Id, page.Title)).ToArray();
        _shell.Customization.FeatureStatus = FeatureStatusFor;
        _shell.RegisterWorkbenchActions();
        _shell.Customization.SetActions(_shell.Actions.Actions);
        _shell.Customization.Applied += ApplyCustomization;
        _shell.Actions.Changed += RefreshStatusLabels;
        StatusTimer.Tick += (_, _) => RefreshStatusLabels();
        StatusTimer.Tick += _shell.CheckSchedules;
        StatusTimer.Start();
        _shell.Window.ActualThemeVariantChanged += (_, _) => { if (!_shell.IsClosed) ApplyCustomization(_shell.Customization.Current); };
        _shell.Window.Closed += (_, _) => StatusTimer.Stop();
        if (Application.Current?.PlatformSettings is { } platform)
        {
            platform.ColorValuesChanged += SystemColorsChanged;
            _shell.Window.Closed += (_, _) => platform.ColorValuesChanged -= SystemColorsChanged;
        }
        _shell.Window.SizeChanged += (_, _) =>
        {
            var width = _shell.Window.Bounds.Width > 0 ? _shell.Window.Bounds.Width : _shell.Window.Width;
            if (_shell.CustomTopLeft.Parent is Control left) left.Width = Math.Min(540, width * .38);
            // 右侧动作列按内容自适应，不再钉死宽度：固定宽度会在“…”和窗口三大键之间留出一条缝。
            if (_shell.CustomTopRight.Parent is Control right)
            {
                right.Width = double.NaN;
                right.MaxWidth = Math.Min(420, width * .34);
            }
            if (_shell.Customization is not null) BuildActionSurfaces(_shell.Customization.Current);
        };
        ApplyCustomization(_shell.Customization.Current);
    }
    private void SystemColorsChanged(object? sender, PlatformColorValues colors) => Dispatcher.UIThread.Post(() => { if (!_shell.IsClosed) ApplyCustomization(_shell.Customization.Current); });
    internal void AttachCustomization(MainViewModel vm)
    {
        if (_shell.Customization is null) return;
        vm.Settings.Customization = _shell.Customization;
        _shell.Customization.AttachProject(_shell.Host?.ProjectPath ?? (_shell.Options.Mode == Integration.AppSessionMode.Mock ? null : _shell.Options.ProjectPath));
        TurnStarted = DateTimeOffset.UtcNow;
        // 先解绑上一份：会话切换后旧 VM/旧会话的回合事件不得再驱动状态标签。
        DetachCustomizationSession();
        _customizationSession = vm.Session;
        _customizationSessionHandler = (_, e) =>
        {
            if (e is Abstractions.SessionEvent.MessageStarted { Role: Abstractions.MessageRole.User }) TurnStarted = DateTimeOffset.UtcNow;
            if (e is Abstractions.SessionEvent.TurnSettled)
            {
                Dispatcher.UIThread.Post(() => _shell.OnCustomizedTurnSettled(vm));
                Dispatcher.UIThread.Post(() => _ = _shell.NameSessionAfterFirstTurnAsync(vm));
            }
            Dispatcher.UIThread.Post(RefreshStatusLabels);
        };
        _customizationSession.Event += _customizationSessionHandler;
        _shell.ChatPage.AttachWorkbenchActions(_shell.Actions);
        _shell.RecordNavigation();
        ApplyCustomization(_shell.Customization.Current);
    }

    /// <summary>解除 <see cref="AttachCustomization"/> 挂的会话事件处理器（重复调用安全）。</summary>
    internal void DetachCustomizationSession()
    {
        if (_customizationSession is not null && _customizationSessionHandler is not null)
        {
            _customizationSession.Event -= _customizationSessionHandler;
        }

        _customizationSession = null;
        _customizationSessionHandler = null;
    }
    /// <summary>上一次完整应用的配置签名；同一配置重复调用时直接跳过整套样式重建。</summary>
    private string? _appliedCustomization;

    internal void ApplyCustomization(WorkbenchAppearance settings)
    {
        if (_shell.IsClosed) return;
        // 启动期会先由 InitializeCustomization 应用一次、再由 AttachCustomization 应用一次；
        // 样式重建会触发整棵可视化树重新求值（实测约 0.6~0.9 秒），视觉配置相同就不应重复。
        // 布局单独判断：项目布局由 _shell.AttachWorkspaceContext 先行恢复，不应为了布局重放整套样式。
        var signature = (settings with { Layout = null }).Serialize() + "|" + _shell.Window.ActualThemeVariant;
        if (signature == _appliedCustomization)
        {
            if (settings.Layout is not null && settings.Layout.Serialize() != _shell.DockLayout.Serialize())
            {
                _shell.DockLayout = WorkbenchLayoutState.Restore(settings.Layout.Serialize(), _shell.WorkbenchPages.KnownPageIds);
                _shell.RenderDockPages();
            }
            return;
        }
        _appliedCustomization = signature;
        AppTypography.Apply(_shell.Window, settings);
        RestoreFluentColorOverrides();
        if (settings.Layout is not null && settings.Layout.Serialize() != _shell.DockLayout.Serialize())
        {
            _shell.DockLayout = WorkbenchLayoutState.Restore(settings.Layout.Serialize(), _shell.WorkbenchPages.KnownPageIds);
            _shell.RenderDockPages();
            Fufucode.Core.Diagnostics.StartupProbe.Mark("custom.dock-render", "dock pages rendered from saved layout");
        }
        _shell.Window.RequestedThemeVariant = SettingsPageViewModel.ThemeVariantFor(settings.Theme);
        // Popup（ToolTip/Flyout）是独立顶层，不继承窗口主题；同步到应用级，
        // 否则深色窗口里的系统提示会按浅色主题渲染成白底黑字。
        if (Avalonia.Application.Current is { } application)
            application.RequestedThemeVariant = _shell.Window.RequestedThemeVariant;
        SyncStartupTheme(settings.Theme);
        _shell.Window.TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.None];
        var accent = settings.EffectiveAccent;
        var palette = new ColorPaletteResources { Accent = accent };
        foreach (var key in new[] { "SystemAccentColor", "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3", "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3" })
            if (palette.TryGetResource(key, _shell.Window.ActualThemeVariant, out var color)) _shell.Window.Resources[key] = color;
        Color AccentColor(string key) => _shell.Window.Resources[key] is Color color ? color : accent;
        var darkTheme = _shell.Window.ActualThemeVariant == ThemeVariant.Dark;
        // 交互线和主色填充使用原始主题色，深色模式也不混白变成另一种颜色。
        var fill = accent;
        var textFill = AccentColor(darkTheme ? "SystemAccentColorLight3" : "SystemAccentColorDark2");
        // 深色主题下强调色文字（链接、选中项）实际观感偏暗；向白色提亮一档，保持可读性。
        if (darkTheme) textFill = Blend(textFill, Colors.White, 0.18);
        var contrast = (fill.R * .2126 + fill.G * .7152 + fill.B * .0722) > 155 ? Colors.Black : Colors.White;

        static Color Blend(Color from, Color to, double amount) => Color.FromArgb(255,
            (byte)(from.R + (to.R - from.R) * amount),
            (byte)(from.G + (to.G - from.G) * amount),
            (byte)(from.B + (to.B - from.B) * amount));
        foreach (var key in new[] { "AccentFillColorDefaultBrush", "SystemControlBackgroundAccentBrush", "SystemControlForegroundAccentBrush", "SystemControlHighlightAccentBrush", "SystemControlHighlightAltAccentBrush", "SystemControlRevealFocusVisualBrush", "TextControlBorderBrushFocused", "TabItemHeaderSelectedPipeFill", "AccentButtonBackground" })
            _shell.Window.Resources[key] = new SolidColorBrush(fill);
        _shell.Window.Resources["AccentTextFillColorPrimaryBrush"] = new SolidColorBrush(textFill);
        _shell.Window.Resources["AccentFillColorSecondaryBrush"] = new SolidColorBrush(AccentColor(darkTheme ? "SystemAccentColorLight1" : "SystemAccentColorDark1"));
        _shell.Window.Resources["AccentFillColorTertiaryBrush"] = new SolidColorBrush(darkTheme ? accent : AccentColor("SystemAccentColorDark2"));
        _shell.Window.Resources["AccentButtonForeground"] = new SolidColorBrush(contrast);
        _shell.Window.Resources["AppUserBubble"] = new SolidColorBrush(fill, darkTheme ? .42 : .26);
        _shell.Window.Resources["SystemAccentColor"] = accent;
        _shell.Window.Resources["AppAccent"] = new SolidColorBrush(fill);
        _shell.Window.Resources["AppAccentText"] = new SolidColorBrush(textFill);
        _shell.Window.Resources["AppAccentForeground"] = new SolidColorBrush(contrast);
        _shell.Window.Resources["AppAccentSubtle"] = new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B));
        // 变更 diff 的新增色跟随主题强调色：行内文字用强调色本身，整行色块用同色低透明度叠加。
        _shell.Window.Resources["AppDiffAddedForeground"] = new SolidColorBrush(fill);
        _shell.Window.Resources["AppDiffAddedBackground"] = new SolidColorBrush(Color.FromArgb(0x22, accent.R, accent.G, accent.B));
        _shell.Window.Resources["AppDiffAddedStrong"] = new SolidColorBrush(Color.FromArgb(0x4A, accent.R, accent.G, accent.B));
        // 卡片描边用强调色线：比中性描边更容易区分卡与卡，又不抢正文。
        _shell.Window.Resources["AppAccentBorder"] = new SolidColorBrush(Color.FromArgb(170, accent.R, accent.G, accent.B));
        _shell.Window.Resources["UiUserName"] = settings.UserName; _shell.Window.Resources["UiAssistantName"] = settings.AssistantName;
        _shell.Window.Resources["UiShowUserNames"] = settings.ShowUserNames; _shell.Window.Resources["UiShowAssistantNames"] = settings.ShowAssistantNames;
        _shell.Window.Resources["UiShowAvatars"] = settings.ShowAvatars; _shell.Window.Resources["UiShowMessageTimes"] = settings.ShowMessageTimes;
        _shell.Window.Resources["UiShowChangeSummary"] = settings.ShowChangeSummary; _shell.Window.Resources["UiShowArtifactSummary"] = settings.ShowArtifactSummary;
        if (_customStyles is not null) _shell.Window.Styles.Remove(_customStyles);
        _customStyles = new Styles();
        Add(s => s.OfType<TextBlock>().Class("body"), TextBlock.FontSizeProperty, settings.FontSize);
        Add(s => s.OfType<SelectableTextBlock>().Class("body"), TextBlock.FontSizeProperty, settings.FontSize);
        Add(s => s.OfType<Button>(), TemplatedControl.CornerRadiusProperty, new CornerRadius(settings.Corner));
        foreach (var buttonClass in new[] { "iconButton", "subtle", "accent", "dockTab" })
            Add(s => s.OfType<Button>().Class(buttonClass), TemplatedControl.CornerRadiusProperty, new CornerRadius(settings.Corner));
        // Fluent 页签的选中态是左上直角描边，圆角会把描边拐成弧线；只对这一类按钮压回直角。
        Add(s => s.OfType<Button>().Class("fluentDockTab"), TemplatedControl.CornerRadiusProperty, new CornerRadius(0));
        Add(s => s.OfType<TextBox>(), TemplatedControl.CornerRadiusProperty, new CornerRadius(settings.Corner));
        Add(s => s.OfType<ComboBox>(), TemplatedControl.CornerRadiusProperty, new CornerRadius(settings.Corner));
        Add(s => s.OfType<Border>().Class("userBubble"), Border.CornerRadiusProperty, new CornerRadius(settings.Corner));
        Add(s => s.OfType<Button>().Class("dockTab"), TemplatedControl.MinHeightProperty, settings.RowHeight - 2);
        Add(s => s.OfType<Button>().Class("dockTab"), TemplatedControl.HeightProperty, settings.RowHeight - 2);
        Add(s => s.OfType<ListBoxItem>(), TemplatedControl.MinHeightProperty, settings.RowHeight);
        _shell.Window.Styles.Add(_customStyles);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("custom.styles", "custom styles rebuilt");
        _shell.Window.Classes.Set("fluentWorkbench", true);
        ApplyFluentColorOverrides(settings);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("custom.skin", "window skin applied");
        _shell.CustomStatusBar.IsVisible = settings.ShowStatusBar;
        _shell.ChromeRoot.RowDefinitions[2].Height = new GridLength(settings.ShowStatusBar ? 26 : 0);
        _shell.ChatPage.ApplyAppearance(settings);
        foreach (var dock in _shell.Docks()) dock.ApplyAppearance(settings);
        _shell.FloatingDock.RenderFloatingWindows();
        var identity = settings.UseNamesInPrompt && (settings.UserName != "你" || settings.AssistantName != "Fufucode")
            ? $"用户希望称呼为 {settings.UserName}。助手显示名称为 {settings.AssistantName}。" : "";
        if (_shell.ViewModel is not null) _shell.ViewModel.Input.IdentityContext = identity;
        if (_shell.SideChat.HasPage && _shell.SideChat.Page.DataContext is MainViewModel side) { side.Input.IdentityContext = identity; _shell.SideChat.Page.ApplyAppearance(settings); }
        Fufucode.Core.Diagnostics.StartupProbe.Mark("custom.docks", "dock appearances applied");
        BuildActionSurfaces(settings);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("custom.actions", "action surfaces rebuilt");
        _shell.ApplyWorkspaceLayout();
        Fufucode.Core.Diagnostics.StartupProbe.Mark("custom.layout", "workspace layout applied");

        void Add(Func<Selector?, Selector> selector, AvaloniaProperty property, object value)
        { var style = new Style(selector); style.Setters.Add(new Setter(property, value)); _customStyles.Add(style); }
    }
    internal void BuildActionSurfaces(WorkbenchAppearance settings)
    {
        _shell.CustomTopLeft.Children.Clear(); _shell.CustomTopRight.Children.Clear(); _shell.CustomStatusLeft.Children.Clear(); _shell.CustomStatusRight.Children.Clear(); _shell.CustomTopCenter.Children.Clear();
        _statusLabels.Clear();
        var menus = new Dictionary<UiActionPosition, MenuFlyout>
        { [UiActionPosition.MenuLeft] = new Views.AnimatedMenuFlyout(), [UiActionPosition.MenuRight] = new Views.AnimatedMenuFlyout(), [UiActionPosition.HeaderMenu] = new() };
        // 菜单二级分组：父项（如"复制"）在列表里出现一次，组内动作挂到它的子菜单。
        var subMenus = new Dictionary<string, MenuItem>(StringComparer.Ordinal);
        foreach (var action in _shell.Actions.Actions
            .OrderBy(a => settings.Actions.GetValueOrDefault(a.Id, WorkbenchActionDefaults.Placement(a.Id)).Order)
            .ThenBy(action => WorkbenchActionDefaults.SubMenuOrder(action.Id)))
        {
            var placement = settings.Actions.GetValueOrDefault(action.Id, WorkbenchActionDefaults.Placement(action.Id));
            // 旧配置把“新建窗口”默认放在右侧帮助菜单；迁到用户要求的左辅助入口。
            if (action.Id == "window.new" && placement.Position == UiActionPosition.MenuRight)
                placement = placement with { Position = UiActionPosition.MenuLeft };
            if (action.Id == "notifications" && placement.Position == UiActionPosition.TopRight)
                placement = placement with { Position = UiActionPosition.MenuRight };
            if (placement.Position == UiActionPosition.Hidden) continue;
            // Hide missing capabilities, but keep an executing action mounted while its command is disabled.
            if (action.HideWhenUnavailable && action.DisabledReason?.Invoke() is not null) continue;
            // 会话岛专用位置：磁贴由 SessionIsland 统一渲染，不进顶栏/菜单。
            if (placement.Position == UiActionPosition.SessionIsland) continue;
            var effective = placement.Position;
            if (menus.TryGetValue(effective, out var menu))
            {
                var actionTitle = action.Id == "session.new" ? _shell.WorkMode == AppPage.Graph ? "新建图" : "新聊天" : action.Title;
                var item = new MenuItem { Header = actionTitle, Command = _shell.Actions.GetCommand(action.Id) };
                item.Icon = Views.WorkbenchUi.IconButton(WorkbenchActionDefaults.Icon(action.Id), action.Title).Content;
                // 菜单项本身已显示标题；说明与标题相同（绝大多数动作）时不挂悬浮提示，否则只是把同一句话再弹一遍。
                if (!string.IsNullOrWhiteSpace(action.Description) &&
                    !string.Equals(action.Description, action.Title, StringComparison.Ordinal))
                    Avalonia.Automation.AutomationProperties.SetHelpText(item, action.Description);
                var group = WorkbenchActionDefaults.SubMenu(action.Id);
                if (group is null) { menu.Items.Add(item); continue; }
                var key = effective + "/" + group;
                if (!subMenus.TryGetValue(key, out var parent))
                {
                    parent = new Views.AnimatedSubmenuItem { Header = group };
                    parent.Icon = Views.WorkbenchUi.IconButton(
                        group switch
                        {
                            "工作区页面" => "AppsList",
                            "复制" => "Copy",
                            "导出" => "ArrowDownload",
                            "分叉" => "Branch",
                            "项目" => "Folder",
                            "会话" => "Chat",
                            "编辑" => "Edit",
                            "视图与布局" => "WindowNew",
                            "语音朗读" => "Speaker",
                            "诊断与系统" => "Wrench",
                            "帮助与全局" => "Info",
                            _ => "Folder"
                        }, group).Content;
                    subMenus.Add(key, parent);
                    menu.Items.Add(parent);
                }
                // 组内第一项（默认项）同时挂到父项上，双击父项等同执行它。
                if (WorkbenchActionDefaults.SubMenuOrder(action.Id) == 0 && parent.Command is null)
                    parent.Command = _shell.Actions.GetCommand(action.Id);
                parent.Items.Add(item);
                continue;
            }
            var panel = effective switch
            { UiActionPosition.TopLeft => _shell.CustomTopLeft, UiActionPosition.TopRight => _shell.CustomTopRight,
              UiActionPosition.TopCenter => _shell.CustomTopCenter,
              UiActionPosition.StatusLeft => _shell.CustomStatusLeft, _ => _shell.CustomStatusRight };
            if (action.Id.StartsWith("status.", StringComparison.Ordinal))
            {
                var label = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
                label.Classes.Add("meta");
                if (!_statusLabels.TryGetValue(action.Id, out var labels)) _statusLabels.Add(action.Id, labels = new());
                labels.Add(label);
                Avalonia.Automation.AutomationProperties.SetHelpText(label, action.Id switch
                {
                    "status.connection" => "当前会话与后端的连接状态",
                    "status.activity" => "当前会话的执行状态",
                    "status.tokens" => "当前会话累计使用的 Token",
                    "status.duration" => "从本轮开始计时的时长",
                    "status.project" => "当前会话所属的项目",
                    _ => null,
                });
                panel.Children.Add(label);
            }
            else
            {
                var title = action.Id == "session.new" ? _shell.WorkMode == AppPage.Graph ? "新建图" : "新聊天" : action.Title;
                var showToolTip = action.Id is not ("navigate.back" or "navigate.forward" or "session.new" or "settings");
                var button = Views.WorkbenchUi.IconButton(WorkbenchActionDefaults.Icon(action.Id), title, 46, showToolTip);
                button.Height = 32; button.MinHeight = 32; button.Classes.Add("captionSlot");
                button.Classes.Add("toolButton");
                button.Command = _shell.Actions.GetCommand(action.Id);
                Avalonia.Automation.AutomationProperties.SetAutomationId(button, "action-" + action.Id);
                button.Tag = action.Id;
                panel.Children.Add(button);
            }
        }
        // 顶栏中间放不下时溢出到左辅助菜单，保证功能始终可达。
        // 中间区可用宽度按窗口宽度估算：留出左侧动作、右侧动作与窗口按钮的余量。
        {
            var windowWidth = _shell.Window.Bounds.Width > 0 ? _shell.Window.Bounds.Width : _shell.Window.Width;
            var centerCapacity = Math.Max(1, (int)(Math.Min(520, windowWidth * .35) / 49));
            var centerButtons = _shell.CustomTopCenter.Children.OfType<Button>().ToArray();
            foreach (var button in centerButtons.Skip(centerCapacity).Reverse())
            {
                _shell.CustomTopCenter.Children.Remove(button);
                var item = new MenuItem { Header = Avalonia.Automation.AutomationProperties.GetName(button), Command = button.Command,
                    Icon = Views.WorkbenchUi.IconButton(WorkbenchActionDefaults.Icon((string)button.Tag!), "").Content };
                Avalonia.Automation.AutomationProperties.SetAutomationId(item, "action-" + button.Tag);
                menus[UiActionPosition.MenuLeft].Items.Insert(0, item);
            }
        }
        foreach (var (position, panel) in new[] { (UiActionPosition.MenuLeft, _shell.CustomTopLeft), (UiActionPosition.MenuRight, _shell.CustomTopRight) })
        {
            var width = _shell.Window.Bounds.Width > 0 ? _shell.Window.Bounds.Width : _shell.Window.Width;
            var available = position == UiActionPosition.MenuLeft ? Math.Min(540, width * .38) : Math.Min(420, width * .34);
            var capacity = Math.Max(1, (int)((available - 16) / 49) - 1);
            var buttons = panel.Children.OfType<Button>().ToArray();
            var visible = buttons.OrderByDescending(b => (b.Tag as string) switch
            {
                "workspace.mode" => 2,
                "settings" or "navigate.back" => 1,
                _ => 0,
            }).Take(capacity).ToHashSet();
            foreach (var button in buttons.Where(b => !visible.Contains(b)))
            {
                button.IsVisible = false;
                var item = new MenuItem { Header = Avalonia.Automation.AutomationProperties.GetName(button), Command = button.Command,
                    Icon = Views.WorkbenchUi.IconButton(WorkbenchActionDefaults.Icon((string)button.Tag!), "").Content };
                Avalonia.Automation.AutomationProperties.SetAutomationId(item, "action-" + button.Tag);
                menus[position].Items.Insert(0, item);
            }
            if (menus[position].Items.Count == 0) continue;
            // 左辅助用向下箭头（展开），右辅助用省略号（更多）
            var more = Views.WorkbenchUi.IconButton(position == UiActionPosition.MenuLeft ? "ChevronDown" : "More",
                position == UiActionPosition.MenuLeft ? "左辅助功能" : "右辅助功能", 46);
            more.Height = 32; more.MinHeight = 32; more.Classes.Add("captionSlot");
            more.Flyout = menus[position]; panel.Children.Add(more);
        }
        _shell.ChatPage.SetHeaderMenu(menus[UiActionPosition.HeaderMenu]);
        _shell.BuildSessionIsland();
        RefreshStatusLabels();
    }
    private void RefreshStatusLabels()
    {
        foreach (var pair in _statusLabels)
            foreach (var label in pair.Value) label.Text = StatusText(pair.Key);
        _shell.RefreshIsland();
    }
    /// <summary>
    /// 设置页“功能入口”分类的真实运行状态。只报告宿主当前事实：
    /// 插件是否提供页/控制器、内建页是否存在，不用占位成功文案。
    /// </summary>
    private static readonly string[] FluentDeepKeys =
    [
        "AppWindowBackground", "AppMicaPageBackground", "AppContentBackground", "AppSidebarBackground",
        "AppMicaSidebarBackground", "AppDockBackground",
        "SolidBackgroundFillColorBaseBrush", "SolidBackgroundFillColorSecondaryBrush",
    ];

    private static readonly string[] FluentBarKeys =
    [
        "AppTitleBarBackground", "AppSettingsNavBackground",
        "AppSurfaceBackground", "AppCardBackground", "AppToolCardBackground", "AppDialogBackground",
        "AppDialogFooterBackground", "AppChromeBackground", "AppDockHeaderBackground",
        "AppCodeBackground", "MenuSurfaceBrush", "LayerFillColorDefaultBrush", "LayerFillColorAltBrush",
        "SolidBackgroundFillColorTertiaryBrush", "SolidBackgroundFillColorQuaternaryBrush",
        "CardBackgroundFillColorDefaultBrush", "ControlFillColorDefaultBrush", "ControlFillColorInputActiveBrush",
        "MenuFlyoutPresenterBackground", "ComboBoxDropDownBackground",
    ];

    private static readonly string[] FluentHighlightKeys =
    [
        "AppHover", "AppPressed", "AppListHover", "AppListSelected", "AppTabSelectedBackground", "AppSkeletonBone",
        "AppSubtleBackground", "AppInnerWell", "CardBackgroundFillColorSecondaryBrush",
        "SubtleFillColorSecondaryBrush", "SubtleFillColorTertiaryBrush",
        "ListBoxItemBackgroundSelected", "ListBoxItemBackgroundSelectedPointerOver",
        "ListBoxItemBackgroundSelectedPressed",
        "ComboBoxItemBackgroundSelected", "ComboBoxItemBackgroundSelectedPointerOver",
        "ComboBoxItemBackgroundSelectedPressed", "ComboBoxItemBackgroundPointerOver",
        "ComboBoxItemBackgroundPressed", "ComboBoxBackgroundPointerOver", "ComboBoxBackgroundPressed",
        "ListBoxItemBackgroundPointerOver", "ListBoxItemBackgroundPressed",
        "ComboBoxBackground", "TextControlBackground", "TextControlBackgroundPointerOver",
        "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
        "ControlFillColorSecondaryBrush",
        "ControlFillColorTertiaryBrush", "ControlFillColorDisabledBrush",
    ];

    private void RestoreFluentColorOverrides()
    {
        foreach (var (key, original) in _fluentColorOverrides)
        {
            if (original is null) _shell.Window.Resources.Remove(key);
            else _shell.Window.Resources[key] = original;
        }
        _fluentColorOverrides.Clear();
    }

    /// <summary>
    /// 外观主题同时写回启动设置（settings.json）：下次启动在窗口出现前就用同一主题，
    /// 标题栏按钮与设置页“主题”不会各切各的。写失败（只读/更新版本保护）不阻止换主题。
    /// </summary>
    private static void SyncStartupTheme(string theme)
    {
        try
        {
            var store = App.SettingsStore;
            // 设置这次没读起来时不写：避免把默认值当用户配置落盘。
            if (store.LastLoadError is not null) return;
            if (store.Current.Theme != theme) store.Update(current => current with { Theme = theme });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException)
        {
        }
    }

    /// <summary>
    /// Fluent 暗色的三档底色与模型输出强调色。只覆盖语义底色键；
    /// 图标、diff 红绿、代码高亮、终端与状态色保持各自语义，不纳入三档底色。
    /// </summary>
    private void ApplyFluentColorOverrides(WorkbenchAppearance settings)
    {
        void Set(string key, object brush)
        {
            if (!_fluentColorOverrides.ContainsKey(key))
                _fluentColorOverrides[key] = _shell.Window.Resources.TryGetResource(key, _shell.Window.ActualThemeVariant, out var original) ? original : null;
            _shell.Window.Resources[key] = brush;
        }

        var emphasis = settings.Emphasis == "#E8B86A" && _shell.Window.ActualThemeVariant == ThemeVariant.Light
            ? Color.Parse("#8A570F") : Color.Parse(settings.Emphasis);
        Set("AppEmphasis", new SolidColorBrush(emphasis));
        Set("SecondaryCardBackgroundColor", _shell.Window.ActualThemeVariant == ThemeVariant.Dark
            ? Color.Parse(settings.BaseBackground) : Color.Parse("#F3F3F3"));
        if (_shell.Window.ActualThemeVariant != ThemeVariant.Dark) return;

        var deep = new SolidColorBrush(Color.Parse(settings.BaseBackground));
        var barColor = Color.Parse(settings.BaseBar);
        // 高亮档必须比一般栏亮一档才看得见（两档备选值有重叠，用户可能选到同色）。
        var highlightColor = ThemeTiers.EnsureVisibleHighlight(barColor, Color.Parse(settings.BaseHighlight));
        var bar = new SolidColorBrush(barColor);
        var highlight = new SolidColorBrush(highlightColor);
        Set("AppBaseDeep", deep);
        Set("AppInlineCodeBackground", deep);
        Set("AppBaseBar", bar);
        Set("AppBaseHighlight", highlight);
        foreach (var key in FluentDeepKeys) Set(key, deep);
        foreach (var key in FluentBarKeys) Set(key, bar);
        foreach (var key in FluentHighlightKeys) Set(key, highlight);
    }

    private WorkbenchFeatureStatus FeatureStatusFor(string id) => id switch
    {
        "terminal" => _shell.TerminalPage is null
            ? new("未启用", "交互终端由 workspace.terminal 扩展提供；安装并启用后可在底部停靠区使用。", "marketplace", null, "前往扩展")
            : new("已启用", "终端扩展已就绪，可在底部停靠区打开项目终端。", null, "terminal", "打开终端"),
        "files" => new("内建", "文件与变更页由工作台内建提供，可在右栏打开并预览。", null, "files", "打开文件与变更"),
        "automation" => !_shell.GraphEnabled
            ? new("已停用", "自动开发已内建，Graph 模式已停用。", "automation", null, "打开自动开发设置")
            : _shell.ActiveGraphWorkspace is null
                ? new("内建", "打开项目后可使用 Graph 项目地图。")
                : new("已启用", "自动开发已内建，Graph 项目地图已就绪。", null, "graph", "打开 Graph"),
        _ => new("未知", "宿主尚未提供该功能的运行状态。"),
    };

    internal string StatusText(string id) => id switch
    {
        "status.connection" => _shell.ViewModel?.StatusBar.ConnectionText ?? "未连接",
        "status.shell" => _shell.TerminalPage is null ? "Shell 扩展未启用" : _shell.TerminalPage.HasRunningTab ? "Shell 已连接" : "Shell 未连接",
        "status.activity" => _shell.ViewModel?.StatusBar.ActivityText ?? "空闲",
        "status.tokens" => _shell.Host is null ? "Token：Mock" : "Token：" + (_shell.Host.Current.Coordinator.GetUsage().Session.TotalTokens.Value?.ToString() ?? "未知"),
        "status.duration" => "用时 " + (DateTimeOffset.UtcNow - TurnStarted).ToString(@"hh\:mm\:ss"),
        "status.project" => _shell.ViewModel?.Sidebar.ProjectName ?? "Fufucode",
        "status.branch" => _shell.BranchLabel,
        _ => id
    };
}
