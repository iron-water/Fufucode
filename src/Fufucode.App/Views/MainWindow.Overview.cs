using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.Core.Extensions;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core;

namespace Fufucode.App;

public partial class MainWindow : ISessionOverviewShell
{
    private SessionOverview? _sessionOverview;

    private SessionOverview SessionsOverview => _sessionOverview ??= new(this, _overview);

    internal void RenderOverview() => SessionsOverview.Render();

    internal Task SwitchSessionForOverviewTestingAsync(string id) => SwitchSessionAsync(id);

    Window ISessionOverviewShell.Window => this;
    RealSessionHost? ISessionOverviewShell.Host => _host;
    PersistentSessionManager? ISessionOverviewShell.ProjectOnlyManager => Graph.ProjectOnlyManager;
    MainViewModel? ISessionOverviewShell.ViewModel => _vm;
    AppOptions ISessionOverviewShell.Options => _options;
    bool ISessionOverviewShell.IsClosed => _closed;
    AppPage ISessionOverviewShell.WorkMode => WorkMode;
    string? ISessionOverviewShell.CurrentSessionId => CurrentSessionId;
    string? ISessionOverviewShell.CurrentWorkProjectId => Graph.CurrentWorkProjectId;
    IScheduleStore? ISessionOverviewShell.ActiveScheduleStore => Schedules.ActiveScheduleStore;
    bool ISessionOverviewShell.HasProjectGraph(ProjectRecord project) => Graph.HasProjectGraph(project);
    string? ISessionOverviewShell.NavigationReady() => NavigationReady();
    string? ISessionOverviewShell.IdleReal() => IdleReal();
    Task ISessionOverviewShell.SwitchProjectAsync(string path) => SwitchProjectAsync(path);
    Task ISessionOverviewShell.SwitchSessionAsync(string? sessionId) => SwitchSessionAsync(sessionId);
    Task ISessionOverviewShell.ArchiveCurrentAsync() => Commands.ArchiveCurrentAsync();
    Task ISessionOverviewShell.ShowArchivesAsync() => Commands.ShowArchivesAsync();
    Task ISessionOverviewShell.CopyAsync(string text) => Commands.CopyAsync(text);
    string ISessionOverviewShell.SessionMarkdown() => Commands.SessionMarkdown();
    void ISessionOverviewShell.OpenExternal(string path) => OpenExternal(path);
    Task ISessionOverviewShell.OpenSessionInSharedWindowAsync() => Commands.OpenSessionInSharedWindowAsync();
    Task ISessionOverviewShell.ShowOpenWithAsync() => Commands.ShowOpenWithAsync();
    Task ISessionOverviewShell.ChooseForkPointAsync() => _chatPage.ChooseForkPointAsync();
    Task ISessionOverviewShell.ForkIntoWorktreeAsync() => Fork.ForkIntoWorktreeAsync();
    Task ISessionOverviewShell.RenameManagedSessionAsync() => Sessions.RenameManagedSessionAsync();
    void ISessionOverviewShell.NotifySessionChanged() => Sessions.NotifySessionChanged();
    void ISessionOverviewShell.RefreshArchivePage() => _archivePage?.Refresh();
}
