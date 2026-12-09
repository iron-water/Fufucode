using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.Abstractions;
using Fufucode.App.Infrastructure;
using Fufucode.App.Infrastructure.Browser;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core;
using Fufucode.App.Features.Extensions;
using Fufucode.App.Features.Library;
using Fufucode.App.Features.Plugins;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Fufucode.App;

public partial class MainWindow
{
    /// <summary>布局间隙保持 8px；透明命中区覆盖两侧，避免扩大永久空隙。</summary>
    internal const double DockSplitterSize = 8;
    internal const double DockSplitterHitSize = 24;

    private WorkbenchLayoutState _dockLayout = new();
    private readonly WorkbenchPageRegistry _workbenchPages = new();
    private Features.Plugins.PluginWorkspacePageHost? _pluginPageHost;
    private IWorkspacePage? _terminalPage;
    private bool _terminalPageVisible;
    private BuiltInModuleViewModel _browserModule = null!;
    private BuiltInModuleViewModel _libraryModule = null!;
    private BuiltInModuleViewModel _localReviewModule = null!;
    private LibraryService? _libraryService;
    private BrowserPageState? _browserPageState;
    private DockZone? _browserDormantZone;
    private bool _modulePreferencesCanWrite = true;
    private readonly WorkspacePanelView WorkspacePanel = new();
    private readonly OverviewView _overview = new();
    private readonly Grid _parkedPages = new() { IsVisible = false };
    private IChatSession? _workspaceSession;
    private string? _layoutContext;

    private bool _browserFullView;

    /// <summary>
    /// 浏览器全宽查看：右栏临时横跨整个工作区（左导航栏保留），不移动到别的宿主，
    /// 因此 WebView2 controller 不重建、DOM/历史保留。退出时走正常布局恢复。
    /// </summary>
    private void SetBrowserFullView(bool full)
    {
        if (_browserFullView == full) return;
        _browserFullView = full;
        Dock.ApplyWorkspaceLayout(snap: true);
    }
    private bool _resizingDock;
    private bool _syncingDockState;
    private bool _leftDrawerOpen;
    private bool _rightDrawerOpen;
    private Control? _rightReturnFocus;
    private bool _drawerWasVisible;
    private Control? _drawerReturnFocus;
    internal bool IsRightDrawerForTesting { get; private set; }
    internal IWorkspacePage? TerminalPageForTesting => _terminalPage;
    internal bool TerminalPluginAvailableForTesting => _terminalPage is not null;
    internal double RightPreferenceForTesting => _dockLayout.RightWidth;
    internal WorkbenchLayoutState DockLayoutForTesting => _dockLayout;
    internal Control PageForTesting(string id) => _workbenchPages[id].Content;
    internal BuiltInModuleViewModel BrowserModuleForTesting => _browserModule;
    internal BuiltInModuleViewModel LibraryModuleForTesting => _libraryModule;
    internal BuiltInModuleViewModel LocalReviewModuleForTesting => _localReviewModule;
    internal bool PageAvailableForTesting(string id) => CanOpenDockPage(id);

    // Resolve synchronously at click time, never after an asynchronous session switch.
    internal string AcceptLibraryCitation(string text)
    {
        if (_vm is not { IsChatPage: true } target || string.IsNullOrWhiteSpace(text))
            return "引用已复制；请先打开目标主聊天会话，再生成引用。";
        var applied = target.Input.ApplyExternalText(text);
        var message = applied
            ? "资料引用已插入当前主聊天草稿，尚未发送。"
            : "当前主聊天已有草稿；资料引用已保存为待恢复文本，未覆盖草稿。";
        target.Timeline.AddNotification(message);
        _chatPage.Input.Focus();
        return message;
    }

    /// <summary>
    /// 浏览器引用/标注进入当前主聊天草稿：与资料库引用同一套“不覆盖已有草稿”语义。
    /// 标注截图先真实落盘，再由聊天附件读取；发送失败如实提示，不伪造成功。
    /// </summary>
    internal async Task<string> AcceptBrowserReferenceAsync(BrowserChatReference reference)
    {
        if (_vm is not { IsChatPage: true } target)
            return "网页引用已复制；请先打开目标主聊天会话，再生成引用。";
        var imageMarkdown = string.Empty;
        if (reference.ImagePath is { Length: > 0 } path)
        {
            try { target.Input.AddAttachment(await AttachedFile.LoadAsync(path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                target.Timeline.AddNotification("标注截图附加失败：" + error.Message);
            }
            // 聊天时间线渲染 Markdown：用绝对路径引用，用户消息气泡里直接能看到标注截图。
            imageMarkdown = "\n\n![网页标注](" + path.Replace("\\", "/") + ")";
        }
        var applied = target.Input.ApplyExternalText(reference.Text + imageMarkdown);
        var message = applied
            ? "网页内容已插入当前主聊天草稿，尚未发送。"
            : "当前主聊天已有草稿；网页内容已保存为待恢复文本，未覆盖草稿。";
        target.Timeline.AddNotification(message);
        _chatPage.Input.Focus();
        return message;
    }

    private void InitializeWorkspaceShell()
    {
        Dock.LeftDockMotion = new(SidebarBorder, LeftPanelSplitter, (extent, gap) =>
        {
            ShellGrid.ColumnDefinitions[0].Width = new GridLength(extent);
            ShellGrid.ColumnDefinitions[1].Width = new GridLength(gap);
        });
        Dock.RightDockMotion = new(RightPanelBorder, RightPanelSplitter, (extent, gap) =>
        {
            WorkspaceShell.ColumnDefinitions[2].Width = new GridLength(extent);
            WorkspaceShell.ColumnDefinitions[1].Width = new GridLength(gap);
        });
        Dock.BottomDockMotion = new(TerminalBorder, TerminalSplitter, (extent, gap) =>
        {
            WorkspaceShell.RowDefinitions[2].Height = new GridLength(extent);
            WorkspaceShell.RowDefinitions[1].Height = new GridLength(gap);
        });
        Closed += (_, _) =>
        {
            Dock.LeftDockMotion.Dispose();
            Dock.RightDockMotion.Dispose();
            Dock.BottomDockMotion.Dispose();
        };
        ShellGrid.Children.Add(_parkedPages);
        var (files, changes) = WorkspacePanel.TakeDockPages();
        Add("overview", "会话", "AppsList", _overview);
        _overview.DataContextChanged += (_, _) => RenderOverview();
        Add("files", "文件", "Folder", files);
        Add("changes", "变更", "Branch", changes);
        // 浏览器、资料库、本地审查归 App 内建（D3），通过可选页面注册表管理生命周期。
        _workbenchPages.RegisterOptional("browser", "浏览器", "Globe", "builtin.browser",
            CreateBrowserPage, control => (control as IDisposable)?.Dispose());
        _workbenchPages.RegisterOptional("library", "资料库", "Library", "builtin.library",
            CreateLibraryPage, control => (control as Features.Library.LibraryPageView)?.Detach());
        _workbenchPages.RegisterOptional("local-review", "本地审查", "Branch", "builtin.local-review",
            LocalReview.CreateLocalReviewPage, control => (control as Features.LocalReview.LocalReviewPageView)?.Detach());
        _browserModule = new("builtin.browser", "浏览器", SetBrowserModuleEnabled);
        _libraryModule = new("builtin.library", "资料库", SetLibraryModuleEnabled);
        _localReviewModule = new("builtin.local-review", "本地审查", LocalReview.SetLocalReviewModuleEnabled);
        Add("sidechat", "侧聊", "Chat", SideChat.CreateSideChatHost());
        WorkspacePanel.PreviewRequested += () => Dock.OpenDockPage("files", DockZone.Right);
        foreach (var dock in Dock.Docks())
        {
            dock.Catalog = _workbenchPages.Values.ToArray();
            dock.OpenRequested += Dock.MoveDockPage;
            dock.MoveRequested += Dock.MoveDockPage;
            dock.SelectRequested += id => Dock.OpenDockPage(id, dock.Zone);
            dock.CloseRequested += Dock.CloseDockPage;
            dock.FloatPageRequested += id => FloatingDock.FloatDockPage(id);
            dock.FloatRegionRequested += () => FloatingDock.FloatDockRegion(dock.Zone);
            dock.PinRequested += id =>
            {
                if (!_dockLayout.PinnedPages.Remove(id)) _dockLayout.PinnedPages.Add(id);
                Dock.RenderDockPages(); Dock.SaveWorkspaceDimensions();
            };
            dock.ReorderRequested += (id, index) => { _dockLayout.Reorder(id, index); Dock.RenderDockPages(); Dock.SaveWorkspaceDimensions(); };
            dock.HideRequested += Dock.ToggleDock;
            dock.DragPositionChanged += Dock.UpdateDockDropTargetFromScreen;
            dock.PageDragged += Dock.DropDockPageAtScreen;
        }
        LeftDock.Zone = DockZone.Left; RightDock.Zone = DockZone.Right; BottomDock.Zone = DockZone.Bottom;
        Opened += (_, _) =>
        {
            Core.Diagnostics.StartupProbe.Mark("window.opened.docks", "native window shown; re-rendering docks");
            Dock.RenderDockPages();
        };
        SizeChanged += (_, _) => Dock.ApplyWorkspaceLayout(snap: true);
        _chatPage.FindControl<Border>("ComposerCard")!.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5 && !_resizingDock)
                Dispatcher.UIThread.Post(() => Dock.ApplyWorkspaceLayout());
        };
        foreach (var splitter in new[] { LeftPanelSplitter, RightPanelSplitter, TerminalSplitter })
        {
            splitter.DragStarted += (_, _) => Dock.BeginDockResize();
            splitter.DragCompleted += (_, _) => { Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout(); };
            splitter.PointerCaptureLost += (_, _) =>
            {
                if (!_resizingDock) return;
                Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout();
            };
            splitter.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) Dock.BeginDockResize();
            }, RoutingStrategies.Tunnel);
            splitter.KeyUp += (_, _) => { Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout(); };
        }
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        Dock.RenderDockPages();

        void Add(string id, string title, string icon, Control control) => _workbenchPages.RegisterCore(id, title, icon, control);
    }

    /// <summary>
    /// 从会话里的变更卡跳到变更面板：切到"本次会话"口径、刷新，并尽量选中被点的文件。
    /// 路径可能是工具入参里的绝对路径，也可能是项目相对路径，这里统一归一化后再匹配。
    /// </summary>
    internal async Task ShowTurnChangesAsync(string? path)
    {
        Dock.OpenDockPage("changes", DockZone.Right);
        if (_vm is not { } vm) return;
        var panel = vm.WorkspacePanel;
        if (panel.SelectedScope != WorkspaceChangeScope.SessionWrites)
            panel.SelectedScope = WorkspaceChangeScope.SessionWrites;
        await panel.RefreshChangesAsync();
        if (string.IsNullOrWhiteSpace(path)) return;

        var slash = path.Replace('\\', '/');
        var relative = slash;
        var project = Path.GetFullPath(panel.ProjectPath).Replace('\\', '/').TrimEnd('/');
        if (slash.StartsWith(project + "/", StringComparison.OrdinalIgnoreCase))
            relative = slash[(project.Length + 1)..];
        panel.SelectedChange = panel.Changes.FirstOrDefault(file =>
            string.Equals(file.Path, relative, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(file.FullPath.Replace('\\', '/'), slash, StringComparison.OrdinalIgnoreCase));
    }

    private string ModulePreferenceKey() => "workbench:modules:v1:" + _layoutContext;

    internal static void DetachWorkbenchControl(Control control)
    {
        if (control.Parent is ContentControl cc && ReferenceEquals(cc.Content, control)) cc.Content = null;
        else if (control.Parent is Panel panel) panel.Children.Remove(control);
    }

    private void ApplyBrowserModuleState(bool enabled)
    {
        if (!enabled && _workbenchPages.ContainsKey("browser") &&
            _workbenchPages["browser"].Content is BrowserView oldView)
        {
            _browserPageState = oldView.CaptureState();
            _browserDormantZone = _dockLayout.Find("browser");
        }
        _workbenchPages.SetEnabled("browser", enabled, DetachWorkbenchControl);
        if (enabled && _workbenchPages.ContainsKey("browser") &&
            _workbenchPages["browser"].Content is BrowserView newView)
        {
            if (_browserPageState is { } state) newView.RestoreState(state);
            Dock.OpenDockPage("browser", _browserDormantZone ?? DockZone.Right);
        }
        PluginPages.PruneDockLayout();
        Dock.RenderDockPages();
        _actions.RefreshCapabilities();
    }

    private string SetBrowserModuleEnabled(bool enabled)
    {
        ApplyBrowserModuleState(enabled);
        _modulePreferencesCanWrite = true;
        var status = enabled ? "已启用" : "已停用";
        if (_host is null) return status + " · 当前演示窗口";
        try
        {
            SaveModulePreferences();
            return status + " · 已保存到此项目";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _vm?.Timeline.AddNotification("模块状态保存失败：" + error.Message);
            return status + " · 保存失败，重开后可能恢复原状态";
        }
    }

    private void SaveModulePreferences()
    {
        if (_host is null || !_modulePreferencesCanWrite) return;
        if (_workbenchPages.ContainsKey("browser") &&
            _workbenchPages["browser"].Content is BrowserView browserView)
            _browserPageState = browserView.CaptureState();
        _host.Manager.Metadata.SetPreference(ModulePreferenceKey(),
            new WorkbenchModulePreferences(BrowserEnabled: _workbenchPages.ContainsKey("browser"),
                BrowserState: _browserPageState,
                LibraryEnabled: _workbenchPages.ContainsKey("library"),
                LocalReviewEnabled: _workbenchPages.ContainsKey("local-review"),
                AutomationEnabled: false, AutomationDatabase: null).Serialize());
    }

    private void ApplyLibraryModuleState(bool enabled)
    {
        _workbenchPages.SetEnabled("library", enabled, DetachWorkbenchControl);
        PluginPages.PruneDockLayout();
        Dock.RenderDockPages();
        _actions.RefreshCapabilities();
    }

    private string SetLibraryModuleEnabled(bool enabled)
    {
        ApplyLibraryModuleState(enabled);
        _modulePreferencesCanWrite = true;
        if (_host is null) return (enabled ? "已启用" : "已停用") + " · 当前演示窗口";
        try { SaveModulePreferences(); return (enabled ? "已启用" : "已停用") + " · 已保存到此项目"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _vm?.Timeline.AddNotification("模块状态保存失败：" + error.Message);
            return "状态已变更 · 保存失败，重开后可能恢复原状态";
        }
    }

    /// <summary>收起状态的停靠区没有可见边界，拖拽时用工作区边缘这段宽度承接。</summary>
    internal const double DockEdgeDropWidth = 72;

    private void SetBrowserOcclusion(bool value)
    {
        foreach (var page in _workbenchPages.Values)
            foreach (var browser in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(page.Content).OfType<BrowserViewHost>())
                if (ReferenceEquals(TopLevel.GetTopLevel(browser), this)) browser.SetOccluded(value);
    }

    /// <summary>输入区上下文条：当前会话所属项目（新会话且未发送第一条消息时可改）与固定后端。</summary>
    private void WireSessionContext(MainViewModel vm)
    {
        _chatPage.SessionContextRequested = () =>
        {
            if (_host is null) return null;
            var project = _host.Manager.Metadata.GetProject(_host.Current.Session.ProjectId);
            var organization = new SessionOrganization(_host.Manager.Metadata);
            var name = organization.Project(project).Name;
            // 只有还没有用户消息的新会话才能改项目；发送第一条后不再显示项目切换。
            var canChange = !HasUserMessage(_host.Current.Session);
            var scratch = SessionsOverview.ScratchProject();
            var isScratch = scratch?.Id == project.Id;
            return new Views.ChatPage.SessionContextInfo(
                isScratch ? null : project.Id, isScratch ? "无项目" : string.IsNullOrWhiteSpace(name) ? Path.GetFileName(project.Path) : name,
                canChange);
        };
        _chatPage.ChangeProjectRequested = async () =>
        {
            if (_host is null) return;
            var projects = SessionsOverview.Projects()
                .Select(project => (project.Id, new SessionOrganization(_host.Manager.Metadata).Project(project).Name))
                .ToArray();
            await _chatPage.ShowProjectPickerAsync(projects, _host.Current.Session.ProjectId, async id =>
            {
                await MoveCurrentSessionToProjectAsync(id);
                _chatPage.RefreshSessionContext();
            });
        };
        _chatPage.RefreshSessionContext();
        // 发出第一条消息后项目即固定：上下文条收起项目切换入口。
        vm.Input.SubmissionStarted += _ => Dispatcher.UIThread.Post(() => _chatPage.RefreshSessionContext());
    }

    /// <summary>把当前会话移动到目标项目（或无项目独立工作区）。
    /// 只有还没有用户消息的新会话允许移动；移动后会话在目标项目里继续，凭据与历史不变。</summary>
    private async Task MoveCurrentSessionToProjectAsync(string? projectId)
    {
        if (_host is null) return;
        if (HasUserMessage(_host.Current.Session))
            throw new InvalidOperationException("会话开始后不能更改所属项目。");
        if (_vm?.Input.IsTurnActive == true)
            throw new InvalidOperationException("当前回合进行中，请先停止或等待完成再切换项目。");
        var metadata = _host.Manager.Metadata;
        var session = _host.Current.Session;
        var target = projectId is null
            ? metadata.GetOrCreateProject(ScratchWorkspace.Ensure(_options.CreateAppDataLayout()))
            : metadata.GetProject(projectId);
        if (target.Id == session.ProjectId) return;

        // 经 FumoHost 原子移动会话文件、元数据并重装，不再直接搬动活会话文件。
        await _host.MoveCurrentAsync(target.Id, _bootstrapCts.Token);

        // 展示分组同步：移动到目标项目后不再挂在原来的分区。
        new SessionOrganization(metadata).PlaceSession(session.Id, target.Id, null);
        // 先把窗口切到目标项目，再按同一会话 id 重开，避免在旧项目目录里继续执行。
        var path = target.Path;
        if (!RealSessionHost.PathEquals(_host.ProjectPath, path)) await SwitchProjectAsync(path);
        // 切换项目会恢复该项目最近的会话；这里再切回刚才移动的会话。
        if (_host.Current.Session.Id != session.Id)
            await _host.SwitchToAsync(session.Id, _bootstrapCts.Token);
        await AttachRealSessionLoadedAsync();
        Sessions.NotifySessionChanged();
    }

    private bool HasUserMessage(Fufucode.Core.SessionRecord session) =>
        SessionPresence.HasUserMessage(SessionsOverview.MetadataOrMock(), session);

    private void AttachWorkspaceContext(MainViewModel vm)
    {
        WireSessionContext(vm);
        var path = _host?.ProjectPath ?? _options.ProjectPath ?? Environment.CurrentDirectory;
        vm.ProjectRootPath = Path.GetFullPath(path);
        try
        {
            var project = SessionsOverview.MetadataOrMock().TryGetProject(path);
            if (vm.IsGraphPage || project is not null && Graph.HasProjectGraph(project)) Graph.EnsureGraphProject(path);
            else
            {
                Graph.Workspace = null;
                Graph.GraphMainHost.Child = null;
                foreach (var slot in Graph.GraphPanelSlots.Values) slot.Child = null;
                vm.Settings.GraphSettingsContent = null;
            }
        }
        catch (Exception error) when (!vm.IsGraphPage &&
            error is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            // Graph storage or lock issues must never prevent an ordinary Chat window from opening.
            Graph.Workspace = null;
            Graph.GraphMainHost.Child = null;
            foreach (var slot in Graph.GraphPanelSlots.Values) slot.Child = null;
            vm.Settings.GraphSettingsContent = null;
            vm.Timeline.AddNotification("项目地图暂不可用：" + error.Message);
        }
        vm.Timeline.ResolveReferencedFiles(vm.ProjectRootPath);
        if (_host is null && _options.Mode == AppSessionMode.Mock) vm.WorkspacePanel.AttachMock(path);
        else if (_host is null)
            vm.WorkspacePanel.AttachContext(path, null,
                ct => ChangeRangeQuery.WorkspaceAsync(path, ct),
                ct => ChangeRangeQuery.SessionWritesAsync(path, [], [], ct));
        else
        {
            var coordinator = _host.Current.Coordinator;
            vm.WorkspacePanel.AttachContext(path, _host.Current.Session.Id,
                ct => ChangeRangeQuery.WorkspaceAsync(path,ct),
                ct => ChangeRangeQuery.SessionWritesAsync(path,coordinator.Snapshot.Messages,coordinator.Snapshot.Tools,ct));
        }
        WorkspacePanel.SetDockContext(vm.WorkspacePanel);
        _overview.DataContext = vm;
        if (_workspaceSession is not null)
        {
            _workspaceSession.Event -= OnWorkspaceSessionEvent;
        }
        _workspaceSession = vm.Session;
        _workspaceSession.Event += OnWorkspaceSessionEvent;
        var key = Path.GetFullPath(path);
        Fufucode.Core.Diagnostics.StartupProbe.Mark("workspace.project.begin", key);
        _pluginPageHost?.SetProject(key, _options.Mode == AppSessionMode.Mock);
        PluginPages.SyncTerminalPageReference();
        Fufucode.Core.Diagnostics.StartupProbe.Mark("workspace.project.pages", "plugin pages project switched");
        if (_layoutContext != key)
        {
            if (_layoutContext is not null)
            {
                try { SaveModulePreferences(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                { vm.Timeline.AddNotification("前一项目模块状态保存失败：" + error.Message); }
            }
            _layoutContext = key;
            try
            {
                var modules = WorkbenchModulePreferences.Restore(_host?.Manager.Metadata.GetPreference(ModulePreferenceKey()), out var diagnostic);
                _modulePreferencesCanWrite = diagnostic is null;
                _browserPageState = modules.BrowserState;
                ApplyBrowserModuleState(modules.BrowserEnabled);
                var browserActive = _workbenchPages.ContainsKey("browser");
                _browserModule.ApplyState(browserActive, browserActive ? "已启用" : "已停用");
                if (browserActive && _workbenchPages["browser"].Content is BrowserView browserView && modules.BrowserState is { } browserState)
                    browserView.RestoreState(browserState);
                ApplyLibraryModuleState(modules.LibraryEnabled);
                var libraryActive = _workbenchPages.ContainsKey("library");
                _libraryModule.ApplyState(libraryActive, libraryActive ? "已启用" : "已停用");
                LocalReview.ApplyLocalReviewModuleState(modules.LocalReviewEnabled);
                var reviewActive = _workbenchPages.ContainsKey("local-review");
                _localReviewModule.ApplyState(reviewActive, reviewActive ? "已启用" : "已停用");
                if (diagnostic is not null) vm.Timeline.AddNotification(diagnostic);
                var text = _host?.Manager.Metadata.GetPreference(LayoutPreferenceKey());
                _dockLayout = WorkbenchLayoutState.Restore(text,_workbenchPages.KnownPageIds);
            }
            catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException)
            { _modulePreferencesCanWrite = false; vm.Timeline.AddNotification("布局或模块设置读取失败：" + error.Message); _dockLayout = new(); }
        }
        Fufucode.Core.Diagnostics.StartupProbe.Mark("workspace.modules", "module preferences restored");
        _syncingDockState = true;
        try { vm.SetRightPanelOpen(!_dockLayout.Hidden[DockZone.Right]); }
        finally { _syncingDockState = false; }
        Dock.RenderDockPages();
        Fufucode.Core.Diagnostics.StartupProbe.Mark("workspace.dock-render", "dock pages rendered");
        LocalReview.UpdateLocalReviewProject(path);
        // 所有可选页面安装状态统一由插件市场管理；设置不再维护第二套模块开关。
        vm.Settings.AttachBuiltInModules([_browserModule, _libraryModule, _localReviewModule]);
        vm.Settings.ShortcutsContent = _shortcutsPage;
        // 快捷键页内部分组下钻 → 同步到设置页子页路由，让面包屑/标题/淡入一起走。
        _shortcutsPage.GroupOpened += group => vm.Settings.OpenShortcutsGroup(group);
        _shortcutsPage.GroupClosed += () => vm.Settings.CloseShortcutsGroup();
        // 面包屑返回（点分类名或 GoBack）→ 控件跟随回到一级目录。
        vm.Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModels.SettingsPageViewModel.CurrentPageId) &&
                _shortcutsPage.ActiveGroup != vm.Settings.ShortcutsGroupId)
                _shortcutsPage.SyncGroup(vm.Settings.ShortcutsGroupId);
        };
        vm.Settings.StorageContent = _storagePage;
        // 设置 → 已归档：项目/会话归档管理。宿主更换或数据根变化时重建控件。
        var metadata = SessionsOverview.MetadataOrMock();
        var createdArchive = false;
        if (_archivePage is null ||
            !string.Equals(_archiveStorePath, metadata.DatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            _archivePage = new Features.Archive.ArchivePage(new Features.Archive.ArchiveViewModel(
                metadata,
                record => SessionsOverview.ActivateSessionAsync(record),
                path => SwitchProjectAsync(path),
                Sessions.NotifySessionChanged));
            _archiveStorePath = metadata.DatabasePath;
            createdArchive = true;
        }
        vm.Settings.ArchiveContent = _archivePage;
        if (!createdArchive) _archivePage.Refresh();
        _ = vm.WorkspacePanel.RefreshAsync();
        Fufucode.Core.Diagnostics.StartupProbe.Mark("workspace.attach.end", "workspace context attached");
    }

    private string LayoutPreferenceKey() => "workbench:layout:v1:" + _layoutContext;

    private void OnWorkspaceSessionEvent(object? sender, SessionEvent e)
    {
        if (e is not (SessionEvent.TurnSettled or SessionEvent.ActivityChanged or SessionEvent.ConnectionChanged or SessionEvent.SessionError)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || !ReferenceEquals(sender, _workspaceSession)) return;
            RenderOverview();
            if (e is SessionEvent.TurnSettled) _ = _vm?.WorkspacePanel.RefreshAsync();
        }, DispatcherPriority.Background);
    }

    private void OnPluginPageStateChanged(object? sender, EventArgs e)
    {
        _actions.RefreshCapabilities();
        if (_terminalPage is null || _terminalPageVisible == _terminalPage.IsVisible) return;
        _terminalPageVisible = _terminalPage.IsVisible;
        if (_syncingDockState || FloatingDock.RenderingDockPages) return;
        // A selection, shell exit or clipboard capability change is not a request to open a page.
        var placed = _dockLayout.Find("terminal") is not null || _dockLayout.FindFloating("terminal") is not null;
        if (_terminalPageVisible && !placed) Dock.OpenDockPage("terminal", DockZone.Bottom);
        else if (!_terminalPageVisible && placed) Dock.CloseDockPage("terminal");
    }

    /// <summary>纯开关不重建页签或搬移页面；三区共用同一显隐刷新路径。</summary>
    private int _dockContentFreezeGeneration;

    private void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (Views.TableLightboxOverlay.IsOpen(this)) return;
        if (e.Key == Key.Escape && Dock.Docks().Select(dock => dock.CancelDrag()).ToArray().Any(canceled => canceled))
        { Dock.UpdateDockDropTarget(null); e.Handled = true; return; }
        if (Overlays.HandleGlobalShortcut(e)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && _leftDrawerOpen) { Dock.ToggleDock(DockZone.Left); e.Handled = true; }
        else if (e.Key == Key.Escape && IsRightDrawerForTesting && _rightDrawerOpen) { Dock.ToggleDock(DockZone.Right); e.Handled = true; }
    }

    private void ToggleTheme_Click(object? sender, RoutedEventArgs e)
    {
        // 明暗主题和设置页“主题”必须是同一份外观主题：统一写 ui.json，再由 Appearance.ApplyCustomization
        // 落到窗口与应用级。此前这里写 AppSettings.Theme，会被 Appearance.ApplyCustomization 用外观主题
        // 立即覆盖（窗口被钉在旧变体、应用级被重置成跟随系统），表现为“切了又弹回去”。
        if (_customization is null) return;
        var next = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? "light" : "dark";
        _customization.Change(settings => settings with { Theme = next });
    }
    private void RestoreFocus(Control? control) => Dispatcher.UIThread.Post(() => { if (!_closed && control?.IsEffectivelyVisible == true) control.Focus(); });
}
