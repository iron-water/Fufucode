using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.App.Views;

/// <summary>侧边对话：在主会话旁开一个临时会话，可关闭或提升为正式会话。</summary>
internal sealed class SideChatModule(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal Control SideChatHostForTesting => _sideChatHost;
    internal RemoteAppSession? Session { get; set; }
    private Views.ChatPage? _page;
    private Grid? _sideChatGrid;
    internal bool HasPage => _page is not null;
    internal Views.ChatPage Page => EnsurePage();
    internal ExtensionUiDialogHost? DialogHost { get; set; }
    private IDisposable? _sideExtensionUiWiring;
    private string? _sideProject;
    private Button _sideStart = null!;
    private TextBlock _sideStatus = null!;
    private StackPanel _sideEmpty = null!;
    private bool _sideStarting;
    private Mock.MockChatSession? _sideMock;
    private readonly Border _sideChatHost = new();
    private Border? _sideChatDockSlot;

    private Views.ChatPage EnsurePage()
    {
        if (_page is not null) return _page;
        var page = new Views.ChatPage { DataContext = null, IsVisible = false };
        _page = page;
        if (_sideChatGrid is not null && !_sideChatGrid.Children.Contains(page))
            _sideChatGrid.Children.Insert(0, page);
        return page;
    }

    internal Control CreateSideChatHost()
    {
        _sideStart = new Button { Content = "新建侧聊", HorizontalAlignment = HorizontalAlignment.Left };
        _sideStatus = new TextBlock { Text = "尚无侧聊", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _sideEmpty = new StackPanel { Margin = new Avalonia.Thickness(12), Spacing = 12, Children = { _sideStatus, _sideStart } };
        _sideStart.Click += async (_, _) =>
        {
            try
            {
                if (_shell.WorkMode == AppPage.Graph) await _shell.StartGraphSideChatAsync();
                else await StartSideChatAsync();
            }
            catch (Exception error) { _sideStatus.Text = "启动失败：" + error.Message; }
        };
        // 延迟创建第二份 ChatPage：未打开侧聊时不构建整棵聊天视图树。
        _sideChatGrid = new Grid { Children = { _sideEmpty } };
        if (_page is { } existing) _sideChatGrid.Children.Insert(0, existing);
        _sideChatHost.Child = _sideChatGrid;
        // 通用功能页只承载同一业务控件；移栏、隐藏和浮动不另建会话。
        _sideChatDockSlot = new Border { Child = _sideChatHost };
        return _sideChatDockSlot;
    }
    internal async Task StartSideChatAsync()
    {
        if (_sideStarting) return;
        if (_shell.Options.Mode == AppSessionMode.Real && _shell.Host is null) throw new InvalidOperationException("主会话尚未就绪");
        if ((_page?.DataContext as MainViewModel)?.Input.IsTurnActive == true) throw new InvalidOperationException("请先停止或等待侧聊结束");
        _sideStarting = true; _sideStart.IsEnabled = false;
        try
        {
            await CloseSideChatAsync();
            _sideStatus.Text = "正在创建侧聊…";
            if (_shell.Host is null)
            {
                _sideMock = new Mock.MockChatSession();
                var vm = new MainViewModel(_sideMock, new AvaloniaClipboardService(), new DispatcherRefreshScheduler(TimeSpan.FromMilliseconds(33)));
                vm.Input.Steering = _sideMock;
                vm.Commands.Detach();
                Page.DataContext = vm;
                await _sideMock.ConnectAsync();
                Page.ApplyAppearance(_shell.Customization.Current);
            }
            else
            {
                var host = _shell.Host;
                var session = await host.CreateSideSessionAsync("侧聊");
                if (_shell.IsClosed || !ReferenceEquals(host, _shell.Host)) { await LiveSessionPool.ReleaseAsync(host.Manager, session); return; }
                Session = session;
                AttachSideSession(session);
            }
            _sideEmpty.IsVisible = false; Page.IsVisible = true;
            Page.AttachWorkbenchActions(_shell.Actions);
            var menu = new MenuFlyout();
            var create = new MenuItem { Header = "新建侧聊" };
            create.Click += async (_, _) =>
            {
                try { await StartSideChatAsync(); }
                catch (Exception error) { Page.ReportActionError(error.Message); }
            };
            menu.Items.Add(create);
            var promote = new MenuItem { Header = "转到主聊天" };
            Avalonia.Automation.AutomationProperties.SetAutomationId(promote, "sidechat-promote");
            promote.Click += async (_, _) =>
            {
                try { await PromoteSideChatAsync(); }
                catch (Exception error) { Page.ReportActionError(error.Message); }
            };
            menu.Items.Add(promote);
            Page.SetHeaderMenu(menu);
            _shell.OpenDockPage("sidechat", DockZone.Right);
        }
        finally { _sideStarting = false; _sideStart.IsEnabled = true; }
    }
    internal void AttachSideSession(RemoteAppSession session)
    {
        DialogHost?.Detach();
        _sideProject = session.Project.Path;
        MainViewModel vm = null!;
        var callbacks = new SidebarViewModel.Callbacks(_ => Task.CompletedTask, StartSideChatAsync, async name =>
        {
            await session.RenameAsync(name);
            vm.Sidebar.UpdateSessions([new SessionItemViewModel(name, "侧聊", session.Session.Id, true)], session.Session.Id, name);
        }, session.Project.Path, session.Session.Name ?? "侧聊", session.Session.Id);
        vm = new MainViewModel(session.Chat, new AvaloniaClipboardService(), new DispatcherRefreshScheduler(TimeSpan.FromMilliseconds(33)),
            [new SessionItemViewModel(session.Session.Name ?? "侧聊", "侧聊", session.Session.Id, true)], callbacks);
        vm.Input.Steering = new RealPromptSteering(session.Coordinator);
        vm.Settings.Customization = _shell.Customization;
        if (_shell.ViewModel?.Settings.AttachedContext is { } context)
            vm.Settings.Attach(context with
            {
                CurrentModel = () => session.Chat.CurrentModel,
                QueryModels = ct => session.Coordinator.QueryAvailableModelsAsync(ct),
                IsTurnActive = () => vm.Input.IsTurnActive,
                SetModel = (provider, model, ct) => session.Coordinator.SetModelAsync(provider, model, ct),
                SetThinkingLevel = (level, ct) => session.Coordinator.SetThinkingLevelAsync(level, ct),
                QueryThinkingLevels = ct => session.Coordinator.QueryThinkingLevelsAsync(ct),
                QueryState = ct => session.Coordinator.QueryStateAsync(ct),
                RestartSession = null,
                ModelApplied = model => vm.StatusBar.SetModelOverride(model),
                UsesEndpointModelIds = session.Session.Backend == BackendId.NativeCSharp
            });
        Page.DataContext = vm;
        _sideEmpty.IsVisible = false; Page.IsVisible = true;
        vm.Input.IdentityContext = _shell.ViewModel?.Input.IdentityContext ?? "";
        vm.Input.DraftText = _shell.Host?.Manager.Metadata.GetDraft(session.Session.Id) ?? "";
        _shell.RestoreGraphDraft(vm.Input, session.Session.Id);
        vm.Timeline.LoadHistory(MessageBlockMapper.MapTranscript(session.History.CurrentBranchMessages, session.Chat.CurrentModel));
        Page.ApplyAppearance(_shell.Customization.Current);
        if (_shell.Host is not null)
            vm.Commands.Attach(new CommandCatalog(session.Coordinator),
                command => { vm.Input.ApplyExternalText(command.Invocation); Page.Input.Focus(); });
        DialogHost = new ExtensionUiDialogHost(_shell.Window);
        DialogHost.Attach(session.Chat);
        _sideExtensionUiWiring = SessionUiWiring.AttachExtensionUi(session.Chat, vm.Timeline, vm.Input, vm.StatusBar, _ => { });
        _shell.AttachGraphConversation(session, main: false);
    }

    internal async Task PromoteSideChatAsync()
    {
        if (_shell.IsClosed || _shell.Switching || _shell.Restarting || Session is not { } side || _shell.Host is not { } host) return;
        if (_shell.ViewModel?.Input.IsTurnActive == true || (_page?.DataContext as MainViewModel)?.Input.IsTurnActive == true)
            throw new InvalidOperationException("请先停止或等待当前聊天结束。");
        if (!await _shell.ConfirmLeaveSettingsAsync()) return;
        _shell.Switching = true;
        try
        {
            if (_shell.ViewModel is { } previous) host.SaveDraft(previous.Input.ComposePrompt());
            if (_page?.DataContext is MainViewModel sideVm)
                host.Manager.Metadata.SetDraft(side.Session.Id, sideVm.Input.ComposePrompt());
            _shell.DraftDebounce?.Stop();
            var previousId = host.Current.Session.Id;
            await host.AdoptSessionAsync(side);
            await CloseSideChatAsync(releaseSession: false);
            Integration.SessionWindowRegistry.RegisterOwner(side.Session.Id, host, _shell.Owner);
            await _shell.AttachRealSessionLoadedAsync();
            await _shell.NavigateWorkspaceAsync(AppPage.Chat);
            if (host.Manager.Metadata.GetPreference("graph-session-link:" + side.Session.Id) is not null)
                _shell.OpenDockPage("graph-minimap", DockZone.Right);
            _shell.ChatPage.Input.Focus();
            Integration.SessionChangeBus.Publish(_shell.Window);
        }
        finally { _shell.Switching = false; }
    }

    internal async Task CloseSideChatAsync(bool releaseSession = true)
    {
        if (Session is { } linked) _shell.DetachGraphConversation(linked.Session.Id);
        DialogHost?.Detach(); DialogHost = null;
        _sideExtensionUiWiring?.Dispose(); _sideExtensionUiWiring = null;
        if (_page is { } page)
        {
            if (page.DataContext is MainViewModel vm)
            {
                if (Session is { } current && _shell.Host is { } host) host.Manager.Metadata.SetDraft(current.Session.Id, vm.Input.ComposePrompt());
                // 侧聊换会话/关闭：解除旧时间线的会话订阅与工具组订阅，避免旧会话继续驱动。
                vm.Input.Dispose();
                vm.Timeline.Dispose();
                vm.WorkspacePanel.Dispose(); vm.Sidebar.Dispose();
            }
            page.DataContext = null;
            page.IsVisible = false;
            _sideChatGrid?.Children.Remove(page);
            _page = null;
        }
        _sideEmpty.IsVisible = true; _sideStatus.Text = "尚无侧聊";
        if (_sideMock is { } mock) { _sideMock = null; await mock.StopAsync(); }
        if (Session is { } session)
        {
            Session = null;
            if (releaseSession)
            {
                if (_shell.Host is { } hostForRelease) await LiveSessionPool.ReleaseAsync(hostForRelease.Manager, session);
                else await session.DisposeAsync();
            }
        }
        _sideProject = null;
    }
}
