using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using Fufucode.App.Abstractions.Graph;
using Fufucode.App.Abstractions;
using Fufucode.App.Features.Graph;
using Fufucode.App.Features.SettingsExperience;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.AutoDev.Graph;
using Fufucode.AutoDev;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;
using Fufucode.Core;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System;

namespace Fufucode.App.Views;

/// <summary>Graph 工作模式：项目地图、Graph 会话与侧边对话、工作模式布局的保存与恢复、新建图入口。</summary>
internal sealed class GraphWorkMode
{
    private readonly IMainWindowShell _shell;

    internal GraphWorkMode(IMainWindowShell shell)
    {
        _shell = shell;
        GraphMainHost.AttachedToVisualTree += (_, _) =>
        {
            if (Workspace is { } workspace && GraphMainHost.Child is null)
                GraphMainHost.Child = workspace.Main;
        };
    }

    internal sealed class GraphWorkspace(
        GraphProjectRuntime runtime,
        Func<GraphWorkspaceViewModel> createModel,
        Func<GraphWorkspaceViewModel, Control> createMain)
    {
        private GraphWorkspaceViewModel? _model;
        private Control? _main;
        private readonly Dictionary<string, Control> _panels = new(StringComparer.Ordinal);

        public GraphProjectRuntime Runtime { get; } = runtime;
        public GraphProjectService Service => Runtime.Service;
        public bool HasModel => _model is not null;
        public GraphWorkspaceViewModel Model => _model ??= createModel();
        public Control Main => _main ??= createMain(Model);

        public Control GetOrCreatePanel(string id)
        {
            if (_panels.TryGetValue(id, out var existing)) return existing;
            var model = Model;
            Control created = id switch
            {
                "graph-properties" => new GraphPropertiesView(model),
                "graph-tickets" => new GraphTicketsView(model),
                "graph-history" => new GraphHistoryView(model),
                "graph-minimap" => new GraphMiniMapView(model),
                _ => throw new KeyNotFoundException("Unknown graph panel: " + id),
            };
            _panels[id] = created;
            return created;
        }
    }
    internal ConcurrentDictionary<string, GraphWorkspace> GraphProjects { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Border> GraphPanelSlots { get; } = new(StringComparer.Ordinal);
    internal Border GraphMainHost { get; } = new();
    internal GraphWorkspace? Workspace { get; set; }
    internal PersistentSessionManager? ProjectOnlyManager { get; set; }
    internal AppPage LastWorkMode { get; set; } = AppPage.Chat;
    internal string? ModeLayoutProject { get; set; }
    private readonly Dictionary<string, string> _modeLayouts = new(StringComparer.Ordinal);
    internal bool GraphEnabled => _shell.EffectiveSettingsStore.Current.GraphEnabled;
    private const string GraphCommandBarKey = "graph:command-bar:v1";
    private GraphCommandBarSettings? _graphCommandBar;
    /// <summary>One command-bar placement for every project's Graph page, persisted as a desktop preference.</summary>
    private GraphCommandBarSettings GraphCommandBar
    {
        get
        {
            if (_graphCommandBar != null) return _graphCommandBar;
            var settings = GraphCommandBarSettings.Parse(new DesktopMetadataStore(GraphLayout).GetPreference(GraphCommandBarKey));
            settings.PropertyChanged += (_, _) =>
            {
                try { new DesktopMetadataStore(GraphLayout).SetPreference(GraphCommandBarKey, settings.Serialize()); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Graph command bar: " + error.Message); }
            };
            return _graphCommandBar = settings;
        }
    }
    internal IGraphProjectService? GraphServiceForTesting => Workspace?.Service;
    internal GraphWorkspaceViewModel? GraphModelForTesting => Workspace?.Model;
    internal Task OpenGraphChatForTestingAsync(string? module, string? ticket, string context) => OpenGraphChatAsync(module, ticket, context);
    internal void OpenGraphPanelForTesting(string id) => _shell.OpenDockPage(id, DockZone.Right);
    internal Task OpenGraphSideChatForTestingAsync() => StartGraphSideChatAsync();
    internal Task PromoteGraphSideChatForTestingAsync() => _shell.SideChat.PromoteSideChatAsync();
    internal string? GraphChatIdForTesting => _shell.Host?.Current.Session.Id;
    internal string? GraphSideChatIdForTesting => _shell.SideChat.Session?.Session.Id;
    internal MainViewModel? GraphSideChatModelForTesting => _shell.SideChat.HasPage ? _shell.SideChat.Page.DataContext as MainViewModel : null;
    internal AppDataLayout GraphLayout => Program.SelfTestMode && Program.SelfTestDataRoot is { } root
        ? new AppDataLayout(root) : _shell.Options.CreateAppDataLayout();

    internal Dictionary<string, (Fufucode.App.Abstractions.IChatSession Session, EventHandler<SessionEvent> Handler)> GraphChatSubscriptions { get; } = new(StringComparer.Ordinal);
    private sealed record GraphConversationLink(string ProjectId, string? ModuleId, string? TicketId);
    internal IReadOnlyList<ICapabilityProvider> GraphSessionTools(string path, string sessionId)
    {
        if (_shell.IsClosed || !GraphEnabled) return [];
        var metadata = new DesktopMetadataStore(GraphLayout);
        var json = metadata.GetPreference("graph-session-link:" + sessionId);
        if (string.IsNullOrWhiteSpace(json)) return [];
        GraphConversationLink? link;
        try { link = JsonSerializer.Deserialize<GraphConversationLink>(json); }
        catch (JsonException) { return []; }
        if (link is null || !GraphProjects.TryGetValue(link.ProjectId, out var workspace) || !workspace.Service.ReadOptions().Enabled) return [];
        if (!RealSessionHost.PathEquals(workspace.Service.ReadSnapshot().ProjectPath, path)) return [];
        return [new GraphToolHandler(workspace.Service, path)];
    }

    internal void DetachGraphConversation(string sessionId)
    {
        if (GraphChatSubscriptions.Remove(sessionId, out var subscription))
            subscription.Session.Event -= subscription.Handler;
    }

    internal void AttachGraphConversation(RemoteAppSession session, bool main = true)
    {
        if (main)
            foreach (var id in GraphChatSubscriptions.Keys.Where(id => id != _shell.SideChat.Session?.Session.Id).ToArray())
                DetachGraphConversation(id);
        DetachGraphConversation(session.Session.Id);
        var json = new DesktopMetadataStore(GraphLayout).GetPreference("graph-session-link:" + session.Session.Id);
        if (string.IsNullOrWhiteSpace(json)) return;
        GraphConversationLink? link;
        try { link = JsonSerializer.Deserialize<GraphConversationLink>(json); }
        catch (JsonException) { return; }
        if (link is null || !GraphProjects.TryGetValue(link.ProjectId, out var workspace)) return;
        EventHandler<SessionEvent> handler = (_, value) =>
        {
            if (value is not SessionEvent.MessageFinished message || message.FinalMessage.Role is not (MessageRole.User or MessageRole.Assistant)) return;
            var text = string.Join(Environment.NewLine, message.FinalMessage.Blocks
                .OfType<Fufucode.App.Abstractions.TextBlock>().Select(block => block.Text));
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                ((GraphProjectService)workspace.Service).RecordSessionMessage(link.TicketId, link.ModuleId,
                    session.Session.Id, message.MessageId,
                    message.FinalMessage.Role == MessageRole.User ? "user" : "assistant", text);
            }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Graph correspondence: " + error.Message); }
        };
        session.Chat.Event += handler;
        GraphChatSubscriptions[session.Session.Id] = (session.Chat, handler);
    }

    internal void ApplyWorkModeLayout(AppPage page)
    {
        if (page is not (AppPage.Chat or AppPage.Graph)) return;
        var project = GraphEntryPending ? null : Workspace?.Service.ReadSnapshot().ProjectId ?? _shell.Host?.Current.Project.Id;
        if (project is null)
        {
            LastWorkMode = page;
            _shell.RenderDockPages();
            _shell.RefreshWorkModeSurfaces();
            return;
        }
        var metadata = new DesktopMetadataStore(GraphLayout);
        if (ModeLayoutProject == project && LastWorkMode == page) return;
        SaveWorkModeLayout();
        var key = "workspace-mode-layout:" + project + ":" + page;
        var saved = _modeLayouts.GetValueOrDefault(key) ?? metadata?.GetPreference(key);
        _shell.DockLayout = WorkbenchLayoutState.Restore(saved ?? _shell.DockLayout.Serialize(), _shell.WorkbenchPages.KnownPageIds);
        if (saved is null)
        {
            if (page == AppPage.Graph && GraphEnabled)
            {
                _shell.DockLayout.Open("overview", DockZone.Left);
                _shell.DockLayout.Open("graph-properties", DockZone.Right);
                _shell.DockLayout.Open("graph-history", DockZone.Bottom);
            }
            else
                foreach (var id in GraphPanelSlots.Keys) _shell.DockLayout.Close(id);
        }
        ModeLayoutProject = project;
        LastWorkMode = page;
        _shell.RenderDockPages();
        _shell.RefreshWorkModeSurfaces();
    }

    internal void SaveWorkModeLayout()
    {
        if (ModeLayoutProject is null || GraphEntryPending) return;
        var key = "workspace-mode-layout:" + ModeLayoutProject + ":" + LastWorkMode;
        _modeLayouts[key] = _shell.DockLayout.Serialize();
        new DesktopMetadataStore(GraphLayout).SetPreference(key, _modeLayouts[key]);
    }

    internal void RegisterGraphActions()
    {
        _shell.Register("workspace.mode", "切换 Chat / Graph", "工作模式", "F6", "切换主内容视图",
            () => _shell.NavigateWorkspaceAsync(_shell.WorkMode == AppPage.Graph ? AppPage.Chat : AppPage.Graph),
            () => !GraphEnabled ? "Graph 模式已停用" : _shell.ViewModel is null ? "请先打开项目" : null,
            hideWhenUnavailable: true);
        _shell.Register("graph", "Graph 项目地图", "工作模式", "", "打开项目地图",
            () => _shell.NavigateWorkspaceAsync(AppPage.Graph), () => GraphEnabled ? null : "Graph 模式已停用", true);
        foreach (var (actionId, pageId, title) in new[]
        {
            ("graph.properties", "graph-properties", "模块属性"),
            ("graph.tickets", "graph-tickets", "邮件"),
            ("graph.history", "graph-history", "结构历史"),
            ("graph.minimap", "graph-minimap", "极简 Graph")
        })
            _shell.Register(actionId, title, "Graph", "", title, () =>
            {
                _shell.OpenDockPage(pageId, pageId == "graph-history" ? DockZone.Bottom : DockZone.Right);
                return Task.CompletedTask;
            }, () => GraphEnabled && Workspace is not null ? null : "Graph 模式未启用", true);
        _shell.Register("graph.resume-lead", "核查后恢复项目负责人", "Graph", "", "在核查未知影响后建立新的负责人复核回合", async () =>
        {
            var service = Workspace?.Service as GraphProjectService ?? throw new InvalidOperationException("项目未打开。");
            if (await ApproveGraphDevelopmentAsync("恢复项目负责人", "请先核查上次负责人运行的未知副作用。此操作建立新的复核回合，不重放原未知运行。"))
                service.ResumeLeadCycle(service.ReadSnapshot().ProjectPath);
        }, () => GraphEnabled && Workspace is not null ? null : "Graph 模式未启用", true);
        _shell.Register("graph.sidechat", "项目侧聊", "Graph", "", "打开侧聊",
            StartGraphSideChatAsync,
            () => GraphEnabled ? null : "Graph 模式已停用", true);
    }

    internal void EnsureGraphProject(string path)
    {
        var full = Path.GetFullPath(path);
        var metadata = new DesktopMetadataStore(GraphLayout);
        var project = metadata.GetOrCreateProject(full);
        if (!GraphProjects.TryGetValue(project.Id, out var workspace))
        {
            var runtime = new GraphProjectRuntime(
                GraphLayout,
                project.Id,
                full,
                attachApproval: async chat => await Dispatcher.UIThread.InvokeAsync<IDisposable?>(() =>
                {
                    var dialogs = new ExtensionUiDialogHost(_shell.Window);
                    dialogs.Attach(chat);
                    return new GraphApprovalLease(dialogs);
                }),
                sessionInUse: id => _shell.SideChat.Session?.Session.Id == id ||
                    SessionWindowRegistry.TryGetOwner(id, out _, out _));
            var service = runtime.Service;
            if (service.ReadOptions().Enabled != GraphEnabled)
                service.SaveOptionsAsync(service.ReadOptions() with { Enabled = GraphEnabled }).GetAwaiter().GetResult();
            InitializeGraphDevelopment(runtime);
            // 仅在真正进入 Graph 页或打开某个 Graph 停靠面板时才创建 ViewModel 与画布控件，
            // 避免停留在 Chat 模式时预构建两份 GraphCanvas 与整套属性/邮件/历史视图。
            GraphWorkspaceViewModel CreateModel()
            {
                var model = new GraphWorkspaceViewModel(service, runtime);
                model.RevealPanelRequested += page => Dispatcher.UIThread.Post(() =>
                {
                    if (Workspace is not { HasModel: true } current || !ReferenceEquals(current.Model, model)) return;
                    if (page == "graph") { _ = _shell.NavigateWorkspaceAsync(AppPage.Graph); return; }
                    _shell.OpenDockPage(page, page == "graph-history" ? DockZone.Bottom : DockZone.Right);
                });
                model.OpenChatRequested += async (module, ticket, context) =>
                {
                    try { await OpenGraphChatAsync(module, ticket, context); }
                    catch (Exception error) { _shell.ViewModel?.Timeline.AddNotification("打开关联会话失败：" + error.Message); }
                };
                return model;
            }
            workspace = new(runtime, CreateModel, model => new GraphPageView(model, GraphCommandBar));
            GraphProjects.TryAdd(project.Id, workspace);
            service.Changed += () => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(Workspace?.Service, service)) _shell.RefreshIsland();
            });
        }
        metadata.SetPreference("workspace-graph:" + project.Id, "created");
        Workspace = workspace;
        GraphMainHost.Child = GraphMainHost.IsAttachedToVisualTree() ? workspace.Main : null;
        RegisterGraphPanels();
        foreach (var pair in GraphPanelSlots)
        {
            pair.Value.Child = pair.Value.IsAttachedToVisualTree() ? workspace.GetOrCreatePanel(pair.Key) : null;
            _shell.WorkbenchPages.SetEnabled(pair.Key, GraphEnabled, _ => { });
        }
        if (_shell.ViewModel is { } vm) AttachGraphSettings(vm);
    }

    private void RegisterGraphPanels()
    {
        if (GraphPanelSlots.Count != 0) return;
        foreach (var (id, title, glyph) in new[]
        {
            ("graph-properties", "属性", "Info"), ("graph-tickets", "邮件", "Document"),
            ("graph-history", "历史", "History"),
            ("graph-minimap", "Graph", "Branch")
        })
        {
            var panelId = id;
            var slot = new Border();
            slot.AttachedToVisualTree += (_, _) =>
            {
                if (Workspace is { } workspace && slot.Child is null)
                    slot.Child = workspace.GetOrCreatePanel(panelId);
            };
            GraphPanelSlots[panelId] = slot;
            _shell.WorkbenchPages.RegisterOptional(panelId, title, glyph, "autodev", () => slot, _ => { });
        }
    }

    private void AttachGraphSettings(MainViewModel vm)
    {
        if (Workspace is not { } workspace) return;
        var settings = new GraphSettingsView(workspace.Service, _shell.Host?.Manager.Settings ?? ProjectOnlyManager?.Settings ?? _shell.EffectiveSettingsStore);
        settings.ModelsRequested += () => vm.Settings.SelectCategory("models");
        settings.Applied += async options =>
        {
            var store = _shell.Host?.Manager.Settings ?? ProjectOnlyManager?.Settings ?? _shell.EffectiveSettingsStore;
            store.Update(current => current with { GraphEnabled = options.Enabled });
            await Task.WhenAll(GraphProjects.Values.Select(project =>
                project.Service.SaveOptionsAsync(ReferenceEquals(project, workspace) ? options :
                    project.Service.ReadOptions() with { Enabled = options.Enabled })));
            if (!options.Enabled)
            {
                SaveWorkModeLayout();
                _shell.SettingsReturnPage = AppPage.Chat;
                if (vm.IsGraphPage) await _shell.NavigateWorkspaceAsync(AppPage.Chat);
                foreach (var id in GraphPanelSlots.Keys)
                {
                    _shell.CloseDockPage(id);
                    _shell.WorkbenchPages.SetEnabled(id, false, _ => { });
                }
            }
            else
                foreach (var id in GraphPanelSlots.Keys) _shell.WorkbenchPages.SetEnabled(id, true, _ => { });
            _shell.Customization?.NotifyPagesChanged();
            _shell.Actions.RefreshCapabilities();
            if (_shell.Customization is not null) _shell.Appearance.BuildActionSurfaces(_shell.Customization.Current);
            _shell.RenderDockPages();
        };
        vm.Settings.GraphSettingsContent = settings;
    }

    internal async Task StartGraphSideChatAsync()
    {
        if (!GraphEnabled) throw new InvalidOperationException("Graph 模式已停用。");
        var workspace = Workspace ?? throw new InvalidOperationException("尚未打开项目。");
        var returnToGraph = _shell.ViewModel?.IsGraphPage == true;
        await EnsureChatHostAsync();
        if (_shell.SideChat.Session is null)
        {
            await _shell.SideChat.StartSideChatAsync();
            if (_shell.SideChat.Session is { } session && ReferenceEquals(workspace, Workspace))
            {
                var module = workspace.Model.SelectedModuleId;
                var ticket = workspace.Model.SelectedTicketId;
                if (ticket is not null) workspace.Service.LinkSession(ticket, session.Session.Id);
                _shell.Host!.Manager.Metadata.SetPreference("graph-session-link:" + session.Session.Id,
                    JsonSerializer.Serialize(new GraphConversationLink(workspace.Model.Snapshot.ProjectId, module, ticket)));
                AttachGraphConversation(session, main: false);
                if (_shell.SideChat.Page.DataContext is MainViewModel side)
                    await AttachGraphContextAsync(side.Input, session.Session.Id, workspace.Model.Snapshot.Revision,
                        workspace.Service.BuildContext(module, ticket, workspace.Model.Snapshot.IsHistorical ? workspace.Model.Snapshot.Revision : null));
            }
        }
        if (returnToGraph) await _shell.NavigateWorkspaceAsync(AppPage.Graph);
        _shell.OpenDockPage("sidechat", DockZone.Right);
    }

    private async Task AttachGraphContextAsync(InputViewModel input, string sessionId, long revision, string context)
    {
        var directory = Path.Combine(GraphLayout.Root, "graph-context", sessionId);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "项目地图-v" + revision + ".json");
        await File.WriteAllTextAsync(file, context);
        input.AddAttachment(new AttachedFile(file, context), insertReference: false);
    }

    internal void RestoreGraphDraft(InputViewModel input, string sessionId)
    {
        if (new DesktopMetadataStore(GraphLayout).GetPreference("graph-session-link:" + sessionId) is null) return;
        var draft = AttachmentPresentation.Parse(input.DraftText);
        if (draft.Files.Count == 0) return;
        input.DraftText = draft.Body;
        foreach (var file in draft.Files) input.AddAttachment(file, insertReference: false);
    }

    private async Task EnsureChatHostAsync()
    {
        if (_shell.Options.Mode == AppSessionMode.Real && _shell.Host is null)
            await _shell.BootstrapRealAsync();
        if (_shell.Options.Mode == AppSessionMode.Real && _shell.Host is null)
            throw new InvalidOperationException("会话尚未打开，请检查启动错误。");
    }

    private async Task OpenGraphChatAsync(string? moduleId, string? ticketId, string context)
    {
        if (_shell.IsClosed || _shell.Switching || _shell.Restarting) return;
        if (!GraphEnabled) throw new InvalidOperationException("Graph 模式已停用。");
        if (_shell.ViewModel?.Input.IsTurnActive == true) throw new InvalidOperationException("当前聊天仍在运行，请先停止或等待结束。");
        if (!await _shell.ConfirmLeaveSettingsAsync()) return;
        var workspace = Workspace ?? throw new InvalidOperationException("尚未打开项目。");
        var snapshot = workspace.Service.ReadSnapshot();
        var metadata = new DesktopMetadataStore(GraphLayout);
        var ticket = snapshot.Tickets.FirstOrDefault(item => item.Id == ticketId);
        var projectDiscussion = ticketId is null && moduleId is null;
        var key = projectDiscussion ? "graph-project-lead-session:" + snapshot.ProjectId : "graph-module-session:" + snapshot.ProjectId + ":" + moduleId;
        var linked = ticketId is not null ? ticket?.SessionId : metadata.GetPreference(key);
        if (!string.IsNullOrEmpty(linked) && metadata.GetSession(linked).ProjectId != snapshot.ProjectId)
            throw new InvalidOperationException("关联会话与项目身份不一致。");
        var name = projectDiscussion ? "项目负责人" : ticket?.Title ?? snapshot.Modules.FirstOrDefault(item => item.Id == moduleId)?.Name ?? "项目讨论";
        _shell.Switching = true;
        try
        {
            if (_shell.Host is null)
            {
                // Explicitly create or resume the associated conversation, never rename a recent ordinary Chat.
                var previousOptions = _shell.Options;
                _shell.Options = _shell.Options with { SessionId = linked, NewSession = linked is null };
                try { await EnsureChatHostAsync(); }
                finally { _shell.Options = _shell.Options with { SessionId = previousOptions.SessionId, NewSession = previousOptions.NewSession }; }
                if (linked is null) await _shell.Host!.RenameCurrentAsync("Graph / " + name);
            }
            else
            {
                var host = _shell.Host;
                if (_shell.ViewModel is { } previous) host.SaveDraft(previous.Input.ComposePrompt());
                _shell.DraftDebounce?.Stop();
                var previousId = host.Current.Session.Id;
                await ProjectTrustFlow.RunAsync(async () =>
                {
                    if (linked is not null) await host.SwitchToAsync(linked, _shell.BootstrapCts.Token);
                    else await host.NewSessionAsync("Graph / " + name, _shell.BootstrapCts.Token);
                    return true;
                }, _shell.AskTrustAsync, (status, decision) => RealSessionHost.SaveTrustDecision(_shell.Options, status, decision));
                Integration.SessionWindowRegistry.TryUnregisterOwner(previousId, _shell.Owner);
                Integration.SessionWindowRegistry.RegisterOwner(host.Current.Session.Id, host, _shell.Owner);
            }
            if (_shell.IsClosed || !ReferenceEquals(workspace, Workspace)) return;
            var current = _shell.Host ?? throw new InvalidOperationException("关联会话未打开。");
            var id = current.Current.Session.Id;
            if (ticketId is not null) workspace.Service.LinkSession(ticketId, id);
            else metadata.SetPreference(key, id);
            metadata.SetPreference("graph-session-link:" + id,
                JsonSerializer.Serialize(new GraphConversationLink(snapshot.ProjectId, moduleId, ticketId)));
            await _shell.AttachRealSessionLoadedAsync();
            SessionPresence.MarkEstablished(metadata, id);
            // A restored draft is the user's work; only a new conversation receives the initial context.
            if (linked is null && _shell.ViewModel is { } target)
                await AttachGraphContextAsync(target.Input, id, snapshot.Revision, context);
            await _shell.NavigateWorkspaceAsync(AppPage.Chat);
            _shell.OpenDockPage("graph-minimap", DockZone.Right);
            _shell.ChatPage.Input.Focus();
            _shell.Sessions.RefreshSessionList();
        }
        finally { _shell.Switching = false; }
    }

    internal async Task OpenProjectGraphAsync(string path)
    {
        if (!GraphEnabled) throw new InvalidOperationException("Graph 模式已停用。");
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        if (_shell.ViewModel?.Input.IsTurnActive == true) throw new InvalidOperationException("请先停止当前聊天。");
        if (!await _shell.ConfirmLeaveSettingsAsync()) return;
        var workspacePool=Fufucode.Core.Backend.WorkspacePool.For(GraphLayout.Root);
        if(!Program.SelfTestMode && OperatingSystem.IsWindows() && !workspacePool.Support.Supported && !workspacePool.Options.DeclinedDevDrive) await Views.WorkspaceSetupDialog.Show(_shell.Window,GraphLayout);
        SaveWorkModeLayout();
        var manager = new PersistentSessionManager(GraphLayout);
        manager.Metadata.GetOrCreateProject(full);
        EnsureGraphProject(full);
        GraphEntryPending = false;
        if (_shell.Host is { } old)
        {
            if (_shell.ViewModel is { } previous) old.SaveDraft(previous.Input.ComposePrompt());
            _shell.DraftDebounce?.Stop();
            await _shell.SideChat.CloseSideChatAsync();
            Integration.SessionWindowRegistry.TryUnregisterOwner(old.Current.Session.Id, _shell.Owner);
            _shell.DialogHost?.Detach();
            foreach (var subscription in GraphChatSubscriptions.Values) subscription.Session.Event -= subscription.Handler;
            GraphChatSubscriptions.Clear();
            _shell.BackgroundHosts.Add(old);
            _shell.Host = null;
        }
        _shell.Options = _shell.Options with { ProjectPath = full, SessionId = null };
        ProjectOnlyManager = manager;
        var callbacks = new SidebarViewModel.Callbacks(async id =>
        {
            _shell.Options = _shell.Options with { SessionId = id };
            await _shell.BootstrapRealAsync();
        }, NewWorkspaceAsync, _ => Task.CompletedTask, full, Path.GetFileName(full), string.Empty,
            SwitchProjectRequested: _shell.SwitchProjectAsync, OpenProjectRequested: _shell.OpenProjectAsync,
            RecentProjects: ProjectPreferences.LoadRecent(manager.Metadata)
                .Where(candidate => !ProjectArchive.IsArchivedPath(manager.Metadata, candidate) &&
                    !ScratchWorkspace.Matches(GraphLayout, candidate)).ToArray());
        _shell.AttachSession(new UnopenedChatSession(), [], callbacks, initialPage: AppPage.Graph);
        if (!GraphEnabled) { await _shell.BootstrapRealAsync(); return; }
        ProjectPreferences.RecordOpened(ProjectOnlyManager.Metadata, full);
        _shell.HideStartupOverlay();
        _shell.StartupPickProject.IsVisible = false;
        LastWorkMode = AppPage.Graph;
        Program.Startup?.FinishAfterRender();
    }

    private sealed class GraphApprovalLease(ExtensionUiDialogHost host) : IDisposable
    {
        public void Dispose() => Dispatcher.UIThread.Post(host.Detach);
    }

    internal bool GraphEntryPending { get; set; }
    internal Border GraphEntryHost { get; } = new();
    internal string? CurrentWorkProjectId => GraphEntryPending ? null :
        _shell.WorkMode == AppPage.Graph ? Workspace?.Service.ReadSnapshot().ProjectId : _shell.Host?.Current.Project.Id;

    internal bool HasProjectGraph(ProjectRecord project) => GraphProjects.ContainsKey(project.Id) ||
        _shell.SessionsOverview.MetadataOrMock().GetPreference("workspace-graph:" + project.Id) == "created" ||
        File.Exists(RebirthPaths.Database(GraphLayout.Root, project.Path));

    internal Task NewWorkspaceAsync() => _shell.WorkMode == AppPage.Graph ? NewGraphAsync() : _shell.NewChatAsync();

    internal async Task NewGraphAsync()
    {
        if (!GraphEnabled || _shell.Switching || _shell.Restarting || _shell.IsClosed || _shell.ViewModel?.Input.IsTurnActive == true) return;
        if (!await _shell.ConfirmLeaveSettingsAsync()) return;
        if (!GraphEntryPending) SaveWorkModeLayout();
        if (_shell.Host is not null && _shell.ViewModel is { } previous) _shell.Host.SaveDraft(previous.Input.ComposePrompt());
        GraphEntryPending = true;
        ModeLayoutProject = null;
        _shell.SettingsReturnPage = AppPage.Graph;
        LastWorkMode = AppPage.Graph;
        _shell.DockLayout = new();
        ProjectOnlyManager ??= new PersistentSessionManager(GraphLayout);
        BuildGraphEntry();
        if (_shell.ViewModel is { } vm) vm.CurrentPage = AppPage.Graph;
        _shell.UpdatePageHost();
        _shell.RenderDockPages();
        _shell.RefreshWorkModeSurfaces();
        _shell.RefreshIsland();
    }

    private void BuildGraphEntry()
    {
        var picker = new Button { Content = "选择所属项目", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(picker, "graph-project-picker");
        var menu = new MenuFlyout();
        foreach (var project in _shell.SessionsOverview.Projects())
        {
            var selected = project;
            var item = new MenuItem { Header = _shell.SessionsOverview.Organization().Project(project).Name };
            item.Click += async (_, _) => await _shell.SwitchProjectAsync(selected.Path);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var folder = new MenuItem { Header = "选择项目文件夹…" };
        folder.Click += async (_, _) => await _shell.OpenProjectAsync();
        menu.Items.Add(folder);
        picker.Flyout = menu;
        var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(cancel, "graph-entry-cancel");
        cancel.Click += async (_, _) => await CancelGraphEntryAsync();
        GraphEntryHost.Child = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(32), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new Avalonia.Controls.TextBlock { Text = "新建图", FontSize = 24 }, picker, cancel }
        };
    }

    private async Task CancelGraphEntryAsync()
    {
        if (!GraphEntryPending) return;
        GraphEntryPending = false;
        if (Workspace is not null)
        {
            GraphMainHost.Child = Workspace.Main;
            _shell.UpdatePageHost();
            ApplyWorkModeLayout(AppPage.Graph);
        }
        else if (_shell.Host is not null) await _shell.NavigateWorkspaceAsync(AppPage.Chat);
        else
        {
            GraphEntryPending = true;
            return;
        }
        _shell.RenderDockPages();
        _shell.RefreshWorkModeSurfaces();
    }

    internal Task NewWorkspaceForTestingAsync() => NewWorkspaceAsync();
    internal Task CancelGraphEntryForTestingAsync() => CancelGraphEntryAsync();
    internal bool GraphEntryPendingForTesting => GraphEntryPending;

    private void InitializeGraphDevelopment(GraphProjectRuntime runtime)
    {
        var service = runtime.Service;
        var projectPath = service.ReadSnapshot().ProjectPath;
        var validationPolicy = Task.Run(() => GraphProjectRuntime.LoadRepositoryValidationPolicyOrStrictAsync(projectPath))
            .GetAwaiter().GetResult();
        runtime.AttachHost(
            permission => AuthorizeGraphValidationAsync(permission),
            validationPolicy: validationPolicy,
            publicationGate: permission => service.ReadOptions().AutoPublish && (permission.TargetReference is "refs/heads/main" or "refs/heads/master")
                ? Task.FromResult(true)
                : ApproveGraphDevelopmentAsync("批准发布到用户主分支", JsonSerializer.Serialize(permission)),
            enableCoordinator: true,
            allowPublication: true,
            attachRecoveryProbe: true);
        _shell.Window.Closed += (_, _) => runtime.StopCoordinator();
    }

    private Task<bool> AuthorizeGraphValidationAsync(ManagedValidationPermission permission)
    {
        static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
        var command = Quote(permission.Executable) + " " + string.Join(" ", System.Linq.Enumerable.Select(permission.Arguments, Quote));
        var policy = new Fufucode.Core.Security.SecurityPolicyStore(GraphLayout.Root).Current;
        var decision = Fufucode.Core.Security.SecurityPolicyEvaluator.EvaluateCommand(command, policy);
        return decision.Action switch
        {
            Fufucode.Core.Security.SecurityAction.Allow => Task.FromResult(true),
            Fufucode.Core.Security.SecurityAction.Deny => Task.FromResult(false),
            _ => ApproveGraphDevelopmentAsync("批准受保护的验证命令", JsonSerializer.Serialize(permission))
        };
    }

    private async Task<bool> ApproveGraphDevelopmentAsync(string title, string fullRequest)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => ApproveGraphDevelopmentAsync(title, fullRequest));
        if (_shell.IsClosed || !_shell.Window.IsVisible) return false;
        var approve = new Button { Content = "批准此次操作" };
        var reject = new Button { Content = "拒绝", IsCancel = true };
        var dialog = new Window
        {
            Title = title, Width = 760, Height = 600, MinWidth = 480, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(16),
                Children =
                {
                    new TextBox { Text = fullRequest, IsReadOnly = true, AcceptsReturn = true,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
                        HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0),
                        Children = { reject, approve } }
                }
            }
        };
        Grid.SetRow(((Grid)dialog.Content).Children[1], 1);
        approve.Click += (_, _) => dialog.Close(true);
        reject.Click += (_, _) => dialog.Close(false);
        // Closing either owner or dialog never counts as approval; failure to show also denies.
        EventHandler ownerClosed = (_, _) => dialog.Close(false);
        _shell.Window.Closed += ownerClosed;
        try { return await dialog.ShowDialog<bool>(_shell.Window); }
        catch (InvalidOperationException) { return false; }
        finally { _shell.Window.Closed -= ownerClosed; }
    }
}
