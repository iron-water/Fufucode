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

namespace Fufucode.App.Views;

/// <summary>从主窗抽出的子部件向主窗要的状态与操作。</summary>
internal interface IMainWindowShell
{
    Task<string> AcceptBrowserReferenceAsync(BrowserChatReference reference);
    AppActionRegistry Actions { get; }
    GraphWorkMode.GraphWorkspace? ActiveGraphWorkspace { get; }
    string? ActiveScheduledId { get; }
    ISpeechService? ActiveSpeech { get; }
    bool AnimateNextLayout { get; set; }
    CustomizationModule Appearance { get; }
    void ApplyWorkspaceLayout(bool snap = false);
    Features.Archive.ArchivePage? ArchivePage { get; }
    Task<ProjectTrustDecision?> AskTrustAsync(ProjectTrustStatus status);
    void AttachComputerCursorOverlay();
    void AttachGraphConversation(RemoteAppSession session, bool main = true);
    Task AttachRealSessionLoadedAsync(bool preservePage = false);
    void AttachSession(IChatSession session, IReadOnlyList<SessionItemViewModel>? sessions,
        SidebarViewModel.Callbacks? callbacks, IPromptSteering? steering = null, AppPage initialPage = AppPage.Chat);
    void AttachWorkspaceContext(MainViewModel vm);
    List<RealSessionHost> BackgroundHosts { get; }
    CancellationTokenSource BootstrapCts { get; }
    Task BootstrapRealAsync();
    DockRegionView BottomDock { get; }
    string BranchLabel { get; }
    BrowserControl Browser { get; }
    DockZone? BrowserDormantZone { get; set; }
    bool BrowserFullView { get; }
    BrowserPageState? BrowserPageState { get; set; }
    void BuildActionSurfaces(WorkbenchAppearance settings);
    void BuildSessionIsland();
    bool CanOpenDockPage(string id);
    Button CaptionCommands { get; }
    Button CaptionNotifications { get; }
    Views.ChatPage ChatPage { get; }
    void CheckSchedules(object? sender, EventArgs e);
    Grid ChromeRoot { get; }
    void CloseDockPage(string id);
    WorkbenchCommands Commands { get; }
    Task<bool> ConfirmLeaveSettingsAsync();
    Border CornerNotice { get; }
    PathIcon CornerNoticeIcon { get; }
    TextBlock CornerNoticeText { get; }
    string? CurrentSessionId { get; }
    Border CustomStatusBar { get; }
    StackPanel CustomStatusLeft { get; }
    StackPanel CustomStatusRight { get; }
    StackPanel CustomTopCenter { get; }
    StackPanel CustomTopLeft { get; }
    StackPanel CustomTopRight { get; }
    WorkbenchCustomizationViewModel Customization { get; set; }
    void DetachGraphConversation(string sessionId);
    ExtensionUiDialogHost? DialogHost { get; }
    DockWorkspace Dock { get; }
    int DockContentFreezeGeneration { get; set; }
    WorkbenchLayoutState DockLayout { get; set; }
    bool DockPageAllowedInMode(string id);
    DockZone? DockTargetAtScreen(PixelPoint screen);
    DockRegionView[] Docks();
    DispatcherTimer? DraftDebounce { get; }
    Control? DrawerReturnFocus { get; set; }
    bool DrawerWasVisible { get; set; }
    void DropDockPageAtScreen(string id, PixelPoint screen);
    AppSettingsStore EffectiveSettingsStore { get; }
    AppExtensionHost? ExtensionHostState { get; set; }
    FloatingDocks FloatingDock { get; }
    SessionFork Fork { get; }
    Task ForkIntoWorktreeAsync();
    Grid GlobalOverlay { get; }
    ContentControl GlobalOverlayHost { get; }
    PropertyChangedEventHandler? GlobalVmPropertyChanged { get; set; }
    GraphWorkMode Graph { get; }
    bool GraphEnabled { get; }
    void HideStartupOverlay();
    RealSessionHost? Host { get; set; }
    string? IdleReal();
    void InitializePerformance(string dataRoot);
    bool IsClosed { get; }
    bool IsRightDrawerForTesting { get; set; }
    bool IsShortcutCompositionActive();
    bool IsShortcutCompositionActive(Control? focused);
    string? LayoutContext { get; }
    string LayoutPreferenceKey();
    TextBlock LayoutStateText { get; }
    DockRegionView LeftDock { get; }
    bool LeftDrawerOpen { get; set; }
    DeadZoneGridSplitter LeftPanelSplitter { get; }
    IEnumerable<Views.WorkbenchPage> ModePages { get; }
    bool ModulePreferencesCanWrite { get; set; }
    void MoveDockPage(string id, DockZone target);
    Task NameSessionAfterFirstTurnAsync(MainViewModel vm);
    Task NavigateWorkspaceAsync(AppPage page);
    bool NavigationPending { get; }
    ProgressBar NavigationProgress { get; }
    string? NavigationReady();
    Task NewChatAsync();
    NotificationDeliveryModule NoticeDelivery { get; }
    Border NotificationPrompt { get; }
    NotificationCenterViewModel Notifications { get; }
    Views.NotificationCenterView NotificationsView { get; }
    void OnCustomizedTurnSettled(MainViewModel vm);
    void OnPluginPageStateChanged(object? sender, EventArgs e);
    void OpenDockPage(string id, DockZone target);
    Task OpenExtensionMarketAsync();
    Task OpenProjectAsync();
    AppOptions Options { get; set; }
    GlobalOverlays Overlays { get; }
    OverviewView OverviewView { get; }
    MainWindow Owner { get; }
    TransitioningContentControl PageHost { get; }
    Grid ParkedPages { get; }
    PerfHostWiring? PerfWiring { get; }
    Features.Plugins.PluginWorkspacePageHost? PluginPageHost { get; set; }
    PluginPagesModule PluginPages { get; }
    void PruneDockLayout();
    string? Ready();
    void RecordNavigation();
    void RefreshIsland();
    void RefreshNotificationFocus();
    void RefreshWorkModeSurfaces();
    void Register(string id, string title, string group, string shortcut, string description,
        Func<Task> action, Func<string?>? disabled = null, bool hideWhenUnavailable = false);
    void RegisterBrowserActions();
    void RegisterWorkbenchActions();
    void RenderDockPages();
    void RenderOverview();
    void ResetDockLayout();
    bool ResizingDock { get; set; }
    bool Restarting { get; }
    void RestoreFocus(Control? control);
    void RestoreGraphDraft(InputViewModel input, string sessionId);
    DockRegionView RightDock { get; }
    bool RightDrawerOpen { get; set; }
    Button RightDrawerScrim { get; }
    Border RightPanelBorder { get; }
    DeadZoneGridSplitter RightPanelSplitter { get; }
    bool RouteConfiguredShortcut(KeyEventArgs e, Control? focused);
    void SaveModulePreferences();
    void SaveWorkspaceDimensions();
    ScheduleCenter Schedules { get; }
    SessionManagementCommands Sessions { get; }
    SessionOverview SessionsOverview { get; }
    void SetBrowserFullView(bool full);
    void SetBrowserOcclusion(bool value);
    void SetNotificationPromptVisible(bool visible);
    Views.SettingsPage SettingsPage { get; }
    AppPage SettingsReturnPage { get; set; }
    Grid ShellGrid { get; }
    ShortcutAction[] ShortcutActions { get; }
    ShortcutRouting Shortcuts { get; }
    ShortcutsPage ShortcutsPage { get; }
    Task ShowAuthenticationAsync();
    Task ShowKernelTimelineAsync();
    Task ShowSchedulesAsync();
    Task ShowSpeechSettingsAsync();
    Task ShowTextAsync(string title, string text);
    SideChatModule SideChat { get; }
    ExtensionUiDialogHost? SideDialogHost { get; }
    Border SidebarBorder { get; }
    ISpeechService Speech { get; }
    bool SpeechInstalled { get; }
    Task StartGraphSideChatAsync();
    StartupScreen Startup { get; }
    Image StartupArt { get; }
    Border StartupCard { get; }
    Button StartupOpenOtherButton { get; }
    Border StartupOverlay { get; }
    StackPanel StartupPickProject { get; }
    ProgressBar StartupProgress { get; }
    ItemsControl StartupRecentProjects { get; }
    Button StartupRetryButton { get; }
    Border StartupSkeletonHost { get; }
    TextBlock StartupText { get; }
    Task SwitchProjectAsync(string path);
    Task SwitchSessionAsync(string? sessionId);
    bool Switching { get; set; }
    void SyncPerformanceSettings();
    void SyncSpeechService();
    void SynchronizeAuxiliaryPageVisibility();
    bool SyncingDockState { get; set; }
    Border TerminalBorder { get; }
    IWorkspacePage? TerminalPage { get; set; }
    bool TerminalPageVisible { get; set; }
    DeadZoneGridSplitter TerminalSplitter { get; }
    void ToggleDock(DockZone zone);
    TrayIntegration Tray { get; }
    void UpdateDockDropTargetFromScreen(PixelPoint? screen);
    void UpdatePageHost();
    void UpdateShortcutLabels();
    MainViewModel? ViewModel { get; }
    Window Window { get; }
    AppPage WorkMode { get; }
    WorkbenchPageRegistry WorkbenchPages { get; }
    WorkspacePanelView WorkspacePanel { get; }
    Grid WorkspaceShell { get; }
}
