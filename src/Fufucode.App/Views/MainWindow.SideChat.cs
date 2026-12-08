using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.App;

public partial class MainWindow
{
    private RemoteAppSession? _sideSession;
    private readonly Views.ChatPage _sideChatPage = new();
    private ExtensionUiDialogHost? _sideDialogHost;
    private IDisposable? _sideExtensionUiWiring;
    private string? _sideProject;
    private Button _sideStart = null!;
    private TextBlock _sideStatus = null!;
    private StackPanel _sideEmpty = null!;
    private bool _sideStarting;
    private Mock.MockChatSession? _sideMock;
    private readonly Border _sideChatHost = new();
    private Border? _sideChatDockSlot;
    private Control CreateSideChatHost()
    {
        _sideChatPage.DataContext = null;
        _sideStart = new Button { Content = "新建侧聊", HorizontalAlignment = HorizontalAlignment.Left };
        _sideStatus = new TextBlock { Text = "尚无侧聊", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _sideEmpty = new StackPanel { Margin = new Avalonia.Thickness(12), Spacing = 12, Children = { _sideStatus, _sideStart } };
        _sideChatPage.IsVisible = false;
        _sideStart.Click += async (_, _) =>
        {
            try
            {
                if (WorkMode == AppPage.Graph) await StartGraphSideChatAsync();
                else await StartSideChatAsync();
            }
            catch (Exception error) { _sideStatus.Text = "启动失败：" + error.Message; }
        };
        _sideChatHost.Child = new Grid { Children = { _sideChatPage, _sideEmpty } };
        // 通用功能页只承载同一业务控件；移栏、隐藏和浮动不另建会话。
        _sideChatDockSlot = new Border { Child = _sideChatHost };
        return _sideChatDockSlot;
    }
    private async Task StartSideChatAsync()
    {
        if (_sideStarting) return;
        if (_options.Mode == AppSessionMode.Real && _host is null) throw new InvalidOperationException("主会话尚未就绪");
        if ((_sideChatPage.DataContext as MainViewModel)?.Input.IsTurnActive == true) throw new InvalidOperationException("请先停止或等待侧聊结束");
        _sideStarting = true; _sideStart.IsEnabled = false;
        try
        {
            await CloseSideChatAsync();
            _sideStatus.Text = "正在创建侧聊…";
            if (_host is null)
            {
                _sideMock = new Mock.MockChatSession();
                var vm = new MainViewModel(_sideMock, new AvaloniaClipboardService(), new DispatcherRefreshScheduler(TimeSpan.FromMilliseconds(33)));
                vm.Input.Steering = _sideMock;
                vm.Extensions.AttachMock();
                _sideChatPage.DataContext = vm;
                await _sideMock.ConnectAsync();
                _sideChatPage.ApplyAppearance(_customization.Current);
            }
            else
            {
                var host = _host;
                var session = await host.CreateSideSessionAsync("侧聊");
                if (_closed || !ReferenceEquals(host, _host)) { await LiveSessionPool.ReleaseAsync(host.Manager, session); return; }
                _sideSession = session;
                AttachSideSession(session);
            }
            _sideEmpty.IsVisible = false; _sideChatPage.IsVisible = true;
            _sideChatPage.AttachWorkbenchActions(_actions);
            var menu = new MenuFlyout();
            var create = new MenuItem { Header = "新建侧聊" };
            create.Click += async (_, _) =>
            {
                try { await StartSideChatAsync(); }
                catch (Exception error) { _sideChatPage.ReportActionError(error.Message); }
            };
            menu.Items.Add(create);
            var promote = new MenuItem { Header = "转到主聊天" };
            Avalonia.Automation.AutomationProperties.SetAutomationId(promote, "sidechat-promote");
            promote.Click += async (_, _) =>
            {
                try { await PromoteSideChatAsync(); }
                catch (Exception error) { _sideChatPage.ReportActionError(error.Message); }
            };
            menu.Items.Add(promote);
            _sideChatPage.SetHeaderMenu(menu);
            OpenDockPage("sidechat", DockZone.Right);
        }
        finally { _sideStarting = false; _sideStart.IsEnabled = true; }
    }
    private void AttachSideSession(RemoteAppSession session)
    {
        _sideDialogHost?.Detach();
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
        vm.Settings.Customization = _customization;
        if (_vm?.Settings.AttachedContext is { } context)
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
        _sideChatPage.DataContext = vm;
        _sideEmpty.IsVisible = false; _sideChatPage.IsVisible = true;
        vm.Input.IdentityContext = _vm?.Input.IdentityContext ?? "";
        vm.Input.DraftText = _host?.Manager.Metadata.GetDraft(session.Session.Id) ?? "";
        RestoreGraphDraft(vm.Input, session.Session.Id);
        vm.Timeline.LoadHistory(MessageBlockMapper.MapTranscript(session.History.CurrentBranchMessages, session.Chat.CurrentModel));
        _sideChatPage.ApplyAppearance(_customization.Current);
        if (_host is { } host)
            vm.Extensions.AttachRealSession(new ExtensionCatalog(session.Coordinator, session.Project.Path, host.AgentDirectory), session.Chat,
                session.Project.Path, host.AgentDirectory, _ => StartSideChatAsync(), AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision), () => host.TrustStatus,
                command => { vm.Input.ApplyExternalText(command.Invocation); _sideChatPage.Input.Focus(); });
        _sideDialogHost = new ExtensionUiDialogHost(this);
        _sideDialogHost.Attach(session.Chat);
        _sideExtensionUiWiring = SessionUiWiring.AttachExtensionUi(session.Chat, vm.Timeline, vm.Input, vm.StatusBar, _ => { });
        AttachGraphConversation(session, main: false);
    }

    private async Task PromoteSideChatAsync()
    {
        if (_closed || _switching || _restarting || _sideSession is not { } side || _host is not { } host) return;
        if (_vm?.Input.IsTurnActive == true || (_sideChatPage.DataContext as MainViewModel)?.Input.IsTurnActive == true)
            throw new InvalidOperationException("请先停止或等待当前聊天结束。");
        if (!await ConfirmLeaveSettingsAsync()) return;
        _switching = true;
        try
        {
            if (_vm is { } previous) host.SaveDraft(previous.Input.ComposePrompt());
            if (_sideChatPage.DataContext is MainViewModel sideVm)
                host.Manager.Metadata.SetDraft(side.Session.Id, sideVm.Input.ComposePrompt());
            _draftDebounce?.Stop();
            var previousId = host.Current.Session.Id;
            await host.AdoptSessionAsync(side);
            await CloseSideChatAsync(releaseSession: false);
            Integration.SessionWindowRegistry.RegisterOwner(side.Session.Id, host, this);
            await AttachRealSessionLoadedAsync();
            await NavigateWorkspaceAsync(AppPage.Chat);
            if (host.Manager.Metadata.GetPreference("graph-session-link:" + side.Session.Id) is not null)
                OpenDockPage("graph-minimap", DockZone.Right);
            _chatPage.Input.Focus();
            Integration.SessionChangeBus.Publish(this);
        }
        finally { _switching = false; }
    }

    private async Task CloseSideChatAsync(bool releaseSession = true)
    {
        if (_sideSession is { } linked) DetachGraphConversation(linked.Session.Id);
        _sideDialogHost?.Detach(); _sideDialogHost = null;
        _sideExtensionUiWiring?.Dispose(); _sideExtensionUiWiring = null;
        if (_sideChatPage.DataContext is MainViewModel vm)
        {
            if (_sideSession is { } current && _host is { } host) host.Manager.Metadata.SetDraft(current.Session.Id, vm.Input.ComposePrompt());
            // 侧聊换会话/关闭：解除旧时间线的会话订阅与工具组订阅，避免旧会话继续驱动。
            vm.Input.Dispose();
            vm.Timeline.Dispose();
            vm.WorkspacePanel.Dispose(); vm.Sidebar.Dispose();
        }
        _sideChatPage.DataContext = null;
        _sideChatPage.IsVisible = false;
        _sideEmpty.IsVisible = true; _sideStatus.Text = "尚无侧聊";
        if (_sideMock is { } mock) { _sideMock = null; await mock.StopAsync(); }
        if (_sideSession is { } session)
        {
            _sideSession = null;
            if (releaseSession)
            {
                if (_host is { } hostForRelease) await LiveSessionPool.ReleaseAsync(hostForRelease.Manager, session);
                else await session.DisposeAsync();
            }
        }
        _sideProject = null;
    }
}
