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

    private LocalReviewModule? _localReview;
    internal LocalReviewModule LocalReview => _localReview ??= new(this);

    private SessionManagementCommands? _sessions;
    internal SessionManagementCommands Sessions => _sessions ??= new(this);

    internal BrowserSettingsViewModel BrowserSettingsForTesting => Browser.BrowserSettingsForTesting;

    Task<string> IMainWindowShell.AcceptBrowserReferenceAsync(BrowserChatReference reference) => AcceptBrowserReferenceAsync(reference);
    AppActionRegistry IMainWindowShell.Actions => _actions;
    Features.Archive.ArchivePage? IMainWindowShell.ArchivePage => _archivePage;
    WorkbenchCustomizationViewModel IMainWindowShell.Customization => _customization;
    AppExtensionHost? IMainWindowShell.ExtensionHostState => _extensionHost;
    RealSessionHost? IMainWindowShell.Host => _host;
    bool IMainWindowShell.IsClosed => _closed;
    bool IMainWindowShell.ModulePreferencesCanWrite { get => _modulePreferencesCanWrite; set => _modulePreferencesCanWrite = value; }
    AppOptions IMainWindowShell.Options => _options;
    void IMainWindowShell.PruneDockLayout() => PruneDockLayout();
    void IMainWindowShell.RenderDockPages() => RenderDockPages();
    void IMainWindowShell.RenderOverview() => RenderOverview();
    void IMainWindowShell.SaveModulePreferences() => SaveModulePreferences();
    Views.SettingsPage IMainWindowShell.SettingsPage => _settingsPage;
    Task IMainWindowShell.ShowTextAsync(string title, string text) => ShowTextAsync(title, text);
    Task IMainWindowShell.SwitchSessionAsync(string? sessionId) => SwitchSessionAsync(sessionId);
    MainViewModel? IMainWindowShell.ViewModel => _vm;
    Window IMainWindowShell.Window => this;
    WorkbenchPageRegistry IMainWindowShell.WorkbenchPages => _workbenchPages;
    WorkspacePanelView IMainWindowShell.WorkspacePanel => WorkspacePanel;
}
