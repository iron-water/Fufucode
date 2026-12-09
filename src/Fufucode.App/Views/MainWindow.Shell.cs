using Avalonia.Animation.Easings;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using Fufucode.App.Abstractions.Graph;
using Fufucode.App.Abstractions;
using Fufucode.App.Features.BrowserExperience;
using Fufucode.App.Features.Extensions;
using Fufucode.App.Features.ExternalBrowser;
using Fufucode.App.Features.Graph;
using Fufucode.App.Features.Library;
using Fufucode.App.Features.LocalReview;
using Fufucode.App.Features.Performance;
using Fufucode.App.Features.Plugins;
using Fufucode.App.Features.SettingsExperience;
using Fufucode.App.Features.Shortcuts;
using Fufucode.App.Features.Storage;
using Fufucode.App.Infrastructure.Browser;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.AutoDev.Graph;
using Fufucode.AutoDev;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Diagnostics.Perf;
using Fufucode.Core.Extensions;
using Fufucode.Core.Features.LocalReview;
using Fufucode.Core.Hosting;
using Fufucode.Core.Updates;
using Fufucode.Core;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Input;
using System;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Fufucode.App;

public partial class MainWindow : IMainWindowShell
{
    private CustomizationModule? _appearance;
    internal CustomizationModule Appearance => _appearance ??= new(this);

    private ApprovalActions? _approvals;
    internal ApprovalActions Approvals => _approvals ??= new(this);

    private AuthenticationDialog? _authentication;
    internal AuthenticationDialog Authentication => _authentication ??= new(this);

    private BrowserControl? _browser;
    internal BrowserControl Browser => _browser ??= new(this);

    private BrowserPages? _browserPages;
    internal BrowserPages BrowserPages => _browserPages ??= new(this);

    private WorkbenchCommands? _commands;
    internal WorkbenchCommands Commands => _commands ??= new(this);

    private ComputerCursorOverlay? _computerCursor;
    internal ComputerCursorOverlay ComputerCursor => _computerCursor ??= new(this);

    private DockWorkspace? _dock;
    internal DockWorkspace Dock => _dock ??= new(this);

    private DraftPersistence? _drafts;
    internal DraftPersistence Drafts => _drafts ??= new(this);

    private FloatingDocks? _floatingDock;
    internal FloatingDocks FloatingDock => _floatingDock ??= new(this);

    private SessionFork? _fork;
    internal SessionFork Fork => _fork ??= new(this);

    private GraphWorkMode? _graph;
    internal GraphWorkMode Graph => _graph ??= new(this);

    private LocalReviewModule? _localReview;
    internal LocalReviewModule LocalReview => _localReview ??= new(this);

    private BuiltInModules? _modules;
    internal BuiltInModules Modules => _modules ??= new(this);

    private NotificationDeliveryModule? _noticeDelivery;
    internal NotificationDeliveryModule NoticeDelivery => _noticeDelivery ??= new(this);

    private GlobalOverlays? _overlays;
    internal GlobalOverlays Overlays => _overlays ??= new(this);

    private PerformanceWiring? _performance;
    internal PerformanceWiring Performance => _performance ??= new(this);

    private PluginPagesModule? _pluginPages;
    internal PluginPagesModule PluginPages => _pluginPages ??= new(this);

    private ScheduleCenter? _schedules;
    internal ScheduleCenter Schedules => _schedules ??= new(this);

    private SessionManagementCommands? _sessions;
    internal SessionManagementCommands Sessions => _sessions ??= new(this);

    private SessionOverview? _sessionsOverview;
    internal SessionOverview SessionsOverview => _sessionsOverview ??= new(this);

    private ShortcutRouting? _shortcuts;
    internal ShortcutRouting Shortcuts => _shortcuts ??= new(this);

    private SideChatModule? _sideChat;
    internal SideChatModule SideChat => _sideChat ??= new(this);

    private StartupScreen? _startup;
    internal StartupScreen Startup => _startup ??= new(this);

    private TrayIntegration? _tray;
    internal TrayIntegration Tray => _tray ??= new(this);

    private TurnCompletion? _turnCompletion;
    internal TurnCompletion TurnCompletion => _turnCompletion ??= new(this);

    private UpdateCheck? _updates;
    internal UpdateCheck Updates => _updates ??= new(this);

    internal void OnExternalActivation() => Approvals.OnExternalActivation();
    internal BrowserSettingsViewModel BrowserSettingsForTesting => Browser.BrowserSettingsForTesting;
    internal bool OpenUrlInBrowser(string url) => BrowserPages.OpenUrlInBrowser(url);
    internal void PreviewArtifact(string path) => Commands.PreviewArtifact(path);
    internal void CloseDockPageForTesting(string id) => Dock.CloseDockPageForTesting(id);
    private void CloseRightDrawer_Click(object? sender, RoutedEventArgs e) => Dock.CloseRightDrawer_Click(sender, e);
    internal void DropDockPageAtScreen(string id, PixelPoint screen) => Dock.DropDockPageAtScreen(id, screen);
    internal void MoveDockPage(string id, DockZone target) => Dock.MoveDockPage(id, target);
    internal void OpenDockPage(string id, DockZone target) => Dock.OpenDockPage(id, target);
    internal void ResetDockLayout() => Dock.ResetDockLayout();
    internal void ToggleDockForTesting(DockZone zone) => Dock.ToggleDockForTesting(zone);
    private void ToggleRightDock_Click(object? sender, RoutedEventArgs e) => Dock.ToggleRightDock_Click(sender, e);
    private void ToggleSidebar_Click(object? sender, RoutedEventArgs e) => Dock.ToggleSidebar_Click(sender, e);
    private void ToggleTerminal_Click(object? sender, RoutedEventArgs e) => Dock.ToggleTerminal_Click(sender, e);
    internal void UpdateDockDropTargetFromScreen(PixelPoint? screen) => Dock.UpdateDockDropTargetFromScreen(screen);
    internal void DockFloatingRegion(string id, DockZone? destination = null) => FloatingDock.DockFloatingRegion(id, destination);
    internal string? FloatDockPage(string id, double? preferredWidth = null, double? preferredHeight = null) => FloatingDock.FloatDockPage(id, preferredWidth, preferredHeight);
    internal string? FloatDockRegion(DockZone zone) => FloatingDock.FloatDockRegion(zone);
    internal Window? FloatingDockWindowForTesting(string id) => FloatingDock.FloatingDockWindowForTesting(id);
    internal Task ForkFromMessageAsync(TimelineEntryViewModel? source = null, bool retry = false, Views.ChatPage? origin = null) => Fork.ForkFromMessageAsync(source, retry, origin);
    internal Task CancelGraphEntryForTestingAsync() => Graph.CancelGraphEntryForTestingAsync();
    internal string? GraphChatIdForTesting => Graph.GraphChatIdForTesting;
    internal bool GraphEntryPendingForTesting => Graph.GraphEntryPendingForTesting;
    internal GraphWorkspaceViewModel? GraphModelForTesting => Graph.GraphModelForTesting;
    internal IGraphProjectService? GraphServiceForTesting => Graph.GraphServiceForTesting;
    internal string? GraphSideChatIdForTesting => Graph.GraphSideChatIdForTesting;
    internal MainViewModel? GraphSideChatModelForTesting => Graph.GraphSideChatModelForTesting;
    internal Task OpenGraphChatForTestingAsync(string? module, string? ticket, string context) => Graph.OpenGraphChatForTestingAsync(module, ticket, context);
    internal void OpenGraphPanelForTesting(string id) => Graph.OpenGraphPanelForTesting(id);
    internal Task OpenGraphSideChatForTestingAsync() => Graph.OpenGraphSideChatForTestingAsync();
    internal Task PromoteGraphSideChatForTestingAsync() => Graph.PromoteGraphSideChatForTestingAsync();
    internal NotificationDeliveryViewModel NotificationDeliveryForTesting => NoticeDelivery.NotificationDeliveryForTesting;
    internal Func<NotificationItemViewModel, Task<WindowsToastResult>>? WindowsNoticeDeliveryForTesting { get => NoticeDelivery.WindowsNoticeDeliveryForTesting; set => NoticeDelivery.WindowsNoticeDeliveryForTesting = value; }
    private void GlobalScrim_Click(object? sender, RoutedEventArgs e) => Overlays.GlobalScrim_Click(sender, e);
    internal bool NotificationCenterVisibleForTesting => Overlays.NotificationCenterVisibleForTesting;
    private void NotificationPromptDismiss_Click(object? sender, RoutedEventArgs e) => Overlays.NotificationPromptDismiss_Click(sender, e);
    private void NotificationPromptOpen_Click(object? sender, RoutedEventArgs e) => Overlays.NotificationPromptOpen_Click(sender, e);
    internal NotificationCenterViewModel NotificationsForTesting => Overlays.NotificationsForTesting;
    internal void OpenNotificationCenterOverlay() => Overlays.OpenNotificationCenterOverlay();
    public string PerfDiagnosticLine => Performance.PerfDiagnosticLine;
    internal void RenderOverview() => SessionsOverview.Render();
    internal Task SwitchSessionForOverviewTestingAsync(string id) => SwitchSessionAsync(id);
    internal ShortcutManagerViewModel ShortcutsForTesting => Shortcuts.ShortcutsForTesting;
    internal Control SideChatHostForTesting => SideChat.SideChatHostForTesting;
    private void StartupOpenOther_Click(object? sender, RoutedEventArgs e) => Startup.StartupOpenOther_Click(sender, e);
    private void StartupOpenProject_Click(object? sender, RoutedEventArgs e) => Startup.StartupOpenProject_Click(sender, e);
    private void StartupRecentProject_Click(object? sender, RoutedEventArgs e) => Startup.StartupRecentProject_Click(sender, e);
    private void StartupRetryButton_Click(object? sender, RoutedEventArgs e) => Startup.StartupRetryButton_Click(sender, e);
    internal void FillTrayMenuForTesting(NativeMenu menu) => Tray.FillTrayMenuForTesting(menu);
    internal bool HiddenToTrayForTesting => Tray.IsHiddenToTray;
    internal void ShowFromTray() => Tray.ShowFromTray();
    internal bool SimulateTrayAvailableForTesting { get => Tray.SimulateTrayAvailableForTesting; set => Tray.SimulateTrayAvailableForTesting = value; }

    Task<string> IMainWindowShell.AcceptBrowserReferenceAsync(BrowserChatReference reference) => AcceptBrowserReferenceAsync(reference);
    AppActionRegistry IMainWindowShell.Actions => _actions;
    GraphWorkMode.GraphWorkspace? IMainWindowShell.ActiveGraphWorkspace => Graph.Workspace;
    string? IMainWindowShell.ActiveScheduledId => TurnCompletion.ActiveScheduledId;
    ISpeechService? IMainWindowShell.ActiveSpeech => ActiveSpeech;
    bool IMainWindowShell.AnimateNextLayout { get => Dock.AnimateNextLayout; set => Dock.AnimateNextLayout = value; }
    CustomizationModule IMainWindowShell.Appearance => Appearance;
    void IMainWindowShell.ApplyWorkspaceLayout(bool snap) => Dock.ApplyWorkspaceLayout(snap);
    Features.Archive.ArchivePage? IMainWindowShell.ArchivePage => _archivePage;
    Task<ProjectTrustDecision?> IMainWindowShell.AskTrustAsync(ProjectTrustStatus status) => AskTrustAsync(status);
    void IMainWindowShell.AttachComputerCursorOverlay() => ComputerCursor.AttachComputerCursorOverlay();
    void IMainWindowShell.AttachGraphConversation(RemoteAppSession session, bool main) => Graph.AttachGraphConversation(session, main);
    Task IMainWindowShell.AttachRealSessionLoadedAsync(bool preservePage) => AttachRealSessionLoadedAsync(preservePage);
    void IMainWindowShell.AttachSession(IChatSession session, IReadOnlyList<SessionItemViewModel>? sessions, SidebarViewModel.Callbacks? callbacks, IPromptSteering? steering, AppPage initialPage) => AttachSession(session, sessions, callbacks, steering, initialPage);
    void IMainWindowShell.AttachWorkspaceContext(MainViewModel vm) => AttachWorkspaceContext(vm);
    List<RealSessionHost> IMainWindowShell.BackgroundHosts => _backgroundHosts;
    CancellationTokenSource IMainWindowShell.BootstrapCts => _bootstrapCts;
    Task IMainWindowShell.BootstrapRealAsync() => BootstrapRealAsync();
    DockRegionView IMainWindowShell.BottomDock => BottomDock;
    string IMainWindowShell.BranchLabel => Commands.BranchLabel;
    BrowserControl IMainWindowShell.Browser => Browser;
    DockZone? IMainWindowShell.BrowserDormantZone { get => _browserDormantZone; set => _browserDormantZone = value; }
    bool IMainWindowShell.BrowserFullView => _browserFullView;
    BrowserPageState? IMainWindowShell.BrowserPageState { get => _browserPageState; set => _browserPageState = value; }
    void IMainWindowShell.BuildActionSurfaces(WorkbenchAppearance settings) => Appearance.BuildActionSurfaces(settings);
    void IMainWindowShell.BuildSessionIsland() => BuildSessionIsland();
    bool IMainWindowShell.CanOpenDockPage(string id) => CanOpenDockPage(id);
    Button IMainWindowShell.CaptionCommands => CaptionCommands;
    Button IMainWindowShell.CaptionNotifications => CaptionNotifications;
    Views.ChatPage IMainWindowShell.ChatPage => _chatPage;
    void IMainWindowShell.CheckSchedules(object? sender, EventArgs e) => Schedules.CheckSchedules(sender, e);
    Grid IMainWindowShell.ChromeRoot => ChromeRoot;
    void IMainWindowShell.CloseDockPage(string id) => Dock.CloseDockPage(id);
    WorkbenchCommands IMainWindowShell.Commands => Commands;
    Task<bool> IMainWindowShell.ConfirmLeaveSettingsAsync() => ConfirmLeaveSettingsAsync();
    Border IMainWindowShell.CornerNotice => CornerNotice;
    PathIcon IMainWindowShell.CornerNoticeIcon => CornerNoticeIcon;
    TextBlock IMainWindowShell.CornerNoticeText => CornerNoticeText;
    string? IMainWindowShell.CurrentSessionId => CurrentSessionId;
    Border IMainWindowShell.CustomStatusBar => CustomStatusBar;
    StackPanel IMainWindowShell.CustomStatusLeft => CustomStatusLeft;
    StackPanel IMainWindowShell.CustomStatusRight => CustomStatusRight;
    StackPanel IMainWindowShell.CustomTopCenter => CustomTopCenter;
    StackPanel IMainWindowShell.CustomTopLeft => CustomTopLeft;
    StackPanel IMainWindowShell.CustomTopRight => CustomTopRight;
    WorkbenchCustomizationViewModel IMainWindowShell.Customization { get => _customization; set => _customization = value; }
    void IMainWindowShell.DetachGraphConversation(string sessionId) => Graph.DetachGraphConversation(sessionId);
    ExtensionUiDialogHost? IMainWindowShell.DialogHost => _dialogHost;
    DockWorkspace IMainWindowShell.Dock => Dock;
    int IMainWindowShell.DockContentFreezeGeneration { get => _dockContentFreezeGeneration; set => _dockContentFreezeGeneration = value; }
    WorkbenchLayoutState IMainWindowShell.DockLayout { get => _dockLayout; set => _dockLayout = value; }
    bool IMainWindowShell.DockPageAllowedInMode(string id) => DockPageAllowedInMode(id);
    DockZone? IMainWindowShell.DockTargetAtScreen(PixelPoint screen) => Dock.DockTargetAtScreen(screen);
    DockRegionView[] IMainWindowShell.Docks() => Dock.Docks();
    DispatcherTimer? IMainWindowShell.DraftDebounce => Drafts.Debounce;
    Control? IMainWindowShell.DrawerReturnFocus { get => _drawerReturnFocus; set => _drawerReturnFocus = value; }
    bool IMainWindowShell.DrawerWasVisible { get => _drawerWasVisible; set => _drawerWasVisible = value; }
    void IMainWindowShell.DropDockPageAtScreen(string id, PixelPoint screen) => Dock.DropDockPageAtScreen(id, screen);
    AppSettingsStore IMainWindowShell.EffectiveSettingsStore => EffectiveSettingsStore;
    AppExtensionHost? IMainWindowShell.ExtensionHostState { get => _extensionHost; set => _extensionHost = value; }
    FloatingDocks IMainWindowShell.FloatingDock => FloatingDock;
    SessionFork IMainWindowShell.Fork => Fork;
    Task IMainWindowShell.ForkIntoWorktreeAsync() => Fork.ForkIntoWorktreeAsync();
    Grid IMainWindowShell.GlobalOverlay => GlobalOverlay;
    ContentControl IMainWindowShell.GlobalOverlayHost => GlobalOverlayHost;
    PropertyChangedEventHandler? IMainWindowShell.GlobalVmPropertyChanged { get => _globalVmPropertyChanged; set => _globalVmPropertyChanged = value; }
    GraphWorkMode IMainWindowShell.Graph => Graph;
    bool IMainWindowShell.GraphEnabled => Graph.GraphEnabled;
    void IMainWindowShell.HideStartupOverlay() => Startup.HideStartupOverlay();
    RealSessionHost? IMainWindowShell.Host { get => _host; set => _host = value; }
    string? IMainWindowShell.IdleReal() => IdleReal();
    void IMainWindowShell.InitializePerformance(string dataRoot) => Performance.InitializePerformance(dataRoot);
    bool IMainWindowShell.IsClosed => _closed;
    bool IMainWindowShell.IsRightDrawerForTesting { get => IsRightDrawerForTesting; set => IsRightDrawerForTesting = value; }
    bool IMainWindowShell.IsShortcutCompositionActive() => Shortcuts.IsShortcutCompositionActive();
    bool IMainWindowShell.IsShortcutCompositionActive(Control? focused) => ShortcutRouting.IsShortcutCompositionActive(focused);
    string? IMainWindowShell.LayoutContext => _layoutContext;
    string IMainWindowShell.LayoutPreferenceKey() => LayoutPreferenceKey();
    TextBlock IMainWindowShell.LayoutStateText => LayoutStateText;
    DockRegionView IMainWindowShell.LeftDock => LeftDock;
    bool IMainWindowShell.LeftDrawerOpen { get => _leftDrawerOpen; set => _leftDrawerOpen = value; }
    DeadZoneGridSplitter IMainWindowShell.LeftPanelSplitter => LeftPanelSplitter;
    IEnumerable<Views.WorkbenchPage> IMainWindowShell.ModePages => ModePages;
    bool IMainWindowShell.ModulePreferencesCanWrite { get => _modulePreferencesCanWrite; set => _modulePreferencesCanWrite = value; }
    void IMainWindowShell.MoveDockPage(string id, DockZone target) => Dock.MoveDockPage(id, target);
    Task IMainWindowShell.NameSessionAfterFirstTurnAsync(MainViewModel vm) => TurnCompletion.NameSessionAfterFirstTurnAsync(vm);
    Task IMainWindowShell.NavigateWorkspaceAsync(AppPage page) => NavigateWorkspaceAsync(page);
    bool IMainWindowShell.NavigationPending => _navigationPending;
    ProgressBar IMainWindowShell.NavigationProgress => NavigationProgress;
    string? IMainWindowShell.NavigationReady() => NavigationReady();
    Task IMainWindowShell.NewChatAsync() => Commands.NewChatAsync();
    NotificationDeliveryModule IMainWindowShell.NoticeDelivery => NoticeDelivery;
    Border IMainWindowShell.NotificationPrompt => NotificationPrompt;
    NotificationCenterViewModel IMainWindowShell.Notifications => Overlays.Notifications;
    Views.NotificationCenterView IMainWindowShell.NotificationsView => Overlays.NotificationsView;
    void IMainWindowShell.OnCustomizedTurnSettled(MainViewModel vm) => TurnCompletion.OnCustomizedTurnSettled(vm);
    void IMainWindowShell.OnPluginPageStateChanged(object? sender, EventArgs e) => OnPluginPageStateChanged(sender, e);
    void IMainWindowShell.OpenDockPage(string id, DockZone target) => Dock.OpenDockPage(id, target);
    Task IMainWindowShell.OpenExtensionMarketAsync() => OpenExtensionMarketAsync();
    Task IMainWindowShell.OpenProjectAsync() => OpenProjectAsync();
    AppOptions IMainWindowShell.Options { get => _options; set => _options = value; }
    GlobalOverlays IMainWindowShell.Overlays => Overlays;
    OverviewView IMainWindowShell.OverviewView => _overview;
    MainWindow IMainWindowShell.Owner => this;
    TransitioningContentControl IMainWindowShell.PageHost => PageHost;
    Grid IMainWindowShell.ParkedPages => _parkedPages;
    PerfHostWiring? IMainWindowShell.PerfWiring => Performance.Wiring;
    Features.Plugins.PluginWorkspacePageHost? IMainWindowShell.PluginPageHost { get => _pluginPageHost; set => _pluginPageHost = value; }
    PluginPagesModule IMainWindowShell.PluginPages => PluginPages;
    void IMainWindowShell.PruneDockLayout() => PluginPages.PruneDockLayout();
    string? IMainWindowShell.Ready() => Ready();
    void IMainWindowShell.RecordNavigation() => Commands.RecordNavigation();
    void IMainWindowShell.RefreshIsland() => RefreshIsland();
    void IMainWindowShell.RefreshNotificationFocus() => NoticeDelivery.RefreshNotificationFocus();
    void IMainWindowShell.RefreshWorkModeSurfaces() => RefreshWorkModeSurfaces();
    void IMainWindowShell.Register(string id, string title, string group, string shortcut, string description, Func<Task> action, Func<string?>? disabled, bool hideWhenUnavailable) => Register(id, title, group, shortcut, description, action, disabled, hideWhenUnavailable);
    void IMainWindowShell.RegisterBrowserActions() => BrowserPages.RegisterBrowserActions();
    void IMainWindowShell.RegisterWorkbenchActions() => Commands.RegisterWorkbenchActions();
    void IMainWindowShell.RenderDockPages() => Dock.RenderDockPages();
    void IMainWindowShell.RenderOverview() => RenderOverview();
    void IMainWindowShell.ResetDockLayout() => Dock.ResetDockLayout();
    bool IMainWindowShell.ResizingDock { get => _resizingDock; set => _resizingDock = value; }
    bool IMainWindowShell.Restarting => _restarting;
    void IMainWindowShell.RestoreFocus(Control? control) => RestoreFocus(control);
    void IMainWindowShell.RestoreGraphDraft(InputViewModel input, string sessionId) => Graph.RestoreGraphDraft(input, sessionId);
    DockRegionView IMainWindowShell.RightDock => RightDock;
    bool IMainWindowShell.RightDrawerOpen { get => _rightDrawerOpen; set => _rightDrawerOpen = value; }
    Button IMainWindowShell.RightDrawerScrim => RightDrawerScrim;
    Border IMainWindowShell.RightPanelBorder => RightPanelBorder;
    DeadZoneGridSplitter IMainWindowShell.RightPanelSplitter => RightPanelSplitter;
    bool IMainWindowShell.RouteConfiguredShortcut(KeyEventArgs e, Control? focused) => Shortcuts.RouteConfiguredShortcut(e, focused);
    void IMainWindowShell.SaveModulePreferences() => Modules.SaveModulePreferences();
    void IMainWindowShell.SaveWorkspaceDimensions() => Dock.SaveWorkspaceDimensions();
    ScheduleCenter IMainWindowShell.Schedules => Schedules;
    SessionManagementCommands IMainWindowShell.Sessions => Sessions;
    SessionOverview IMainWindowShell.SessionsOverview => SessionsOverview;
    void IMainWindowShell.SetBrowserFullView(bool full) => SetBrowserFullView(full);
    void IMainWindowShell.SetBrowserOcclusion(bool value) => SetBrowserOcclusion(value);
    void IMainWindowShell.SetNotificationPromptVisible(bool visible) => Overlays.SetNotificationPromptVisible(visible);
    Views.SettingsPage IMainWindowShell.SettingsPage => _settingsPage;
    AppPage IMainWindowShell.SettingsReturnPage { get => _settingsReturnPage; set => _settingsReturnPage = value; }
    Grid IMainWindowShell.ShellGrid => ShellGrid;
    ShortcutAction[] IMainWindowShell.ShortcutActions => Shortcuts.Actions;
    ShortcutRouting IMainWindowShell.Shortcuts => Shortcuts;
    ShortcutsPage IMainWindowShell.ShortcutsPage => Shortcuts.Page;
    Task IMainWindowShell.ShowAuthenticationAsync() => Authentication.ShowAuthenticationAsync();
    Task IMainWindowShell.ShowKernelTimelineAsync() => ShowKernelTimelineAsync();
    Task IMainWindowShell.ShowSchedulesAsync() => Schedules.ShowSchedulesAsync();
    Task IMainWindowShell.ShowSpeechSettingsAsync() => ShowSpeechSettingsAsync();
    Task IMainWindowShell.ShowTextAsync(string title, string text) => Commands.ShowTextAsync(title, text);
    SideChatModule IMainWindowShell.SideChat => SideChat;
    ExtensionUiDialogHost? IMainWindowShell.SideDialogHost => SideChat.DialogHost;
    Border IMainWindowShell.SidebarBorder => SidebarBorder;
    ISpeechService IMainWindowShell.Speech => Speech;
    bool IMainWindowShell.SpeechInstalled => SpeechInstalled;
    Task IMainWindowShell.StartGraphSideChatAsync() => Graph.StartGraphSideChatAsync();
    StartupScreen IMainWindowShell.Startup => Startup;
    Image IMainWindowShell.StartupArt => StartupArt;
    Border IMainWindowShell.StartupCard => StartupCard;
    Button IMainWindowShell.StartupOpenOtherButton => StartupOpenOtherButton;
    Border IMainWindowShell.StartupOverlay => StartupOverlay;
    StackPanel IMainWindowShell.StartupPickProject => StartupPickProject;
    ProgressBar IMainWindowShell.StartupProgress => StartupProgress;
    ItemsControl IMainWindowShell.StartupRecentProjects => StartupRecentProjects;
    Button IMainWindowShell.StartupRetryButton => StartupRetryButton;
    Border IMainWindowShell.StartupSkeletonHost => StartupSkeletonHost;
    TextBlock IMainWindowShell.StartupText => StartupText;
    Task IMainWindowShell.SwitchProjectAsync(string path) => SwitchProjectAsync(path);
    Task IMainWindowShell.SwitchSessionAsync(string? sessionId) => SwitchSessionAsync(sessionId);
    bool IMainWindowShell.Switching { get => _switching; set => _switching = value; }
    void IMainWindowShell.SyncPerformanceSettings() => Performance.SyncPerformanceSettings();
    void IMainWindowShell.SyncSpeechService() => SyncSpeechService();
    void IMainWindowShell.SynchronizeAuxiliaryPageVisibility() => NoticeDelivery.SynchronizeAuxiliaryPageVisibility();
    bool IMainWindowShell.SyncingDockState { get => _syncingDockState; set => _syncingDockState = value; }
    Border IMainWindowShell.TerminalBorder => TerminalBorder;
    IWorkspacePage? IMainWindowShell.TerminalPage { get => _terminalPage; set => _terminalPage = value; }
    bool IMainWindowShell.TerminalPageVisible { get => _terminalPageVisible; set => _terminalPageVisible = value; }
    DeadZoneGridSplitter IMainWindowShell.TerminalSplitter => TerminalSplitter;
    void IMainWindowShell.ToggleDock(DockZone zone) => Dock.ToggleDock(zone);
    TrayIntegration IMainWindowShell.Tray => Tray;
    void IMainWindowShell.UpdateDockDropTargetFromScreen(PixelPoint? screen) => Dock.UpdateDockDropTargetFromScreen(screen);
    void IMainWindowShell.UpdatePageHost() => UpdatePageHost();
    void IMainWindowShell.UpdateShortcutLabels() => Shortcuts.UpdateShortcutLabels();
    MainViewModel? IMainWindowShell.ViewModel => _vm;
    Window IMainWindowShell.Window => this;
    AppPage IMainWindowShell.WorkMode => WorkMode;
    WorkbenchPageRegistry IMainWindowShell.WorkbenchPages => _workbenchPages;
    WorkspacePanelView IMainWindowShell.WorkspacePanel => WorkspacePanel;
    Grid IMainWindowShell.WorkspaceShell => WorkspaceShell;
}
