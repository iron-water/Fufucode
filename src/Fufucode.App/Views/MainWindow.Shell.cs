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
    private BrowserControl? _browser;
    internal BrowserControl Browser => _browser ??= new(this);

    private FloatingDocks? _floatingDock;
    internal FloatingDocks FloatingDock => _floatingDock ??= new(this);

    private LocalReviewModule? _localReview;
    internal LocalReviewModule LocalReview => _localReview ??= new(this);

    private NotificationDeliveryModule? _noticeDelivery;
    internal NotificationDeliveryModule NoticeDelivery => _noticeDelivery ??= new(this);

    private SessionManagementCommands? _sessions;
    internal SessionManagementCommands Sessions => _sessions ??= new(this);

    internal BrowserSettingsViewModel BrowserSettingsForTesting => Browser.BrowserSettingsForTesting;
    internal void DockFloatingRegion(string id, DockZone? destination) => FloatingDock.DockFloatingRegion(id, destination);
    internal string? FloatDockPage(string id, double? preferredWidth, double? preferredHeight) => FloatingDock.FloatDockPage(id, preferredWidth, preferredHeight);
    internal string? FloatDockRegion(DockZone zone) => FloatingDock.FloatDockRegion(zone);
    internal Window? FloatingDockWindowForTesting(string id) => FloatingDock.FloatingDockWindowForTesting(id);
    internal NotificationDeliveryViewModel NotificationDeliveryForTesting => NoticeDelivery.NotificationDeliveryForTesting;
    internal Func<NotificationItemViewModel, Task<WindowsToastResult>>? WindowsNoticeDeliveryForTesting => NoticeDelivery.WindowsNoticeDeliveryForTesting;

    Task<string> IMainWindowShell.AcceptBrowserReferenceAsync(BrowserChatReference reference) => AcceptBrowserReferenceAsync(reference);
    AppActionRegistry IMainWindowShell.Actions => _actions;
    bool IMainWindowShell.AnimateNextLayout { get => _animateNextLayout; set => _animateNextLayout = value; }
    Features.Archive.ArchivePage? IMainWindowShell.ArchivePage => _archivePage;
    bool IMainWindowShell.CanOpenDockPage(string id) => CanOpenDockPage(id);
    Button IMainWindowShell.CaptionNotifications => CaptionNotifications;
    void IMainWindowShell.CloseDockPage(string id) => CloseDockPage(id);
    WorkbenchCustomizationViewModel IMainWindowShell.Customization => _customization;
    ExtensionUiDialogHost? IMainWindowShell.DialogHost => _dialogHost;
    WorkbenchLayoutState IMainWindowShell.DockLayout => _dockLayout;
    DockZone? IMainWindowShell.DockTargetAtScreen(PixelPoint screen) => DockTargetAtScreen(screen);
    DockRegionView[] IMainWindowShell.Docks() => Docks();
    void IMainWindowShell.DropDockPageAtScreen(string id, PixelPoint screen) => DropDockPageAtScreen(id, screen);
    AppExtensionHost? IMainWindowShell.ExtensionHostState => _extensionHost;
    FloatingDocks IMainWindowShell.FloatingDock => FloatingDock;
    RealSessionHost? IMainWindowShell.Host => _host;
    bool IMainWindowShell.IsClosed => _closed;
    bool IMainWindowShell.IsShortcutCompositionActive() => IsShortcutCompositionActive();
    bool IMainWindowShell.IsShortcutCompositionActive(Control? focused) => IsShortcutCompositionActive(focused);
    string? IMainWindowShell.LayoutContext => _layoutContext;
    bool IMainWindowShell.ModulePreferencesCanWrite { get => _modulePreferencesCanWrite; set => _modulePreferencesCanWrite = value; }
    void IMainWindowShell.MoveDockPage(string id, DockZone target) => MoveDockPage(id, target);
    NotificationCenterViewModel IMainWindowShell.Notifications => _notifications;
    Views.NotificationCenterView IMainWindowShell.NotificationsView => _notificationsView;
    void IMainWindowShell.OpenDockPage(string id, DockZone target) => OpenDockPage(id, target);
    AppOptions IMainWindowShell.Options => _options;
    void IMainWindowShell.PruneDockLayout() => PruneDockLayout();
    void IMainWindowShell.RefreshNotificationFocus() => NoticeDelivery.RefreshNotificationFocus();
    void IMainWindowShell.RenderDockPages() => RenderDockPages();
    void IMainWindowShell.RenderOverview() => RenderOverview();
    bool IMainWindowShell.RouteConfiguredShortcut(KeyEventArgs e, Control? focused) => RouteConfiguredShortcut(e, focused);
    void IMainWindowShell.SaveModulePreferences() => SaveModulePreferences();
    void IMainWindowShell.SaveWorkspaceDimensions() => SaveWorkspaceDimensions();
    void IMainWindowShell.SetNotificationPromptVisible(bool visible) => SetNotificationPromptVisible(visible);
    Views.SettingsPage IMainWindowShell.SettingsPage => _settingsPage;
    ShortcutsPage IMainWindowShell.ShortcutsPage => _shortcutsPage;
    Task IMainWindowShell.ShowTextAsync(string title, string text) => ShowTextAsync(title, text);
    ExtensionUiDialogHost? IMainWindowShell.SideDialogHost => _sideDialogHost;
    Task IMainWindowShell.SwitchSessionAsync(string? sessionId) => SwitchSessionAsync(sessionId);
    void IMainWindowShell.SynchronizeAuxiliaryPageVisibility() => NoticeDelivery.SynchronizeAuxiliaryPageVisibility();
    void IMainWindowShell.UpdateDockDropTargetFromScreen(PixelPoint? screen) => UpdateDockDropTargetFromScreen(screen);
    MainViewModel? IMainWindowShell.ViewModel => _vm;
    Window IMainWindowShell.Window => this;
    WorkbenchPageRegistry IMainWindowShell.WorkbenchPages => _workbenchPages;
    WorkspacePanelView IMainWindowShell.WorkspacePanel => WorkspacePanel;
}
