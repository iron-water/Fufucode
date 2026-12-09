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
                try { Modules.SaveModulePreferences(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                { vm.Timeline.AddNotification("前一项目模块状态保存失败：" + error.Message); }
            }
            _layoutContext = key;
            try
            {
                var modules = WorkbenchModulePreferences.Restore(_host?.Manager.Metadata.GetPreference(Modules.ModulePreferenceKey()), out var diagnostic);
                _modulePreferencesCanWrite = diagnostic is null;
                _browserPageState = modules.BrowserState;
                Modules.ApplyBrowserModuleState(modules.BrowserEnabled);
                var browserActive = _workbenchPages.ContainsKey("browser");
                _browserModule.ApplyState(browserActive, browserActive ? "已启用" : "已停用");
                if (browserActive && _workbenchPages["browser"].Content is BrowserView browserView && modules.BrowserState is { } browserState)
                    browserView.RestoreState(browserState);
                Modules.ApplyLibraryModuleState(modules.LibraryEnabled);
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
        vm.Settings.ShortcutsContent = Shortcuts.Page;
        // 快捷键页内部分组下钻 → 同步到设置页子页路由，让面包屑/标题/淡入一起走。
        Shortcuts.Page.GroupOpened += group => vm.Settings.OpenShortcutsGroup(group);
        Shortcuts.Page.GroupClosed += () => vm.Settings.CloseShortcutsGroup();
        // 面包屑返回（点分类名或 GoBack）→ 控件跟随回到一级目录。
        vm.Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModels.SettingsPageViewModel.CurrentPageId) &&
                Shortcuts.Page.ActiveGroup != vm.Settings.ShortcutsGroupId)
                Shortcuts.Page.SyncGroup(vm.Settings.ShortcutsGroupId);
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
}
