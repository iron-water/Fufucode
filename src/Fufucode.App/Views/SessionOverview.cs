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

namespace Fufucode.App.Views;

/// <summary>会话页向主窗要的东西：当前会话与项目、导航与会话操作、对话框宿主。</summary>
internal interface ISessionOverviewShell
{
    Window Window { get; }
    RealSessionHost? Host { get; }
    PersistentSessionManager? ProjectOnlyManager { get; }
    MainViewModel? ViewModel { get; }
    AppOptions Options { get; }
    bool IsClosed { get; }
    AppPage WorkMode { get; }
    string? CurrentSessionId { get; }
    string? CurrentWorkProjectId { get; }
    IScheduleStore? ActiveScheduleStore { get; }
    bool HasProjectGraph(ProjectRecord project);
    string? NavigationReady();
    string? IdleReal();
    Task SwitchProjectAsync(string path);
    Task SwitchSessionAsync(string? sessionId);
    Task ArchiveCurrentAsync();
    Task ShowArchivesAsync();
    Task CopyAsync(string text);
    string SessionMarkdown();
    void OpenExternal(string path);
    Task OpenSessionInSharedWindowAsync();
    Task ShowOpenWithAsync();
    Task ChooseForkPointAsync();
    Task ForkIntoWorktreeAsync();
    Task RenameManagedSessionAsync();
    void NotifySessionChanged();
    void RefreshArchivePage();
}

/// <summary>
/// 会话页（侧栏“会话”）：按置顶 / 分区 / 项目 / 会话（或活动视图、Graph 项目）渲染会话树，
/// 行内快捷操作与右键菜单，以及分区、项目的新建与编辑。折叠状态只影响展示，不写盘。
/// </summary>
internal sealed class SessionOverview(ISessionOverviewShell shell, OverviewView overview)
{
    private readonly ISessionOverviewShell _shell = shell;
    private readonly OverviewView _overview = overview;

    private DesktopMetadataStore? _mockOrganizationStore;
    private bool _overviewRefreshPending;
    // 会话管理的折叠状态：只影响展示，不写盘；项目/分区分开记忆。
    private readonly HashSet<string> _collapsedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedSections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedProjects = new(StringComparer.Ordinal);
    private bool _allProjectsCollapsed;
    private bool _allSectionsCollapsed;
    private bool _looseSessionsCollapsed;
    private bool _pinnedCollapsed;
    // 项目内默认先显示最近活动的几条会话，其余折叠起来。
    private const int ProjectSessionPreview = 4;

    /// <summary>可固定到会话行右侧的快捷操作（最多 4 个）。</summary>
    private static readonly (string Id, string Label, string Icon)[] SessionQuickActions =
    [
        ("pin", "置顶", "Pin"),
        ("archive", "归档", "Archive"),
        ("rename", "重命名", "Edit"),
        ("unread", "标为未读", "Chat"),
        ("fork", "分叉", "Branch"),
        ("copy", "复制", "Copy"),
        ("openWindow", "新窗口中打开", "WindowNew"),
        ("openWith", "打开方式", "Open"),
        ("share", "分享", "Share"),
        ("delete", "永久删除", "DismissCircle"),
    ];

    private static readonly string[] DefaultQuickActions = ["pin", "archive"];
    private const int MaxQuickActions = 4;

    private static List<string> QuickActionsOf(SessionPresentation presentation)
    {
        IEnumerable<string> source = presentation.RowActions ?? (IEnumerable<string>)DefaultQuickActions;
        return source
            .Where(id => id is not null && SessionQuickActions.Any(action => action.Id == id))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxQuickActions)
            .ToList();
    }

    private static bool IsQuickAction(string id) => SessionQuickActions.Any(action => action.Id == id);

    /// <summary>真实会话用宿主元数据；mock 用一次性临时库，保证归档页也有一致的空态。</summary>
    public DesktopMetadataStore MetadataOrMock() => _shell.Host?.Manager.Metadata ?? _shell.ProjectOnlyManager?.Metadata ??
        (_mockOrganizationStore ??= new(new AppDataLayout(Path.Combine(Path.GetTempPath(), "Fufucode",
            "organization-demo-" + Guid.NewGuid().ToString("N")))));

    public SessionOrganization Organization() => new(MetadataOrMock());

    public void Render()
    {
        if (_shell.ViewModel is null) return;
        if (_overview.GetVisualDescendants().OfType<Control>().Any(c => c.ContextMenu?.IsOpen == true))
        { _overviewRefreshPending = true; return; }
        _overviewRefreshPending = false;
        var organization = Organization();
        var state = organization.State;
        _overview.Toolbar.Children.Clear();
        _overview.Body.Children.Clear();
        if (organization.RestoreError is { } diagnostic) OverviewEmpty(diagnostic);
        var toolbar = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 4 };
        var mode = new ToggleSwitch { OffContent = "全部", OnContent = "活动", IsChecked = state.ActivityView, FontSize = 12, IsVisible = _shell.WorkMode != AppPage.Graph };
        mode.IsCheckedChanged += (_, _) => OverviewRun(() =>
        { organization.SetActivity(mode.IsChecked == true); Render(); return Task.CompletedTask; });
        toolbar.Children.Add(mode);
        var addMenu = OverviewContextMenu();
        addMenu.Items.Add(OverviewMenu("新建分区", () => EditSectionAsync(null)));
        addMenu.Items.Add(OverviewMenu("添加项目", AddOverviewProjectAsync, _shell.Host is not null || _shell.ProjectOnlyManager is not null));
        Button add = null!;
        add = OverviewIcon("Add", "新建分区或项目",
            () => { addMenu.Open(add); return Task.CompletedTask; });
        add.ContextMenu = addMenu;
        Grid.SetColumn(add, 1); toolbar.Children.Add(add);
        var options = OverviewIcon("More", "会话视图选项", () => Task.CompletedTask);
        options.IsVisible = _shell.WorkMode == AppPage.Chat;
        var priority = new MenuItem { Header = "显示" };
        foreach (var (id, name) in new[] { ("attention", "优先事项部分"), ("pinned", "置顶"), ("scheduled", "定时任务") })
        {
            var item = OverviewMenu(name, () => { organization.SetPriority(id); Render(); return Task.CompletedTask; });
            item.Icon = state.Priority == id ? new TextBlock { Text = "✓" } : null;
            priority.Items.Add(item);
        }
        var menu = OverviewContextMenu(); menu.Items.Add(priority);
        menu.Items.Add(OverviewMenu("全部标为已读", () =>
        {
            foreach (var session in OverviewSessions())
            {
                var presentation = SessionPresentation.Load(_shell.Host!.Manager.Metadata, session.Id);
                SessionPresentation.Save(_shell.Host.Manager.Metadata, session.Id, presentation with { Unread = false });
            }
            _shell.NotifySessionChanged(); return Task.CompletedTask;
        }, _shell.Host is not null));
        menu.Items.Add(OverviewMenu("管理已归档…", _shell.ShowArchivesAsync, _shell.Host is not null));
        options.ContextMenu = menu;
        options.Click += (_, _) => menu.Open(options);
        Grid.SetColumn(options, 2); toolbar.Children.Add(options);
        _overview.Toolbar.Children.Add(toolbar);
        var metadataForArchive = MetadataOrMock();
        var archivedProjects = ProjectArchive.LoadSet(metadataForArchive);
        var body = _overview.Body;
        var projects = Projects().ToLookup(p => organization.Project(p).SectionId);
        if (_shell.WorkMode == AppPage.Graph)
        {
            foreach (var section in state.Sections)
            {
                var collapsed = _collapsedSections.Contains(section.Id);
                var heading = OverviewCollapsibleHeading(body, section.Name, collapsed, value =>
                    SetMembership(_collapsedSections, section.Id, value), children =>
                {
                    foreach (var project in projects[section.Id])
                        OverviewProjectRow(children, project, organization, [], 16);
                });
                heading.ContextMenu = OverviewContextMenu();
                heading.ContextMenu.Items.Add(OverviewMenu("重命名", () => EditSectionAsync(section)));
            }
            OverviewHeading("项目");
            foreach (var project in projects[null]) OverviewProjectRow(body, project, organization, []);
            return;
        }
        // 空会话（还没发第一条消息）不进入会话管理。
        var all = OverviewSessions()
            .Where(s => SessionPresence.IsEstablished(metadataForArchive, s))
            .Where(s => s.Id == _shell.CurrentSessionId ||
                !SessionArchive.IsArchived(metadataForArchive, s, archivedProjects)).ToArray();
        if (state.ActivityView)
        {
            OverviewHeading("优先级");
            var store = _shell.ActiveScheduleStore;
            var scheduled = (store?.Tasks ?? []).Where(t => t.State == "pending").Select(t => t.SessionId).ToHashSet();
            var important = all.Where(s => state.Priority switch
            {
                "pinned" => SessionPresentation.Load(_shell.Host!.Manager.Metadata, s.Id).Pinned,
                "scheduled" => scheduled.Contains(s.Id),
                _ => s.WasActive || SessionPresentation.Load(_shell.Host!.Manager.Metadata, s.Id).Unread ||
                    (s.Id == _shell.CurrentSessionId && (_shell.ViewModel.Input.IsTurnActive ||
                        _shell.ViewModel.Sidebar.SelectedSession is { IsUnread: true } or { IsFailed: true }))
            }).ToArray();
            foreach (var session in important) _overview.Body.Children.Add(BuildOverviewSessionRow(session, organization));
            if (important.Length == 0) OverviewEmpty("暂无需要关注的任务");
            foreach (var day in all.GroupBy(s => SessionActivityAt(s).LocalDateTime.Date).OrderByDescending(g => g.Key))
            {
                OverviewHeading(day.Key == DateTime.Today ? "今天" : day.Key == DateTime.Today.AddDays(-1) ? "昨天" : day.Key.ToString("MM-dd"));
                OverviewSessionGroup(body, day.OrderByDescending(SessionActivityAt), organization);
            }
            return;
        }
        // “置顶”“分区”“项目”“会话”四个分组标题同一套交互：
        // 整条可点、按下才出现二级色、箭头指示展开状态；空分组不画占位行。
        // Use the records already loaded for this render, not a SQLite lookup per session per project.
        SessionPlacement Placement(SessionRecord s) => state.Sessions.GetValueOrDefault(s.Id) ?? new(s.ProjectId);
        var byProject = all.ToLookup(s => Placement(s).ProjectId);
        var pinnedHeading = OverviewCollapsibleHeading(body, "置顶", _pinnedCollapsed, value => _pinnedCollapsed = value, children =>
        {
            OverviewSessionGroup(children, all.Where(s => SessionPresentation.Load(metadataForArchive, s.Id).Pinned), organization);
        });
        AutomationProperties.SetAutomationId(pinnedHeading, "pinned.heading");
        var sectionsHeading = OverviewCollapsibleHeading(body, "分区", _allSectionsCollapsed, value => _allSectionsCollapsed = value, children =>
        {
            foreach (var section in state.Sections)
            {
                var header = OverviewCollapsibleHeading(children, section.Name, _collapsedSections.Contains(section.Id),
                    value => SetMembership(_collapsedSections, section.Id, value), sectionRows =>
                {
                    foreach (var project in projects[section.Id])
                        OverviewProjectRow(sectionRows, project, organization, byProject[project.Id], 32);
                    OverviewSessionGroup(sectionRows, byProject[null].Where(s => Placement(s).SectionId == section.Id), organization);
                }, 16);
                AutomationProperties.SetAutomationId(header, "section.row." + section.Id);
                header.ContextMenu = OverviewContextMenu();
                header.ContextMenu.Items.Add(OverviewMenu("重命名", () => EditSectionAsync(section)));
            }
        });
        AutomationProperties.SetAutomationId(sectionsHeading, "sections.heading");
        var projectsHeading = OverviewCollapsibleHeading(body, "项目", _allProjectsCollapsed, value => _allProjectsCollapsed = value, children =>
        {
            foreach (var project in projects[null]) OverviewProjectRow(children, project, organization, byProject[project.Id]);
        });
        AutomationProperties.SetAutomationId(projectsHeading, "projects.heading");
        // “会话”整条可点：收起/展开所有无项目会话（与“项目”同一套交互）。
        var sessionsHeading = OverviewCollapsibleHeading(body, "会话", _looseSessionsCollapsed, value => _looseSessionsCollapsed = value, children =>
        {
            // “会话”列出所有未归入用户项目的会话：显式无项目，以及“不在项目中工作”的独立工作区。
            var scratch = ScratchProject();
            var loose = all.Where(s => Placement(s).ProjectId is not { } id || id == scratch?.Id);
            OverviewSessionGroup(children, loose, organization);
        });
        AutomationProperties.SetAutomationId(sessionsHeading, "loose-sessions.heading");
        if (_shell.Host is null)
            foreach (var demo in _shell.ViewModel.Sidebar.Sessions)
            {
                var label = OverviewHeading(demo.Title, 0); label.FontWeight = FontWeight.Normal;
                Avalonia.Automation.AutomationProperties.SetHelpText(label, demo.StatusDescription);
            }
    }

    /// <summary>“不在项目中工作”的独立工作区不是用户项目：不作为项目行展示。</summary>
    public ProjectRecord? ScratchProject()
    {
        var layout = _shell.Options.CreateAppDataLayout();
        var path = ScratchWorkspace.PathFor(layout);
        if (!Directory.Exists(path)) return null;
        try { return MetadataOrMock().TryGetProject(path); }
        catch (Exception) { return null; }
    }

    public IReadOnlyList<ProjectRecord> Projects()
    {
        var metadata = MetadataOrMock();
        var currentProjectId = _shell.CurrentWorkProjectId;
        var scratchId = ScratchProject()?.Id;
        var visible = metadata.ListProjects()
            .Where(project => project.Id != scratchId)
            .Where(project => project.Id == currentProjectId || !ProjectArchive.IsArchived(metadata, project.Id))
            .ToArray();
        // 新登记的项目默认排在最前，不用在列表里逐个翻找。
        return ProjectOrder.Apply(metadata, visible);
    }

    /// <summary>所有会话（含独立工作区），项目行只展示真正的项目。</summary>
    private IEnumerable<SessionRecord> OverviewSessions()
    {
        var metadata = MetadataOrMock();
        return metadata.ListProjects().SelectMany(project => metadata.ListSessions(project.Id));
    }

    /// <summary>会话最后活动时间：优先会话文件写入时间，缺失时退回打开时间。</summary>
    private static DateTimeOffset SessionActivityAt(SessionRecord session) =>
        session.FilePath is { Length: > 0 } path && File.Exists(path)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero)
            : session.LastOpened;
    private TextBlock OverviewHeading(string title, double indent = 0)
    {
        // Win11 侧栏分组标题与条目图标列对齐：条目内边距 4+图标 margin 8 = 12px 基线。
        var text = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(indent + 12, 12, 4, 4), TextTrimming = TextTrimming.CharacterEllipsis };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppTextSecondary"));
        _overview.Body.Children.Add(text); return text;
    }

    /// <summary>可折叠分组标题：整行可点，左侧箭头指示展开/收起。</summary>
    private static Button OverviewCollapsibleHeading(StackPanel parent, string title, bool collapsed,
        Action<bool> remember, Action<StackPanel> populate, double indent = 0)
    {
        var chevron = new PathIcon { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppTextSecondary"));
        var content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6 };
        content.Children.Add(chevron);
        Grid.SetColumn(text, 1); content.Children.Add(text);
        var button = new Button
        {
            // 分组标题：默认/悬停不铺底，只有按下时出现二级色（见 overviewHeading 样式）。
            Classes = { "overviewHeading" }, Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(indent, 0, 0, 4),
        };
        parent.Children.Add(button);
        var children = new StackPanel { Spacing = parent.Spacing };
        parent.Children.Add(children);
        BindOverviewDisclosure(button, children, collapsed, remember, populate, chevron);
        return button;
    }

    private static void SetMembership(HashSet<string> set, string id, bool member)
    {
        if (member) set.Add(id); else set.Remove(id);
    }

    // A disclosure owns only its branch. Build it on first expansion and keep its rows,
    // focusable header and nested disclosure state until the next actual data refresh.
    private static void BindOverviewDisclosure(Button button, StackPanel children, bool collapsed,
        Action<bool> remember, Action<StackPanel> populate, PathIcon? chevron = null)
    {
        var built = false;
        IDisposable? glyph = null;
        void Apply()
        {
            if (!collapsed && !built) { populate(children); built = true; }
            children.IsVisible = !collapsed && children.Children.Count != 0;
            glyph?.Dispose();
            glyph = chevron?.Bind(PathIcon.DataProperty, new DynamicResourceExtension(collapsed ? "Icon.CaretRight" : "Icon.CaretDown"));
        }
        Apply();
        button.Click += (_, _) => { collapsed = !collapsed; remember(collapsed); Apply(); };
    }

    /// <summary>把一组会话行放进分层卡（页底 → 组卡 → 会话行）。</summary>
    private void OverviewSessionGroup(StackPanel parent, IEnumerable<SessionRecord> sessions, SessionOrganization organization,
        double indent = 0)
    {
        // 分叉按父子树缩进。
        var rows = SessionTree(sessions.ToArray()).Select(entry => BuildOverviewSessionRow(entry.Session,
            organization, indent, entry.Depth)).ToArray();
        if (rows.Length == 0) return;
        var stack = new StackPanel { Spacing = 2 };
        foreach (var row in rows) stack.Children.Add(row);
        parent.Children.Add(new Border { Classes = { "overviewGroup" }, Child = stack });
    }
    private void OverviewEmpty(string text) => _overview.Body.Children.Add(new TextBlock
    { Text = text, Classes = { "meta" }, Margin = new Thickness(4, 3, 4, 5), TextWrapping = TextWrapping.Wrap });
    private Button OverviewIcon(string icon, string title, Func<Task> action)
    {
        var button = WorkbenchUi.IconButton(icon, title, 26);
        Avalonia.Automation.AutomationProperties.SetHelpText(button, title switch
        {
            "归档" => "将此会话移入已归档列表",
            "重命名" => "修改此会话的显示名称",
            "分叉" => "选择历史消息作为新会话的起点",
            "分享" => "复制此会话的深度链接，便于分享",
            _ => title,
        });
        button.Padding = new Thickness(6);
        if (button.Content is PathIcon glyph) glyph.Width = glyph.Height = 14;
        button.Click += (_, _) => OverviewRun(action); return button;
    }
    private MenuItem OverviewMenu(string title, Func<Task> action, bool enabled = true)
    {
        var item = new MenuItem { Header = title, IsEnabled = enabled };
        item.Click += (_, e) => { e.Handled = true; OverviewRun(action); }; return item;
    }
    private ContextMenu OverviewContextMenu()
    {
        var menu = new ContextMenu();
        menu.Closed += (_, _) =>
        {
            if (_overviewRefreshPending && !_shell.IsClosed)
                Dispatcher.UIThread.Post(Render, DispatcherPriority.Background);
        };
        return menu;
    }
    private async void OverviewRun(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { _shell.ViewModel?.Timeline.AddNotification("会话：" + error.GetBaseException().Message); }
    }
    private void OverviewProjectRow(StackPanel parent, ProjectRecord project, SessionOrganization organization, IEnumerable<SessionRecord> sessions, double indent = 16)
    {
        var settings = organization.Project(project);
        var collapsed = _collapsedProjects.Contains(project.Id);
        // 按会话内容的最后写入时间排序，而不是“最近打开”：切换会话不会把旧会话顶到最前。
        var projectSessions = sessions.ToArray();

        var chevron = new PathIcon { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock
        {
            Text = settings.Name, FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var count = new TextBlock
        {
            Text = _shell.WorkMode == AppPage.Graph ? _shell.HasProjectGraph(project) ? "1 个图" : "未建图" : $"{projectSessions.Length} 个会话", Classes = { "meta" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        var content = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        content.Children.Add(chevron);
        Grid.SetColumn(name, 1); content.Children.Add(name);
        Grid.SetColumn(count, 2); content.Children.Add(count);

        var row = new Button { Content = content, Classes = { "overviewProject" }, Margin = new Thickness(indent, 0, 0, 4) };
        row.Classes.Set("selected", project.Id == _shell.CurrentWorkProjectId);
        Avalonia.Automation.AutomationProperties.SetHelpText(row, settings.Folder + "（点击折叠/展开会话）");
        AutomationProperties.SetAutomationId(row, "project.row." + project.Id);
        var sections = new MenuItem { Header = "分区" };
        sections.Items.Add(OverviewMenu("无分区", () =>
        { organization.EditProject(project, settings.Name, settings.Folder, null); Render(); return Task.CompletedTask; }));
        foreach (var section in organization.State.Sections)
            sections.Items.Add(OverviewMenu(section.Name, () =>
            { organization.EditProject(project, settings.Name, settings.Folder, section.Id); Render(); return Task.CompletedTask; }));
        var menu = OverviewContextMenu();
        menu.Items.Add(OverviewMenu("打开项目", () => _shell.SwitchProjectAsync(_shell.WorkMode == AppPage.Graph ? project.Path : settings.Folder)));
        if (_shell.WorkMode == AppPage.Graph)
            menu.Items.Add(OverviewMenu(_shell.HasProjectGraph(project) ? "打开图" : "新建图", () => _shell.SwitchProjectAsync(project.Path)));
        else menu.Items.Add(OverviewMenu("新建会话", async () =>
        {
            await _shell.SwitchProjectAsync(settings.Folder);
            if (_shell.Host is null || !RealSessionHost.PathEquals(_shell.Host.ProjectPath, settings.Folder))
                throw new InvalidOperationException("目标文件夹未打开，不会在原项目新建会话。");
            await _shell.SwitchSessionAsync(null);
            new SessionOrganization(_shell.Host.Manager.Metadata).PlaceSession(_shell.CurrentSessionId!, project.Id, null);
            Render();
        }));
        menu.Items.Add(OverviewMenu("编辑项目", () => EditOverviewProjectAsync(project)));
        menu.Items.Add(sections);
        menu.Items.Add(OverviewMenu("归档项目", () => ArchiveOverviewProjectAsync(project, settings)));
        menu.Items.Add(OverviewMenu("在资源管理器中打开", () => { _shell.OpenExternal(settings.Folder); return Task.CompletedTask; }));
        row.ContextMenu = menu;

        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(row);
        var projectBody = new StackPanel { Spacing = stack.Spacing };
        stack.Children.Add(projectBody);
        BindOverviewDisclosure(row, projectBody, collapsed, value => SetMembership(_collapsedProjects, project.Id, value), children =>
        {
            if (_shell.WorkMode == AppPage.Graph)
            {
                var open = new Button { Content = _shell.HasProjectGraph(project) ? "打开图" : "新建图", Classes = { "subtle" }, Margin = new Thickness(indent + 16, 0, 0, 4) };
                AutomationProperties.SetAutomationId(open, "project.graph." + project.Id);
                open.Click += (_, _) => OverviewRun(() => _shell.SwitchProjectAsync(project.Path));
                children.Children.Add(open);
                return;
            }
            var expanded = _expandedProjects.Contains(project.Id);
            // 分叉跟随父会话，预览截断也要按树来截，避免只显示子会话。
            var tree = SessionTree(projectSessions);
            foreach (var entry in tree.Take(ProjectSessionPreview))
                children.Children.Add(BuildOverviewSessionRow(entry.Session, organization, indent + 16, entry.Depth));
            if (tree.Count > ProjectSessionPreview)
            {
                var rest = tree.Count - ProjectSessionPreview;
                string MoreTitle(bool hidden) => hidden ? $"展开显示（还有 {rest} 个）" : "收起";
                var more = new Button
                {
                    Classes = { "subtle" }, Content = MoreTitle(!expanded),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    FontSize = 12, Padding = new Thickness(8, 3), Margin = new Thickness(8, 1, 0, 0),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                };
                var extra = new StackPanel { Spacing = stack.Spacing };
                children.Children.Add(extra);
                children.Children.Add(more);
                BindOverviewDisclosure(more, extra, !expanded, hidden =>
                {
                    SetMembership(_expandedProjects, project.Id, !hidden);
                    more.Content = MoreTitle(hidden);
                }, rows =>
                {
                    foreach (var entry in tree.Skip(ProjectSessionPreview))
                        rows.Children.Add(BuildOverviewSessionRow(entry.Session, organization, indent + 16, entry.Depth));
                });
            }
        }, chevron);
        parent.Children.Add(new Border { Classes = { "overviewGroup" }, Child = stack });
    }
    /// <summary>按父子关系展开会话树：分叉紧跟父会话，并记录缩进层级。</summary>
    private static IReadOnlyList<(SessionRecord Session, int Depth)> SessionTree(
        IReadOnlyList<SessionRecord> sessions)
    {
        var list = sessions.ToArray();
        var ids = list.Select(session => session.Id).ToHashSet(StringComparer.Ordinal);
        var children = list.Where(session => session.ParentSessionId is { Length: > 0 } parent && ids.Contains(parent))
            .GroupBy(session => session.ParentSessionId!)
            .ToDictionary(group => group.Key,
                group => group.OrderByDescending(SessionActivityAt).ToArray(), StringComparer.Ordinal);
        var roots = list.Where(session => session.ParentSessionId is not { Length: > 0 } parent || !ids.Contains(parent))
            .OrderByDescending(SessionActivityAt);
        var result = new List<(SessionRecord, int)>();
        var guard = 0;
        void Add(SessionRecord session, int depth)
        {
            if (guard++ > 200) return;
            result.Add((session, depth));
            if (depth >= 8 || !children.TryGetValue(session.Id, out var kids)) return;
            foreach (var child in kids) Add(child, depth + 1);
        }
        foreach (var root in roots) Add(root, 0);
        return result;
    }

    private Control BuildOverviewSessionRow(SessionRecord session, SessionOrganization organization,
        double indent = 0, int depth = 0)
    {
        var metadata = MetadataOrMock();
        var presentation = SessionPresentation.Load(metadata, session.Id);
        var title = SessionTitles.Display(session);
        var isCurrent = session.Id == _shell.CurrentSessionId;

        var titleText = new TextBlock
        {
            Text = title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Button
        {
            Classes = { "subtle" }, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 30,
            Content = titleText,
        };
        Avalonia.Automation.AutomationProperties.SetHelpText(button, "会话：" + title);

        AutomationProperties.SetAutomationId(button, "session.row." + session.Id);
        button.Click += (_, _) => OverviewRun(() => ActivateSessionAsync(session));

        var tail = new StackPanel { Orientation = Orientation.Horizontal, IsVisible = false, Spacing = 0 };
        AutomationProperties.SetAutomationId(tail, "session.tail." + session.Id);
        foreach (var actionId in QuickActionsOf(presentation))
        {
            if (BuildSessionQuickAction(session, presentation, actionId) is { } action)
                tail.Children.Add(action);
        }

        // 内容的留白只归内容层；绕边覆盖层必须使用整张卡的尺寸。
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 2, Margin = new Thickness(8, 2) };
        grid.Children.Add(button);
        Grid.SetColumn(tail, 1); grid.Children.Add(tail);
        var row = new Border
        {
            Classes = { "overviewSession" }, Margin = new Thickness(indent + depth * 16, 0, 0, 4),
            Padding = new Thickness(0), Child = grid,
        };
        row.Classes.Set("selected", isCurrent);
        var live = _shell.Host is null ? null : LiveSessionPool.Find(_shell.Host.Manager, session.Id)?.Chat;
        var running = live?.Activity is Abstractions.SessionActivity.Running or Abstractions.SessionActivity.Compacting
            or Abstractions.SessionActivity.Retrying or Abstractions.SessionActivity.Cancelling;
        var completed = !running && live?.LastOutcome == Abstractions.SessionOutcome.Completed;
        if (running || completed)
        {
            var orbit = new SessionOrbit();
            orbit.Bind(SessionOrbit.CornerRadiusProperty, new Avalonia.Data.Binding(nameof(Border.CornerRadius)) { Source = row });
            orbit.Bind(SessionOrbit.StrokeProperty, new DynamicResourceExtension(running ? "AppAccent" : "AppEmphasis"));
            AutomationProperties.SetAutomationId(orbit, "session.orbit." + session.Id);
            AutomationProperties.SetHelpText(row, running ? "正在运行" : "已完成");
            row.Child = null;
            row.Child = new Grid { Children = { grid, orbit } };
        }
        void SetHover(bool on)
        {
            if (on) row.Classes.Add("hover"); else row.Classes.Remove("hover");
            tail.IsVisible = on;
        }
        // PointerEntered/Exited 是直接事件、不冒泡：行内按钮铺满后 Border 永远收不到，
        // 表现为"悬停不亮、移开闪一下"。用 IsPointerOver 属性（覆盖子树）驱动。
        row.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Input.InputElement.IsPointerOverProperty)
                SetHover(row.IsPointerOver || row.IsKeyboardFocusWithin);
        };
        row.GotFocus += (_, _) => SetHover(true);
        row.LostFocus += (_, _) => { if (!row.IsPointerOver) SetHover(false); };

        var menu = OverviewContextMenu();
        void EnsureMenu()
        {
            if (menu.Items.Count == 0) PopulateSessionMenu(menu, session, presentation, organization);
        }
        menu.Opening += (_, _) => EnsureMenu();
        menu.Opened += (_, _) => EnsureMenu(); // Open(control) also works for non-pointer callers.
        button.ContextMenu = menu;

        // 分叉关系：子会话缩进，并在左侧画一条竖线（对齐 Claude Code 的分支树）。
        if (depth > 0)
        {
            row.Margin = new Thickness(indent + depth * 14, 0, 0, 0);
            var guide = new Border
            {
                Width = 1, Margin = new Thickness(-9, 3, 0, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
            };
            guide.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AppCardStroke"));
            return new Grid { Children = { guide, row } };
        }
        return row;
    }

    private void PopulateSessionMenu(ContextMenu menu, SessionRecord session, SessionPresentation presentation,
        SessionOrganization organization)
    {
        var projectPath = MetadataOrMock().GetProject(session.ProjectId).Path;
        menu.Items.Add(OverviewMenu("重命名", async () => { await ActivateSessionAsync(session); await _shell.RenameManagedSessionAsync(); }));
        menu.Items.Add(OverviewMenu(presentation.Pinned ? "取消置顶" : "置顶", () =>
        { SetOverviewPresentation(session.Id, p => p with { Pinned = !p.Pinned }); return Task.CompletedTask; }));
        menu.Items.Add(OverviewMenu(presentation.Unread ? "标为已读" : "标为未读", () =>
        { SetOverviewPresentation(session.Id, p => p with { Unread = !p.Unread }); return Task.CompletedTask; }));
        var projects = new MenuItem { Header = "项目" };
        projects.Items.Add(OverviewMenu("无项目", () => { organization.PlaceSession(session.Id, null, null); Render(); return Task.CompletedTask; }));
        foreach (var project in Projects())
            projects.Items.Add(OverviewMenu(organization.Project(project).Name, () =>
            { organization.PlaceSession(session.Id, project.Id, null); Render(); return Task.CompletedTask; }));
        menu.Items.Add(projects);
        var sections = new MenuItem { Header = "分区" };
        sections.Items.Add(OverviewMenu("无分区", () => { organization.PlaceSession(session.Id, null, null); Render(); return Task.CompletedTask; }));
        foreach (var section in organization.State.Sections)
            sections.Items.Add(OverviewMenu(section.Name, () =>
            { organization.PlaceSession(session.Id, null, section.Id); Render(); return Task.CompletedTask; }));
        menu.Items.Add(sections);
        menu.Items.Add(new Separator());
        var forks = new MenuItem { Header = "分叉" };
        forks.Items.Add(OverviewMenu("创建聊天分支", async () => { await ActivateSessionAsync(session); await _shell.ChooseForkPointAsync(); }));
        forks.Items.Add(OverviewMenu("在新工作树中创建分支", async () => { await ActivateSessionAsync(session); await _shell.ForkIntoWorktreeAsync(); }, session.FilePath is not null));
        menu.Items.Add(forks);
        menu.Items.Add(OverviewMenu("分享", () => _shell.CopyAsync(SessionDeepLink.Create(session.Id, projectPath))));
        var copies = new MenuItem { Header = "复制" };
        copies.Items.Add(OverviewMenu("复制深度链接", () => _shell.CopyAsync(SessionDeepLink.Create(session.Id, projectPath))));
        copies.Items.Add(OverviewMenu("复制为 Markdown", async () => { await ActivateSessionAsync(session); await _shell.CopyAsync(_shell.SessionMarkdown()); }));
        copies.Items.Add(OverviewMenu("复制工作目录", () => _shell.CopyAsync(projectPath)));
        menu.Items.Add(copies);
        menu.Items.Add(QuickActionsMenu(session, presentation));
        menu.Items.Add(new Separator());
        menu.Items.Add(OverviewMenu("在新窗口中打开", async () => { await ActivateSessionAsync(session); await _shell.OpenSessionInSharedWindowAsync(); }));
        menu.Items.Add(OverviewMenu("打开方式", async () => { await ActivateSessionAsync(session); await _shell.ShowOpenWithAsync(); }));
        menu.Items.Add(OverviewMenu("归档", () => ArchiveOverviewSessionAsync(session)));
        menu.Items.Add(OverviewMenu("永久删除", () => DeleteOverviewSessionAsync(session),
            session.Id != _shell.CurrentSessionId));
    }

    /// <summary>右键菜单里的“固定到栏”：勾选后出现在会话行右侧，最多 4 个。</summary>
    private MenuItem QuickActionsMenu(SessionRecord session, SessionPresentation presentation)
    {
        var active = QuickActionsOf(presentation);
        var menu = new MenuItem { Header = "固定到栏" };
        foreach (var action in SessionQuickActions)
        {
            var item = new MenuItem { Header = action.Label };
            if (active.Contains(action.Id)) item.Icon = new TextBlock { Text = "✓" };
            item.Click += (_, e) =>
            {
                e.Handled = true;
                OverviewRun(() =>
                {
                    SetOverviewPresentation(session.Id, p =>
                    {
                        var list = QuickActionsOf(p);
                        if (list.Remove(action.Id)) return p with { RowActions = list };
                        if (list.Count >= MaxQuickActions)
                        {
                            _shell.ViewModel?.Timeline.AddNotification($"每个会话最多固定 {MaxQuickActions} 个快捷操作。");
                            return p;
                        }
                        list.Add(action.Id);
                        return p with { RowActions = list };
                    });
                    return Task.CompletedTask;
                });
            };
            menu.Items.Add(item);
        }
        return menu;
    }

    private Button? BuildSessionQuickAction(SessionRecord session, SessionPresentation presentation, string actionId)
    {
        return actionId switch
        {
            "pin" => OverviewIcon("Pin", presentation.Pinned ? "取消置顶" : "置顶", () =>
            { SetOverviewPresentation(session.Id, p => p with { Pinned = !p.Pinned }); return Task.CompletedTask; }),
            "archive" => OverviewIcon("Archive", "归档", () => ArchiveOverviewSessionAsync(session)),
            "rename" => OverviewIcon("Edit", "重命名", async () =>
            { await ActivateSessionAsync(session); await _shell.RenameManagedSessionAsync(); }),
            "unread" => OverviewIcon("Chat", presentation.Unread ? "标为已读" : "标为未读", () =>
            { SetOverviewPresentation(session.Id, p => p with { Unread = !p.Unread }); return Task.CompletedTask; }),
            "fork" => OverviewIcon("Branch", "分叉", async () =>
            { await ActivateSessionAsync(session); await _shell.ChooseForkPointAsync(); }),
            "copy" => OverviewIcon("Copy", "复制深度链接",
                () => _shell.CopyAsync(SessionDeepLink.Create(session.Id,
                    _shell.Host!.Manager.Metadata.GetProject(session.ProjectId).Path))),
            "share" => OverviewIcon("Share", "分享",
                () => _shell.CopyAsync(SessionDeepLink.Create(session.Id,
                    _shell.Host!.Manager.Metadata.GetProject(session.ProjectId).Path))),
            "openWindow" => OverviewIcon("WindowNew", "在新窗口中打开", async () =>
            { await ActivateSessionAsync(session); await _shell.OpenSessionInSharedWindowAsync(); }),
            "openWith" => OverviewIcon("Open", "打开方式", async () =>
            { await ActivateSessionAsync(session); await _shell.ShowOpenWithAsync(); }),
            "delete" => OverviewIcon("DismissCircle", "永久删除", () => DeleteOverviewSessionAsync(session)),
            _ => null,
        };
    }

    /// <summary>永久删除会话：二次确认后由 SessionDeletion 校验租约与路径。</summary>
    private async Task DeleteOverviewSessionAsync(SessionRecord session)
    {
        if (_shell.Host is null) return;
        if (session.Id == _shell.CurrentSessionId)
            throw new InvalidOperationException("不能删除当前打开的会话；请先切换到其他会话。");
        if (_shell.IdleReal() is { } reason) throw new InvalidOperationException(reason);
        var title = SessionTitles.Display(session);
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 88 };
        var delete = new Button { Content = "永久删除", MinWidth = 88 };
        var dialog = Views.AppDialog.Create("永久删除会话", 480);
        var body = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = $"将删除会话「{title}」的历史文件与元数据，无法恢复。",
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock
                {
                    Text = "归档是可恢复的；永久删除不会进入已归档列表。",
                    Classes = { "caption" }, TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        var root = new Grid { RowDefinitions = new("Auto,Auto,Auto") };
        root.Children.Add(Views.AppDialog.Header("Icon.DismissCircle", "永久删除会话？",
            "此操作不可撤销。"));
        var content = Views.AppDialog.Body(Views.AppDialog.Card(body));
        Grid.SetRow(content, 1); root.Children.Add(content);
        var footer = Views.AppDialog.Footer(cancel, delete);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        dialog.Content = root;
        delete.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        if (!await Fufucode.App.Views.SkinDialog.ShowAsync<bool>(dialog, _shell.Window)) return;
        var project = _shell.Host.Manager.Metadata.GetProject(session.ProjectId);
        SessionDeletion.Delete(_shell.Host.Manager.Layout, _shell.Host.Manager.Metadata, project.Path, session.Id);
        _shell.RefreshArchivePage();
        _shell.NotifySessionChanged();
    }
    private void SetOverviewPresentation(string id, Func<SessionPresentation, SessionPresentation> change)
    {
        var store = _shell.Host!.Manager.Metadata;
        SessionPresentation.Save(store, id, change(SessionPresentation.Load(store, id))); _shell.NotifySessionChanged();
    }
    public async Task ActivateSessionAsync(SessionRecord session)
    {
        if (_shell.NavigationReady() is { } reason) throw new InvalidOperationException(reason);
        if (_shell.Host!.Current.Project.Id != session.ProjectId)
            await _shell.SwitchProjectAsync(_shell.Host.Manager.Metadata.GetProject(session.ProjectId).Path);
        if (_shell.Host.Current.Project.Id != session.ProjectId) throw new InvalidOperationException("目标项目未打开。");
        if (_shell.CurrentSessionId != session.Id) await _shell.SwitchSessionAsync(session.Id);
        if (_shell.CurrentSessionId != session.Id) throw new InvalidOperationException("目标会话未打开。");
        var presentation = SessionPresentation.Load(_shell.Host.Manager.Metadata, session.Id);
        if (presentation.Unread) SetOverviewPresentation(session.Id, p => p with { Unread = false });
    }
    private async Task ArchiveOverviewSessionAsync(SessionRecord session)
    {
        if (session.Id == _shell.CurrentSessionId)
        {
            if (_shell.IdleReal() is { } reason) throw new InvalidOperationException(reason);
            await _shell.ArchiveCurrentAsync();
        }
        else SetOverviewPresentation(session.Id, p => p with { Archived = true });
        _shell.RefreshArchivePage();
        Render();
    }

    /// <summary>
    /// 归档整个项目：只写显示状态，不动目录与会话。若归档的是当前项目，
    /// 优先切到另一个仍存在且未归档的最近项目；没有则保留当前会话并提示。
    /// </summary>
    private async Task ArchiveOverviewProjectAsync(ProjectRecord project, SessionProjectOptions settings)
    {
        if (_shell.Host is null) return;
        var metadata = _shell.Host.Manager.Metadata;
        var isCurrent = RealSessionHost.PathEquals(_shell.Host.ProjectPath, settings.Folder);
        if (isCurrent && _shell.IdleReal() is { } reason) throw new InvalidOperationException(reason);
        ProjectArchive.SetArchived(metadata, project.Id, true);
        if (isCurrent)
        {
            var next = ProjectPreferences.LoadRecent(metadata)
                .FirstOrDefault(path => !RealSessionHost.PathEquals(path, settings.Folder) &&
                    Directory.Exists(path) && !ProjectArchive.IsArchivedPath(metadata, path));
            if (next is not null) await _shell.SwitchProjectAsync(next);
            else _shell.ViewModel?.Timeline.AddNotification("当前项目已归档；关闭应用后不会再自动打开。可在 设置 › 已归档 恢复。");
        }
        _shell.RefreshArchivePage();
        _shell.NotifySessionChanged();
    }
    private async Task EditSectionAsync(SessionSection? section)
    {
        var name = await OverviewNameDialogAsync(section is null ? "新建分区" : "重命名分区", section?.Name ?? "");
        if (name is null) return;
        var organization = Organization();
        if (section is null) organization.AddSection(name); else organization.RenameSection(section.Id, name);
        Render();
    }
    private async Task<string?> OverviewNameDialogAsync(string title, string value)
    {
        var input = new TextBox { Text = value, MaxLength = 120 };
        var save = new Button { Content = "保存", IsDefault = true, Classes = { "accent" }, MinWidth = 88 };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 88 };
        var dialog = Views.AppDialog.Create(title, 440);
        var body = new StackPanel
        {
            Spacing = 12,
            Children = { Views.AppDialog.Field("分区名称", input, "分区用于在会话页中归类项目与会话。") },
        };
        var root = new Grid { RowDefinitions = new("Auto,Auto,Auto") };
        root.Children.Add(Views.AppDialog.Header("Icon.AppsList", title, "给会话与项目一个固定归类。"));
        var content = Views.AppDialog.Body(Views.AppDialog.Card(body));
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        var footer = Views.AppDialog.Footer(cancel, save);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        dialog.Content = root;
        save.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(input.Text)) dialog.Close(input.Text.Trim()); };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return await Fufucode.App.Views.SkinDialog.ShowAsync<string?>(dialog, _shell.Window);
    }
    /// <summary>“添加项目”：选择文件夹并登记为项目；不切换当前会话的工作目录。</summary>
    private async Task AddOverviewProjectAsync()
    {
        var folders = await _shell.Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "添加项目", AllowMultiple = false,
        });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
        var project = MetadataOrMock().GetOrCreateProject(path);
        Render();
        await EditOverviewProjectAsync(project);
    }

    private async Task EditOverviewProjectAsync(ProjectRecord project)
    {
        var organization = Organization();
        var settings = organization.Project(project);
        var name = new TextBox { Text = settings.Name, MaxLength = 120 };
        var folder = new TextBox { Text = settings.Folder };
        var pick = OverviewIcon("Folder", "选择文件夹", async () =>
        {
            var selected = await _shell.Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "项目文件夹" });
            if (selected.Count > 0 && selected[0].TryGetLocalPath() is { } path) folder.Text = path;
        });
        var folderRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { folder, pick } };
        Grid.SetColumn(pick, 1);
        var error = Views.AppDialog.ErrorText();
        var save = new Button { Content = "保存", IsDefault = true, Classes = { "accent" }, MinWidth = 88 };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 88 };
        var dialog = Views.AppDialog.Create("编辑项目", 560);
        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Views.AppDialog.Field("名称", name, "仅影响应用内列表显示。"),
                Views.AppDialog.Field("新会话文件夹", folderRow,
                    "只影响之后新建的会话；当前会话的工作目录保持不变。"),
                error,
            },
        };
        var root = new Grid { RowDefinitions = new("Auto,Auto,Auto") };
        root.Children.Add(Views.AppDialog.Header("Icon.Folder", "编辑项目",
            "调整项目在会话页中的显示方式。"));
        var content = Views.AppDialog.Body(Views.AppDialog.Card(body));
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        var footer = Views.AppDialog.Footer(cancel, save);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        dialog.Content = root;
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        save.Click += (_, _) =>
        {
            try
            {
                organization.EditProject(project, name.Text ?? "", folder.Text ?? "", settings.SectionId);
                dialog.Close();
                Render();
            }
            catch (Exception ex)
            {
                error.Text = ex.Message;
                error.IsVisible = true;
            }
        };
        cancel.Click += (_, _) => dialog.Close();
        await Fufucode.App.Views.SkinDialog.ShowAsync(dialog, _shell.Window);
    }
}
