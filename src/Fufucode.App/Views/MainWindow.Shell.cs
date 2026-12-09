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

    private BrowserControl? _browser;
    internal BrowserControl Browser => _browser ??= new(this);

    private FloatingDocks? _floatingDock;
    internal FloatingDocks FloatingDock => _floatingDock ??= new(this);

    private LocalReviewModule? _localReview;
    internal LocalReviewModule LocalReview => _localReview ??= new(this);

    private NotificationDeliveryModule? _noticeDelivery;
    internal NotificationDeliveryModule NoticeDelivery => _noticeDelivery ??= new(this);

    private PluginPagesModule? _pluginPages;
    internal PluginPagesModule PluginPages => _pluginPages ??= new(this);

    private SessionManagementCommands? _sessions;
    internal SessionManagementCommands Sessions => _sessions ??= new(this);

    private SideChatModule? _sideChat;
    internal SideChatModule SideChat => _sideChat ??= new(this);

    internal BrowserSettingsViewModel BrowserSettingsForTesting => Browser.BrowserSettingsForTesting;
    internal void DockFloatingRegion(string id, DockZone? destination) => FloatingDock.DockFloatingRegion(id, destination);
    internal string? FloatDockPage(string id, double? preferredWidth, double? preferredHeight) => FloatingDock.FloatDockPage(id, preferredWidth, preferredHeight);
    internal string? FloatDockRegion(DockZone zone) => FloatingDock.FloatDockRegion(zone);
    internal Window? FloatingDockWindowForTesting(string id) => FloatingDock.FloatingDockWindowForTesting(id);
    internal NotificationDeliveryViewModel NotificationDeliveryForTesting => NoticeDelivery.NotificationDeliveryForTesting;
    internal Func<NotificationItemViewModel, Task<WindowsToastResult>>? WindowsNoticeDeliveryForTesting => NoticeDelivery.WindowsNoticeDeliveryForTesting;
    internal Control SideChatHostForTesting => SideChat.SideChatHostForTesting;

    Task<string> IMainWindowShell.AcceptBrowserReferenceAsync(BrowserChatReference reference) => AcceptBrowserReferenceAsync(reference);
    AppActionRegistry IMainWindowShell.Actions => _actions;
    MainWindow.GraphWorkspace? IMainWindowShell.ActiveGraphWorkspace => _graphWorkspace;
    bool IMainWindowShell.AnimateNextLayout { get => _animateNextLayout; set => _animateNextLayout = value; }
    void IMainWindowShell.ApplyWorkspaceLayout(bool snap) => ApplyWorkspaceLayout(snap);
    Features.Archive.ArchivePage? IMainWindowShell.ArchivePage => _archivePage;
    void IMainWindowShell.AttachComputerCursorOverlay() => AttachComputerCursorOverlay();
    void IMainWindowShell.AttachGraphConversation(RemoteAppSession session, bool main) => AttachGraphConversation(session, main);
    Task IMainWindowShell.AttachRealSessionLoadedAsync(bool preservePage) => AttachRealSessionLoadedAsync(preservePage);
    void IMainWindowShell.AttachWorkspaceContext(MainViewModel vm) => AttachWorkspaceContext(vm);
    string IMainWindowShell.BranchLabel => _branchLabel;
    BrowserControl IMainWindowShell.Browser => Browser;
    void IMainWindowShell.BuildActionSurfaces(WorkbenchAppearance settings) => Appearance.BuildActionSurfaces(settings);
    void IMainWindowShell.BuildSessionIsland() => BuildSessionIsland();
    bool IMainWindowShell.CanOpenDockPage(string id) => CanOpenDockPage(id);
    Button IMainWindowShell.CaptionNotifications => CaptionNotifications;
    Views.ChatPage IMainWindowShell.ChatPage => _chatPage;
    void IMainWindowShell.CheckSchedules(object? sender, EventArgs e) => CheckSchedules(sender, e);
    Grid IMainWindowShell.ChromeRoot => ChromeRoot;
    void IMainWindowShell.CloseDockPage(string id) => CloseDockPage(id);
    Task<bool> IMainWindowShell.ConfirmLeaveSettingsAsync() => ConfirmLeaveSettingsAsync();
    Border IMainWindowShell.CustomStatusBar => CustomStatusBar;
    StackPanel IMainWindowShell.CustomStatusLeft => CustomStatusLeft;
    StackPanel IMainWindowShell.CustomStatusRight => CustomStatusRight;
    StackPanel IMainWindowShell.CustomTopCenter => CustomTopCenter;
    StackPanel IMainWindowShell.CustomTopLeft => CustomTopLeft;
    StackPanel IMainWindowShell.CustomTopRight => CustomTopRight;
    WorkbenchCustomizationViewModel IMainWindowShell.Customization { get => _customization; set => _customization = value; }
    void IMainWindowShell.DetachGraphConversation(string sessionId) => DetachGraphConversation(sessionId);
    ExtensionUiDialogHost? IMainWindowShell.DialogHost => _dialogHost;
    WorkbenchLayoutState IMainWindowShell.DockLayout { get => _dockLayout; set => _dockLayout = value; }
    DockZone? IMainWindowShell.DockTargetAtScreen(PixelPoint screen) => DockTargetAtScreen(screen);
    DockRegionView[] IMainWindowShell.Docks() => Docks();
    DispatcherTimer? IMainWindowShell.DraftDebounce => _draftDebounce;
    void IMainWindowShell.DropDockPageAtScreen(string id, PixelPoint screen) => DropDockPageAtScreen(id, screen);
    AppExtensionHost? IMainWindowShell.ExtensionHostState { get => _extensionHost; set => _extensionHost = value; }
    FloatingDocks IMainWindowShell.FloatingDock => FloatingDock;
    bool IMainWindowShell.GraphEnabled => GraphEnabled;
    RealSessionHost? IMainWindowShell.Host => _host;
    void IMainWindowShell.InitializePerformance(string dataRoot) => InitializePerformance(dataRoot);
    bool IMainWindowShell.IsClosed => _closed;
    bool IMainWindowShell.IsShortcutCompositionActive() => IsShortcutCompositionActive();
    bool IMainWindowShell.IsShortcutCompositionActive(Control? focused) => IsShortcutCompositionActive(focused);
    string? IMainWindowShell.LayoutContext => _layoutContext;
    IEnumerable<Views.WorkbenchPage> IMainWindowShell.ModePages => ModePages;
    bool IMainWindowShell.ModulePreferencesCanWrite { get => _modulePreferencesCanWrite; set => _modulePreferencesCanWrite = value; }
    void IMainWindowShell.MoveDockPage(string id, DockZone target) => MoveDockPage(id, target);
    Task IMainWindowShell.NameSessionAfterFirstTurnAsync(MainViewModel vm) => NameSessionAfterFirstTurnAsync(vm);
    Task IMainWindowShell.NavigateWorkspaceAsync(AppPage page) => NavigateWorkspaceAsync(page);
    NotificationCenterViewModel IMainWindowShell.Notifications => _notifications;
    Views.NotificationCenterView IMainWindowShell.NotificationsView => _notificationsView;
    void IMainWindowShell.OnCustomizedTurnSettled(MainViewModel vm) => OnCustomizedTurnSettled(vm);
    void IMainWindowShell.OnPluginPageStateChanged(object? sender, EventArgs e) => OnPluginPageStateChanged(sender, e);
    void IMainWindowShell.OpenDockPage(string id, DockZone target) => OpenDockPage(id, target);
    AppOptions IMainWindowShell.Options => _options;
    MainWindow IMainWindowShell.Owner => this;
    PerfHostWiring? IMainWindowShell.PerfWiring => _perfWiring;
    Features.Plugins.PluginWorkspacePageHost? IMainWindowShell.PluginPageHost { get => _pluginPageHost; set => _pluginPageHost = value; }
    void IMainWindowShell.PruneDockLayout() => PluginPages.PruneDockLayout();
    void IMainWindowShell.RecordNavigation() => RecordNavigation();
    void IMainWindowShell.RefreshIsland() => RefreshIsland();
    void IMainWindowShell.RefreshNotificationFocus() => NoticeDelivery.RefreshNotificationFocus();
    void IMainWindowShell.RegisterWorkbenchActions() => RegisterWorkbenchActions();
    void IMainWindowShell.RenderDockPages() => RenderDockPages();
    void IMainWindowShell.RenderOverview() => RenderOverview();
    bool IMainWindowShell.Restarting => _restarting;
    void IMainWindowShell.RestoreGraphDraft(InputViewModel input, string sessionId) => RestoreGraphDraft(input, sessionId);
    bool IMainWindowShell.RouteConfiguredShortcut(KeyEventArgs e, Control? focused) => RouteConfiguredShortcut(e, focused);
    void IMainWindowShell.SaveModulePreferences() => SaveModulePreferences();
    void IMainWindowShell.SaveWorkspaceDimensions() => SaveWorkspaceDimensions();
    void IMainWindowShell.SetNotificationPromptVisible(bool visible) => SetNotificationPromptVisible(visible);
    Views.SettingsPage IMainWindowShell.SettingsPage => _settingsPage;
    ShortcutAction[] IMainWindowShell.ShortcutActions => _shortcutActions;
    ShortcutManagerViewModel IMainWindowShell.Shortcuts => _shortcuts;
    ShortcutsPage IMainWindowShell.ShortcutsPage => _shortcutsPage;
    Task IMainWindowShell.ShowTextAsync(string title, string text) => ShowTextAsync(title, text);
    SideChatModule IMainWindowShell.SideChat => SideChat;
    ExtensionUiDialogHost? IMainWindowShell.SideDialogHost => SideChat.DialogHost;
    Task IMainWindowShell.StartGraphSideChatAsync() => StartGraphSideChatAsync();
    Task IMainWindowShell.SwitchSessionAsync(string? sessionId) => SwitchSessionAsync(sessionId);
    bool IMainWindowShell.Switching { get => _switching; set => _switching = value; }
    void IMainWindowShell.SyncPerformanceSettings() => SyncPerformanceSettings();
    void IMainWindowShell.SyncSpeechService() => SyncSpeechService();
    void IMainWindowShell.SynchronizeAuxiliaryPageVisibility() => NoticeDelivery.SynchronizeAuxiliaryPageVisibility();
    IWorkspacePage? IMainWindowShell.TerminalPage { get => _terminalPage; set => _terminalPage = value; }
    bool IMainWindowShell.TerminalPageVisible { get => _terminalPageVisible; set => _terminalPageVisible = value; }
    void IMainWindowShell.UpdateDockDropTargetFromScreen(PixelPoint? screen) => UpdateDockDropTargetFromScreen(screen);
    void IMainWindowShell.UpdateShortcutLabels() => UpdateShortcutLabels();
    MainViewModel? IMainWindowShell.ViewModel => _vm;
    Window IMainWindowShell.Window => this;
    AppPage IMainWindowShell.WorkMode => WorkMode;
    WorkbenchPageRegistry IMainWindowShell.WorkbenchPages => _workbenchPages;
    WorkspacePanelView IMainWindowShell.WorkspacePanel => WorkspacePanel;
}
