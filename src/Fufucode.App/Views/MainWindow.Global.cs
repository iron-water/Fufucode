using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.Features.SettingsExperience;
using Fufucode.App.Infrastructure;
using Fufucode.App.ViewModels;

namespace Fufucode.App;

public partial class MainWindow
{
    private readonly AppActionRegistry _actions = new();
    private CommandPaletteViewModel _palette = null!;
    private NotificationPreferencesViewModel _notificationPreferences = null!;
    private NotificationCenterViewModel _notifications = null!;
    private readonly Views.CommandPaletteView _paletteView = new();
    private readonly Views.NotificationCenterView _notificationsView = new();
    private Control? _overlayReturnFocus;
    private string? _overlayKind;
    public AppActionRegistry ActionsForTesting => _actions;
    internal Task ExecuteWorkbenchActionAsync(string id) => _actions.ExecuteAsync(id);
    internal CommandPaletteViewModel PaletteForTesting => _palette;
    internal NotificationCenterViewModel NotificationsForTesting => _notifications;
    internal bool NotificationCenterVisibleForTesting => _notificationsView.IsEffectivelyVisible;

    private void InitializeGlobalWorkspace()
    {
        var dataRoot = Program.SelfTestMode
            ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata")
            : _options.CreateAppDataLayout().Root;
        _notificationPreferences = new(new NotificationPreferencesStore(Path.Combine(dataRoot, "notification-preferences.json")));
        _notifications = new(_notificationPreferences);
        _palette = new(_actions)
        {
            SessionSource = PaletteSessions,
            SettingSource = PaletteSettings,
        };
        _palette.SessionActivated += async id =>
        {
            if (_host is not null && _host.Current.Session.Id != id) await SwitchSessionAsync(id);
            if (_host is null || _host.Current.Session.Id == id) await NavigateWorkspaceAsync(AppPage.Chat);
        };
        _palette.SettingActivated += async id =>
        {
            await NavigateWorkspaceAsync(AppPage.Settings);
            _vm?.Settings.SelectCategory(id);
        };
        _paletteView.DataContext = _palette;
        _notificationsView.DataContext = _notifications;
        _palette.CloseRequested += () => CloseGlobalOverlay("commands");
        _notifications.CloseRequested += () => CloseDockPage("notifications");
        _workbenchPages.RegisterCore("notifications", "通知", "Alert", _notificationsView);
        _notificationsView.Focusable = true;
        _notifications.SessionRequested += async id =>
        {
            if (_host is not null && _host.Current.Session.Id != id) await SwitchSessionAsync(id);
            if (_host is null || _host.Current.Session.Id == id) await NavigateWorkspaceAsync(AppPage.Chat);
        };
        _notifications.PropertyChanged += OnNotificationPropertyChanged;
        // 应用级反馈统一走 NoticeHub：这里只接边角提示，悬浮留给审批/会话失败。
        NoticeHub.Shared.CornerRequested += ShowCornerNotice;
        NoticeDelivery.InitializeNotificationDelivery();
        RenderDockPages();
        _actions.ExecutionFailed += message => _vm?.Timeline.AddNotification("动作失败：" + message);

        string? SessionUnavailable() => _vm is null ? "会话尚未就绪" : null;
        string? WorkAreaUnavailable() => _vm is null ? "会话尚未就绪" : _vm.IsSettingsPage ? "返回工作区后可使用" : null;
        RegisterBrowserActions();
        Register("commands", "命令面板", "全局", "Ctrl+K / Ctrl+Shift+P", "搜索动作、会话与设置；输入框斜杠命令仍归 composer", () => { if (_overlayKind == "commands") CloseGlobalOverlay("commands"); else { OpenGlobalOverlay("commands"); _palette.Open(); } return Task.CompletedTask; });
        Register("settings", "设置", "全局", "", "切换设置与工作区", () => NavigateWorkspaceAsync(_vm?.IsSettingsPage == true ? _settingsReturnPage : AppPage.Settings), SessionUnavailable);
        Register("chat", "返回对话", "导航", "", "返回当前会话", () => NavigateWorkspaceAsync(AppPage.Chat), SessionUnavailable);
        Register("extensions", "扩展", "导航", "", "管理已安装的扩展", OpenExtensionMarketAsync, SessionUnavailable);
        Register("files", "文件", "工作区", "Ctrl+P", "浏览项目文件，完整路径可复制", () => OpenWorkspaceTabAsync(WorkspacePanelKind.Files), WorkAreaUnavailable);
        Register("changes", "变更", "工作区", "", "查看工作树或会话直接写入范围", () => OpenWorkspaceTabAsync(WorkspacePanelKind.Changes), WorkAreaUnavailable);
        Register("terminal", "交互终端", "工作区", "Ctrl+J", "独立于 Agent RPC 的项目终端（终端扩展提供）",
            () => { OpenDockPage("terminal", DockZone.Bottom); return Task.CompletedTask; },
            () => _terminalPage is null ? "未安装或未启用交互终端扩展" : WorkAreaUnavailable(), hideWhenUnavailable: true);
        string? TerminalMissing() => _terminalPage is null ? "未安装或未启用交互终端扩展" : _terminalPage.HasTabs ? null : "请先打开终端";
        Register("terminal.copy", "复制终端选区", "终端", "", "复制固定输出快照中的选择，退出后仍可用", () => _terminalPage?.CopySelectionAsync() ?? Task.CompletedTask,
            () => _terminalPage?.HasOutputSelection == true ? null : "请先选择终端输出");
        Register("terminal.paste", "粘贴到终端草稿", "终端", "", "保留草稿并追加剪贴板；需显式运行，绝不自动发送", () => _terminalPage?.PasteToDraftAsync() ?? Task.CompletedTask, TerminalMissing);
        Register("terminal.find", "查找终端输出", "终端", "", "在当前终端有界输出中查找", () => { _terminalPage?.FindOutput(); return Task.CompletedTask; }, TerminalMissing);
        Register("terminal.bottom", "终端返回底部", "终端", "", "恢复跟随当前终端输出", () => { _terminalPage?.ReturnToBottom(); return Task.CompletedTask; }, TerminalMissing);
        Register("terminal.copy-or-interrupt", "终端复制或中断", "终端", "", "输出有选区时复制，否则中断；命令框文字选择由编辑器复制", () => _terminalPage?.CopyOrInterruptAsync() ?? Task.CompletedTask, TerminalMissing);
        Register("terminal.interrupt", "中断终端命令", "终端", "", "中断当前终端的 shell 命令", () => { _terminalPage?.Interrupt(); return Task.CompletedTask; },
            () => _terminalPage?.HasRunningTab == true ? null : "没有运行中的终端");
        Register("terminal.new", "新建终端", "终端", "", "在当前项目新增独立终端", () => { _terminalPage?.CreateTerminal(); OpenDockPage("terminal", DockZone.Bottom); return Task.CompletedTask; },
            () => _terminalPage is null ? "未安装或未启用交互终端扩展" : null);
        Register("notifications", "通知中心", "全局", "", "显示或关闭通知页", () => { ToggleNotificationCenter(); return Task.CompletedTask; });
        Register("browser", "浏览器", "工作区", "", "内置浏览器", () => { OpenDockPage("browser", DockZone.Right); return Task.CompletedTask; },
            () => !_workbenchPages.ContainsKey("browser") ? "浏览器模块已停用，可在设置中启用" : WorkAreaUnavailable(), hideWhenUnavailable: true);
        Register("library", "资料库", "工作区", "", "导入、检索与引用本地资料", () => { OpenDockPage("library", DockZone.Right); return Task.CompletedTask; },
            () => !_workbenchPages.ContainsKey("library") ? "资料库模块已停用，可在设置中启用" : WorkAreaUnavailable(), hideWhenUnavailable: true);
        Graph.RegisterGraphActions();
        CaptionCommands.Command = _actions.GetCommand("commands");
        CaptionNotifications.Command = _actions.GetCommand("workspace.mode");
        Activated += (_, _) => _notifications.SetWindowFocused(true);
        Deactivated += (_, _) => Dispatcher.UIThread.Post(NoticeDelivery.RefreshNotificationFocus);
        SizeChanged += (_, _) => ResizeGlobalOverlay();
        ResizeGlobalOverlay();
    }

    private void Register(string id, string title, string group, string shortcut, string description,
        Func<Task> action, Func<string?>? disabled = null, bool hideWhenUnavailable = false) =>
        _actions.Register(new(id, title, group, shortcut, description, action,
            () => ModeActionUnavailable(id) ?? disabled?.Invoke(), false,
            hideWhenUnavailable || IsDockPageAction(id) || id.StartsWith("graph.", StringComparison.Ordinal) || id.StartsWith("session.", StringComparison.Ordinal)));

    /// <summary>命令面板的会话结果：只列当前项目内仍在会话列表中的条目。</summary>
    private IReadOnlyList<CommandPaletteItemViewModel> PaletteSessions()
    {
        if (_vm is null) return Array.Empty<CommandPaletteItemViewModel>();
        return _vm.Sidebar.Sessions
            .Where(item => item.HasId)
            .Select(item => new CommandPaletteItemViewModel(
                item.Id!, item.Title, "会话", item.Subtitle, string.Empty,
                null, false, false, CommandPaletteItemKind.Session)
            {
                SearchText = item.Subtitle + " " + item.StatusDescription,
            })
            .ToArray();
    }

    /// <summary>命令面板的设置结果：目录条目直接作为可跳转项。</summary>
    private static IReadOnlyList<CommandPaletteItemViewModel> PaletteSettings() =>
        SettingsNavCatalog.All.Select(item => new CommandPaletteItemViewModel(
            item.Id, item.Title, "设置", SettingsNavCatalog.TierTitle(item.Tier), string.Empty,
            null, false, false, CommandPaletteItemKind.Setting)
        {
            SearchText = item.SearchTerms,
        }).ToArray();

    private void AttachGlobalContext(MainViewModel vm)
    {
        vm.Settings.AttachNotificationPreferences(_notificationPreferences);
        if (_host is { } host)
        {
            Fufucode.Core.Diagnostics.StartupProbe.Mark("global.notifications.begin", "notification context");
            _notifications.Attach(host.Current.Session.Id, host.Current.Coordinator.Snapshot.Generation ?? Guid.Empty, vm.Session);
            Fufucode.Core.Diagnostics.StartupProbe.Mark("global.notifications.end", "notification context ready");
        }
        else
        {
            _notifications.Attach("mock-window", Guid.NewGuid(), vm.Session);
        }
        // Input.SubmissionStarting/SubmissionRejected 在 AttachSession 中随 VM 创建接一次，
        // 这里不再重复订阅（重复会让通知中心为同一次提交建多个运行）。
        // 页面切换处理器持有字段引用，换 VM 时在 AttachSession 中解除，避免旧 VM 继续驱动全局动作。
        _globalVmPropertyChanged = (_, args) => { if (args.PropertyName == nameof(MainViewModel.CurrentPage)) _actions.RefreshCapabilities(); };
        vm.PropertyChanged += _globalVmPropertyChanged;
        _actions.RefreshCapabilities();
        Fufucode.Core.Diagnostics.StartupProbe.Mark("global.customization.begin", "customization attach");
        Appearance.AttachCustomization(vm);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("global.customization.end", "customization attached");
    }

    private async Task OpenWorkspaceTabAsync(WorkspacePanelKind kind)
    {
        if (_vm is not { } vm) return;
        var tab = vm.WorkspacePanel.Tabs.FirstOrDefault(item => item.Kind == kind);
        if (tab is not null) { tab.IsOpen = true; vm.WorkspacePanel.SelectedTab = tab; }
        OpenDockPage(kind switch { WorkspacePanelKind.Files => "files", WorkspacePanelKind.Changes => "changes", _ => "files" }, DockZone.Right);
        await vm.WorkspacePanel.RefreshAsync();
    }

    private void ToggleNotificationCenter()
    {
        var visible = _dockLayout.FindFloating("notifications") is { Hidden: false, Selected: "notifications" } ||
            (_dockLayout.Find("notifications") is { } zone && !_dockLayout.Hidden[zone] &&
             _dockLayout.Selected[zone] == "notifications" && _vm?.IsSettingsPage != true);
        if (visible)
        {
            _animateNextLayout = true;
            CloseDockPage("notifications");
        }
        else OpenNotificationCenterOverlay();
    }

    /// <summary>打开同一通知功能页；已有浮动位置和通知历史保留。</summary>
    internal void OpenNotificationCenterOverlay()
    {
        _animateNextLayout = true;
        OpenDockPage("notifications", DockZone.Right);
        _notifications.Open();
        Views.SurfaceMotion.Show(_notificationsView, offsetY: 5);
        _notificationsView.Focus();
    }

    private void OpenGlobalOverlay(string kind)
    {
        if (_overlayKind is null) _overlayReturnFocus = FocusManager?.GetFocusedElement() as Control;
        _palette.IsOpen = false;
        _overlayKind = kind;
        GlobalOverlayHost.Content = kind == "commands" ? _paletteView : _notificationsView;
        GlobalOverlay.IsVisible = true;
        Views.SurfaceMotion.Show(GlobalOverlayHost, offsetY: -6, scale: true);
        SetBrowserOcclusion(true);
        ResizeGlobalOverlay();
        if (kind != "commands") Dispatcher.UIThread.Post(() => GlobalOverlayHost.Focus());
    }

    private void ResizeGlobalOverlay()
    {
        GlobalOverlayHost.Width = Math.Max(320, Math.Min(680, (Bounds.Width > 0 ? Bounds.Width : Width) - 48));
        GlobalOverlayHost.MaxHeight = Math.Max(160, (Bounds.Height > 0 ? Bounds.Height : Height) - 80);
    }

    private void CloseGlobalOverlay(string? expected = null)
    {
        if (expected is not null && expected != _overlayKind) return;
        _palette.IsOpen = false;
        _overlayKind = null;
        Views.SurfaceMotion.Hide(GlobalOverlayHost, () =>
        {
            if (_overlayKind is not null) return;
            GlobalOverlay.IsVisible = false;
            GlobalOverlayHost.Content = null;
            SetBrowserOcclusion(false);
        });
        RestoreFocus(_overlayReturnFocus);
        _overlayReturnFocus = null;
    }

    private void GlobalScrim_Click(object? sender, RoutedEventArgs e) => CloseGlobalOverlay();
    private void OnNotificationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Avalonia.Automation.AutomationProperties.SetHelpText(CaptionNotifications, "切换 Chat / Graph");
        NotificationPrompt.DataContext = _notifications.LatestPrompt;
        // 浮层只在用户选择该渠道时出现；关掉浮层渠道后浮窗仍按原策略提醒。
        if (NoticeDelivery.ViewModel is not null) NoticeDelivery.RefreshNotificationChannel();
        else SetNotificationPromptVisible(_notifications.HasPrompt);
    }

    /// <summary>边角指示：状态栏中央一行，按类别换图标与颜色，几秒后自动淡出。</summary>
    private void ShowCornerNotice(Notice notice)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowCornerNotice(notice));
            return;
        }
        if (_closed) return;

        CornerNoticeText.Text = notice.Text;
        var (icon, brush) = notice.Kind switch
        {
            NoticeKind.Error => ("Icon.ErrorCircle", "AppCriticalForeground"),
            NoticeKind.Success => ("Icon.CheckmarkCircle", "AppSuccessForeground"),
            NoticeKind.Warning => ("Icon.Alert", "SystemFillColorAttentionBrush"),
            NoticeKind.Progress => ("Icon.RecordStop", "AppTextDim"),
            _ => ("Icon.Info", "AppTextDim"),
        };
        if (this.TryFindResource(icon, null, out var geometry)) CornerNoticeIcon.Data = geometry as Avalonia.Media.Geometry;
        if (this.TryFindResource(brush, null, out var foreground)) CornerNoticeIcon.Foreground = foreground as Avalonia.Media.IBrush;

        _cornerNoticeTimer?.Stop();
        Views.Motion.SetVisible(CornerNotice, true, offsetY: 3);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(notice.Kind == NoticeKind.Error ? 10 : 6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_cornerNoticeTimer, timer)) _cornerNoticeTimer = null;
            Views.Motion.SetVisible(CornerNotice, false, offsetY: 3);
        };
        _cornerNoticeTimer = timer;
        timer.Start();
    }

    private DispatcherTimer? _cornerNoticeTimer;
    private DispatcherTimer? _notificationPromptTimer;

    /// <summary>
    /// 右上提醒的统一出入口：淡入淡出，不需要操作的通知 8 秒后自动消失。
    /// 待审批提醒不自动消失——它必须由用户明确允许或拒绝。
    /// </summary>
    private void SetNotificationPromptVisible(bool visible)
    {
        _notificationPromptTimer?.Stop();
        _notificationPromptTimer = null;
        Views.Motion.SetVisible(NotificationPrompt, visible, offsetY: 6);
        if (!visible || _notifications.LatestPrompt is not { RequiresAction: false }) return;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_notificationPromptTimer, timer)) _notificationPromptTimer = null;
            _notifications.DismissPromptCommand.Execute(null);
        };
        _notificationPromptTimer = timer;
        timer.Start();
    }
    private void NotificationPromptOpen_Click(object? sender, RoutedEventArgs e) => _notifications.ActivateCommand.Execute(_notifications.LatestPrompt);
    private void NotificationPromptDismiss_Click(object? sender, RoutedEventArgs e) => _notifications.DismissPromptCommand.Execute(null);

    private bool HandleGlobalShortcut(KeyEventArgs e)
    {
        if (e.Handled || _shortcutsPage?.IsRecording == true || IsShortcutCompositionActive()) return false;
        if (e.Key == Key.Escape && _overlayKind is not null)
        {
            if (_overlayKind == "commands") return false; // Palette owns IME-aware Escape.
            CloseGlobalOverlay(); return true;
        }
        if (e.Key == Key.Escape && _vm?.IsChatPage == false)
        { _ = NavigateWorkspaceAsync(_vm.IsSettingsPage ? _settingsReturnPage : AppPage.Chat); return true; }
        var focused = FocusManager?.GetFocusedElement() as Control;
        return RouteConfiguredShortcut(e, focused);
    }
}
