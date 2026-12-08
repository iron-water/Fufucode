using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Fufucode.App.Abstractions;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Avalonia.VisualTree;

namespace Fufucode.App;

public partial class MainWindow : Window
{
    // M3.1：启动时可由最近项目解析或“选择项目”态补全；运行中切换项目整体替换。
    private AppOptions _options;
    private readonly CancellationTokenSource _bootstrapCts = new();
    private RealSessionHost? _host;
    private ExtensionUiDialogHost? _dialogHost;
    private DispatcherTimer? _draftDebounce;
    private Action? _draftFlush;
    // 当前挂有草稿防抖 Input.PropertyChanged 订阅的 VM（重建前先解除，避免多份订阅与旧计时器）。
    private MainViewModel? _draftVm;
    private bool _closed;
    private bool _closeApproved;
    private bool _closingInProgress;
    private bool _switching;
    // 视图离开项目不释放后台会话；本窗口关闭时只释放自己持有的引用。
    private readonly List<RealSessionHost> _backgroundHosts = new();
    internal bool IsClosedForSharing => _closed;

    /// <summary>同进程其它窗口改动会话元数据后刷新列表（来源窗口自己忽略）。</summary>
    private void OnSessionMetadataChanged(object? source)
    {
        if (ReferenceEquals(source, this) || _closed || _host is null || _vm is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _host is null || _vm is null) return;
            _vm.Settings.RefreshSharedSessionModel();
            RefreshSessionList();
            RenderOverview();
        });
    }
    private ResourceDictionary? _micaOverrides;
    // 最近一次启动/重启失败（时间+消息）——跨视图模型重建保留，扩展页顶部展示。
    private string? _lastStartupFailure;
    private bool _restarting;
    // 设置页发起的重启：重启成功重新 Attach 后把已存 SelectedModel 应用到当前空闲会话。
    private bool _settingsApplyModelAfterRestart;
    // 启动遮罩“重试”按钮要执行的动作：初始启动失败=整体重启 bootstrap；
    // 会话重启失败=按同一 session id 再恢复（旧进程已释放，不再重复释放步骤）。
    private Func<Task>? _startupRetry;
    // 自测接缝：注入重启操作与信任询问，验证失败后的无活动会话/遮罩/重试行为。
    internal Func<CancellationToken, Task>? RestartOperationForTesting;
    internal Func<ProjectTrustStatus, Task<ProjectTrustDecision?>>? AskTrustForTesting;
    // 自测接缝：注入启动打开操作与“停用扩展”移除动作（验证启动失败遮罩流程）。
    internal Func<CancellationToken, Task<RealSessionHost>>? OpenHostForTesting;
    internal Action<string>? DisableExtensionForTesting;
    // 启动失败的扩展路径（UserExtensionLoadException / ProjectExtensionNotTrustedException）。
    private string? _startupFailedExtensionPath;
    // 页面视图常驻：导航往返不重建，保住时间线滚动位置与 InputBox 的 Tunnel/preedit 接线。
    private readonly Views.ChatPage _chatPage = new();
    private readonly Views.ExtensionsPage _extensionsPage = new();
    private readonly Views.SettingsPage _settingsPage = new();
    // 设置 → 已归档：项目与会话的归档管理控件（按数据根重建）。
    private Features.Archive.ArchivePage? _archivePage;
    private string? _archiveStorePath;
    private MainViewModel? _vm;
    // 已接扩展 UI 的会话对象与解除句柄：同一会话重复 AttachRealSession 时不再叠加订阅
    // （句柄用于替换视图模型时解除旧接线，引用比较作为第二道防线）。
    private IChatSession? _extensionUiWiredSession;
    private Fufucode.Core.Hosting.RemoteChatSession? _resyncWiredChat;
    private Action<Fufucode.Core.Hosting.HostSnapshot>? _resyncHandler;
    private IDisposable? _extensionUiWiring;
    // AttachGlobalContext 的页面切换处理器：持引用以便换 VM/关闭时解除。
    private PropertyChangedEventHandler? _globalVmPropertyChanged;
    private AppSettingsStore? _settingsStore;
    // 自测隔离：无头测试通过 Program.SelfTestDataRoot 指定数据根，同一根复用一份存储。
    private static AppSettingsStore? _selfTestSettingsStore;
    private static string? _selfTestSettingsRoot;
    // 后台常驻（托盘）：默认关闭。开启后用户关窗只隐藏窗口，进程与会话继续运行。
    private IDisposable? _trayRegistration;
    private static bool _applicationExitPending;
    private AppSettingsStore? _backgroundStore;
    private bool _hiddenToTray;
    private bool _exitRequested;
    /// <summary>自测接缝：无头平台没有真实托盘，用它验证关窗/恢复/退出语义。</summary>
    internal bool SimulateTrayAvailableForTesting { get; set; }
    /// <summary>自测接缝：窗口当前是否处于托盘隐藏态。</summary>
    internal bool HiddenToTrayForTesting => _hiddenToTray;

    /// <summary>无参构造保持 mock 会话（无头自测与设计器使用）；真实会话经 <see cref="AppOptions"/> 注入。</summary>
    public MainWindow() : this(AppOptions.Mock)
    {
    }

    public MainWindow(AppOptions options) : this(options, null) { }

    internal MainWindow(AppOptions options, RealSessionHost? sharedHost)
    {
        _host = sharedHost;
        Program.Startup?.Mark("window.ctor.begin", options.Mode.ToString());
        _options = options;
        if (Program.SelfTestMode)
            ConfirmDiscardSettingsForTesting = _ => Task.FromResult(true);
        InitializeComponent();
        Core.Diagnostics.StartupProbe.Mark("window.xaml", "InitializeComponent done");
        InitializeWorkspaceShell();
        Core.Diagnostics.StartupProbe.Mark("window.workspace-shell", "dock/workbench pages registered");
        InitializeCaption();
        InitializeRowHover();
        InitializeGlobalWorkspace();
        Core.Diagnostics.StartupProbe.Mark("window.global", "caption and global workspace ready");
        InitializeCustomization();
        Core.Diagnostics.StartupProbe.Mark("window.customization", "customization/skin initialized");
        // BRW-1：在 _customization 就绪后创建浏览器设置，便于一次性迁移旧偏好。
        InitializeBrowserSettings();
        Core.Diagnostics.StartupProbe.Mark("window.browser-settings", "browser settings initialized");
        InitializeShortcuts();
        Program.Startup?.Mark("window.shell", "workspace shell, caption and global workspace ready");
        InitializePluginPages();
        Core.Diagnostics.StartupProbe.Mark("window.plugin-pages", "extension pages synchronized");
        InitializeStorage();
        Core.Diagnostics.StartupProbe.Mark("window.storage", "storage page initialized");
        InitializeLocalPlugins();
        Program.Startup?.Mark("window.plugins", "extension runtime wired");
        AddHandler(GotFocusEvent, (_, e) => { if (e.Source is TextBox text) _lastTextFocus = text; }, Avalonia.Interactivity.RoutingStrategies.Bubble);

        // Mica：仅当系统实际启用了 Mica 才把页面/侧栏背景换为透明层，其余（含无头）保持实色。
        PropertyChanged += (_, args) =>
        {
            if (args.Property == ActualTransparencyLevelProperty)
            {
                ApplyMicaOverrides();
            }
        };

        var windowTitle = options.Mode == AppSessionMode.Mock ? "Fufucode（mock 演示）" : "Fufucode";
        if (!string.IsNullOrWhiteSpace(options.ReviewLabel)) windowTitle += " · " + options.ReviewLabel;
        Title = windowTitle;
        if (options.Mode == AppSessionMode.Mock)
        {
            AttachSession(new Mock.MockChatSession(), sessions: null, callbacks: null);
        }
        else if (sharedHost is null)
        {
            ShowStartup("正在启动会话…", inProgress: true);
        }
        else
        {
            // 新窗口是已运行会话的新视图，不显示整套应用启动遮罩。
            HideStartupOverlay();
            NavigationProgress.IsVisible = true;
        }

        Program.Startup?.Mark("window.ctor.end", "MainWindow constructed");
        Loaded += OnLoaded;
        Opened += (_, _) => Core.Diagnostics.StartupProbe.Mark("window.opened", "native window shown");
        Activated += OnWindowActivatedSyncExternal;
        Closing += OnClosing;
        Closed += OnClosed;
        // 同进程其它窗口改动会话元数据后刷新本窗口列表。
        Integration.SessionChangeBus.Changed += OnSessionMetadataChanged;
        AttachBackgroundMode(EffectiveSettingsStore);
    }

    private void AttachSession(IChatSession session, IReadOnlyList<SessionItemViewModel>? sessions,
        SidebarViewModel.Callbacks? callbacks, IPromptSteering? steering = null, AppPage initialPage = AppPage.Chat)
    {
        // 同一会话对象重复挂接（mock 初始化、重启失败回切等）只需切回页面并刷新侧栏，不重建 VM：
        // 重建会再挂一份事件/输入订阅，导致重复回放与重复处理（内存与行为双膨胀）。
        if (_vm is { } existing && ReferenceEquals(existing.Session, session))
        {
            existing.CurrentPage = initialPage;
            if (sessions is not null && callbacks is not null)
                existing.Sidebar.UpdateSessions(sessions, callbacks.CurrentSessionId, callbacks.CurrentName);
            return;
        }

        // Preserve the outgoing mode before attaching a VM whose layout filtering differs.
        SaveWorkModeLayout();
        _modeLayoutProject = null;
        Core.Diagnostics.StartupProbe.Mark("attach.vm.begin", "MainViewModel construction");
        var vm = new MainViewModel(
            session,
            new AvaloniaClipboardService(),
            new DispatcherRefreshScheduler(TimeSpan.FromMilliseconds(33)),
            sessions,
            callbacks);
        Core.Diagnostics.StartupProbe.Mark("attach.vm.ctor", "MainViewModel constructed");
        // Set before binding PageHost; session rebuild must not briefly mount a different page.
        vm.CurrentPage = initialPage;
        // P2-17：steer 旁路——真实会话由 AttachRealSession 显式注入；mock 会话自身实现 IPromptSteering。
        vm.Input.Steering = steering ?? session as IPromptSteering;
        if (_vm is not null)
        {
            _vm.Timeline.ScrollToEndRequested -= OnScrollToEndRequested;
            _vm.PropertyChanged -= OnVmPropertyChanged;
            if (_globalVmPropertyChanged is not null) _vm.PropertyChanged -= _globalVmPropertyChanged;
            // 旧 VM 的会话/输入订阅：先解除再释放，避免旧会话继续驱动已废弃的 VM。
            if (_resyncWiredChat is not null && _resyncHandler is not null)
                _resyncWiredChat.Resynced -= _resyncHandler;
            _resyncWiredChat = null;
            _resyncHandler = null;
            _extensionUiWiring?.Dispose();
            _extensionUiWiring = null;
            _extensionUiWiredSession = null;
            DetachCustomizationSession();
            DetachDraftPersistence();
            _vm.Input.Dispose();
            _vm.Timeline.Dispose();
            _vm.WorkspacePanel.Dispose();
            _vm.Sidebar.Dispose();
        }

        _vm = vm;
        // 发送交互：乐观气泡与等待提示只依赖 UI 事件，所有后端表现一致。
        vm.Input.SubmissionStarted += vm.Timeline.BeginSubmission;
        // 第一条用户消息发出时才把会话标记为已成立，列表随即出现该会话。
        vm.Input.SubmissionStarted += _ =>
        {
            if (_host is null) return;
            SessionPresence.MarkEstablished(_host.Manager.Metadata, _host.Current.Session.Id);
            Dispatcher.UIThread.Post(() => { RefreshSessionList(); RenderOverview(); });
        };
        vm.Input.SubmissionFailed += vm.Timeline.FailSubmission;
        vm.NavigateRequested = NavigateWorkspaceAsync;
        vm.Timeline.ScrollToEndRequested += OnScrollToEndRequested;
        vm.PropertyChanged += OnVmPropertyChanged;
        if (session is Mock.MockChatSession)
        {
            vm.Extensions.AttachMock();
            _perfWiring?.AttachSession(session, "预览会话", session.CurrentModel);
        }

        vm.Extensions.SetStartupFailure(_lastStartupFailure);
        Core.Diagnostics.StartupProbe.Mark("attach.settings", "settings context begin");
        AttachSettingsContext(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.settings.done", "settings context ready");
        WireSettingsReturn(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.settings-return", "settings return wiring");
        DataContext = vm;
        Core.Diagnostics.StartupProbe.Mark("attach.datacontext", "window DataContext set");
        Core.Diagnostics.StartupProbe.Mark("attach.workspace.begin", "workspace context");
        AttachWorkspaceContext(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.workspace.done", "workspace context ready");
        AttachGlobalContext(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.global.done", "global context ready");
        InitializeSessionManagement();
        Core.Diagnostics.StartupProbe.Mark("attach.session-mgmt", "session management ready");
        // 常驻页面：ChatPage 继承窗口 DataContext（MainViewModel），扩展/设置页绑定自己的 VM。
        _extensionsPage.DataContext = vm.Extensions;
        Core.Diagnostics.StartupProbe.Mark("attach.extensions-page", "extensions page bound");
        // 设置页只在显示时绑定：它不在可视树里时绑定整套设置 VM 约耗 0.2 秒，且启动从不落在设置页。
        // 换 VM 时先解除旧绑定，避免隐藏的设置页继续持有上一个会话的设置。
        BindSettingsPage(showing: vm.CurrentPage == AppPage.Settings);
        Core.Diagnostics.StartupProbe.Mark("attach.settings-page", "settings page bound");
        UpdatePageHost();
        Core.Diagnostics.StartupProbe.Mark("attach.page-host.update", "page host content swapped");
        _actions.RefreshCapabilities();
        if (_customization is not null) BuildActionSurfaces(_customization.Current);
        Core.Diagnostics.StartupProbe.Mark("attach.page-host", "page host updated");

        // 每个新 VM 只允许一条提交接线；旧 VM 的订阅随其输入对象一起丢弃。
        vm.Input.SubmissionStarting += _notifications.BeginSubmission;
        vm.Input.SubmissionRejected += _notifications.CancelSubmission;
    }

    /// <summary>设置页上下文（W2）：真实模式用 host.Manager.Settings（单一存储，Pi 启动读它）；
    /// mock 用 App.SettingsStore（它此后仅供启动读主题，不再写真实会话设置）。</summary>
    private void AttachSettingsContext(MainViewModel vm)
    {
        // 无头自测必须读写隔离数据根，不能碰用户真实的 settings.json。
        _settingsStore ??= Program.SelfTestMode && Program.SelfTestDataRoot is { } selfTestRoot
            ? SelfTestSettingsStore(selfTestRoot)
            : App.SettingsStore;
        var host = _host;
        var projectManager = host?.Manager ?? _projectOnlyManager;
        var layout = projectManager?.Layout;
        var (nodeHint, cliHint) = RuntimePathHints();
        var context = new SettingsPageViewModel.Context(
            Store: projectManager?.Settings ?? _settingsStore,
            IsMock: _options.Mode == AppSessionMode.Mock,
            CurrentModel: () => host?.Chat.CurrentModel,
            QueryModels: host is null
                ? null
                : cancellationToken => host.Current.Coordinator.QueryAvailableModelsAsync(cancellationToken),
            IsTurnActive: () => vm.Input.IsTurnActive,
            SetModel: host is null || !host.HasLiveSession
                ? null
                : async (provider, modelId, ct) =>
                {
                    var response = await host.Current.Coordinator.SetModelAsync(provider, modelId, ct);
                    if (response.Success) Integration.SessionChangeBus.Publish(null);
                    return response;
                },
            SetThinkingLevel: host is null || !host.HasLiveSession
                ? null
                : (level, ct) => host.Current.Coordinator.SetThinkingLevelAsync(level, ct),
            QueryThinkingLevels: host is null || !host.HasLiveSession
                ? null
                : ct => host.Current.Coordinator.QueryThinkingLevelsAsync(ct),
            QueryState: host is null || !host.HasLiveSession
                ? null
                : ct => host.Current.Coordinator.QueryStateAsync(ct),
            RestartSession: () =>
            {
                // 设置页发起的重启：成功后把已存 SelectedModel 应用到新会话（ApplySavedModelIfIdle）。
                _settingsApplyModelAfterRestart = true;
                return RestartSessionAsync(CancellationToken.None);
            },
            SaveCredential: (envName, key) =>
                new Fufucode.Core.WindowsPasswordVaultCredentialResolver().Save(envName, key),
            // 与 Core 统一凭据解析：凭据管理器 → 进程环境变量 → 本机回环 Magpie 本地 key（远端绝不回退）。
            ResolveCredential: envName =>
                (projectManager?.Credentials ?? new Fufucode.Core.LocalMagpieCredentialResolver(
                    layout ?? (Program.SelfTestMode && Program.SelfTestDataRoot is { } stRoot
                        ? new Fufucode.Core.AppDataLayout(stRoot)
                        : _options.CreateAppDataLayout()))).ResolveAsync(envName),
            ModelApplied: model => vm.StatusBar.SetModelOverride(model),
            AgentDirectory: layout?.AgentDirectory,
            DataRoot: layout?.Root ?? (Program.SelfTestMode ? Program.SelfTestDataRoot : null),
            LogsDirectory: layout?.LogsDirectory,
            ApprovalText: () => host is null ? null : host.Current.Coordinator.ApprovalAvailability.ToString(),
            ApprovalDiagnostic: () => host?.Current.Coordinator.ApprovalDiagnostic,
            ActiveExtensionPaths: () => host?.ActiveExtensionPaths.ToArray() ?? [],
            LastStartupFailure: () => _lastStartupFailure,
            ProjectPath: () => host?.ProjectPath ?? _options.ProjectPath ?? "(未选择项目)",
            OpenFolder: OpenFolderAsync,
            CopyText: text => Clipboard is { } clipboard
                ? Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text)
                : Task.CompletedTask,
            PiVersion: () => DiagnosticsSummary.ResolvePiVersion(cliHint),
            NodeVersion: () => DiagnosticsSummary.ResolveNodeVersion(nodeHint),
            UsesEndpointModelIds: host is { HasLiveSession: true } && host.Current.Session.Backend == BackendId.NativeCSharp);
        vm.Settings.ExtensionRuntimeAccessor = () => _extensionHost?.Runtime;
        vm.Settings.Attach(context);
        // 后台常驻跟随真实设置存储（host.Manager.Settings）；设置页保存后立即生效。
        AttachBackgroundMode(context.Store);
        if (_settingsApplyModelAfterRestart)
        {
            // 设置页「立即重启」成功后的同进程应用（重启失败/未走到 attach 时下一周期再判）。
            _settingsApplyModelAfterRestart = false;
            vm.Settings.ApplySavedModelIfIdle();
        }
    }

    /// <summary>关于页版本探测用的运行时路径提示：完整解析失败时退回显式覆盖参数（不抛）。</summary>
    private (string? Node, string? Cli) RuntimePathHints()
    {
        try
        {
            var (node, cli) = RealSessionBootstrap.ResolveRuntime(_options);
            return (node, cli);
        }
        catch (Exception)
        {
            return (_options.PiNodePath, _options.PiCliPath);
        }
    }

    private Task OpenFolderAsync(string path)
    {
        // 系统外壳打开目录（Windows=Explorer；其它平台按默认处理程序）。
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
        {
            UseShellExecute = true,
        });
        return Task.CompletedTask;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsRightPanelOpen))
        {
            if (!_syncingDockState && _vm is { } viewModel)
            {
                // 右栏即使没有页签也可打开，使用栏头的添加入口，不能自动恢复已关闭页面。
                _dockLayout.Hidden[DockZone.Right] = !viewModel.IsRightPanelOpen;
                if (Bounds.Width < 1100)
                {
                    _rightDrawerOpen = viewModel.IsRightPanelOpen;
                    if (_rightDrawerOpen) _leftDrawerOpen = false;
                }
                SaveWorkspaceDimensions();
            }
            if (_vm?.IsRightPanelOpen == true)
            {
                _rightReturnFocus = FocusManager?.GetFocusedElement() as Control;
                _ = _vm.WorkspacePanel.RefreshAsync();
            }
            if (!_syncingDockState) ApplyWorkspaceLayout();
            if (_vm?.IsRightPanelOpen == false) RestoreFocus(_rightReturnFocus);
        }

        if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            UpdatePageHost();
            ApplyWorkspaceLayout(snap: true);
        }
    }

    private void UpdatePageHost()
    {
        if (_vm is null)
        {
            return;
        }

        if (_vm.CurrentPage == AppPage.Settings) BindSettingsPage(showing: true);
        PageHost.Content = _vm.CurrentPage switch
        {
            AppPage.Extensions => _extensionsPage,
            AppPage.Settings => _settingsPage,
            AppPage.Graph => _graphEntryPending ? _graphEntryHost : _graphMainHost,
            _ => (object)_chatPage,
        };
        ApplyWorkModeLayout(_vm.CurrentPage);
        _vm.Sidebar.SetConversationVisible(_vm.IsChatPage);
    }

    private void BindSettingsPage(bool showing)
    {
        var target = showing ? _vm?.Settings : null;
        if (!ReferenceEquals(_settingsPage.DataContext, target)) _settingsPage.DataContext = target;
    }

    private void OnWindowActivatedSyncExternal(object? sender, EventArgs e)
    {
        if (_closed || _switching || _restarting || _host is not { HasLiveSession: true } || _vm is null)
            return;
        _host.NotifyFocused();
        if (_extensionHost is { } extHost)
            _ = extHost.SyncWithHostAsync(startHost: false);
        try { RefreshSessionList(); }
        catch { }
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Core.Diagnostics.StartupProbe.Mark("window.loaded", "first layout pass done");
        ApplyMicaOverrides();
        AttachComputerCursorOverlay();
        // 发布渠道构建：启动后台检查 GitHub 新版本，有更新弹提示窗口（自身延迟，不阻塞启动）。
        if (_host is null) _ = CheckForUpdatesOnStartupAsync();
        if (_options.Mode == AppSessionMode.Real)
        {
            if (_host is { } sharedHost)
            {
                try
                {
                    Integration.SessionWindowRegistry.RegisterOwner(sharedHost.Current.Session.Id, sharedHost, this);
                    _dialogHost = CreateDialogHost(sharedHost.ProjectPath);
                    await AttachRealSessionLoadedAsync();
                    HideStartupOverlay();
                    ScrollToEnd();
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { ShowStartup("打开会话视图失败：" + error.GetBaseException().Message, inProgress: false); }
                return;
            }
            // M3.1：无显式 --project 时回退到最近一个仍存在的项目；全部缺失则进入“选择项目”态。
            if (_options.ProjectPath is null)
            {
                var metadata = new DesktopMetadataStore(_options.CreateAppDataLayout());
                var recent = ProjectPreferences.LoadRecent(metadata)
                    .Where(path => !ProjectArchive.IsArchivedPath(metadata, path) &&
                        !ScratchWorkspace.Matches(_options.CreateAppDataLayout(), path))
                    .ToArray();
                var resolved = ProjectPreferences.ResolveStartupProject(
                    _options.ProjectPath, recent, Directory.Exists);
                if (resolved is not null)
                {
                    _options = _options with { ProjectPath = resolved };
                }
                else
                {
                    ShowProjectPicker(recent.Where(Directory.Exists).Take(5).ToArray());
                    return;
                }
            }

            if (_options.StartGraph && string.IsNullOrWhiteSpace(_options.SessionId))
            {
                try { await OpenProjectGraphAsync(_options.ProjectPath!); }
                catch (Exception error) { ShowStartup("项目打开失败：" + error.Message, inProgress: false); }
                return;
            }
            Program.Startup?.Mark("session.bootstrap", "real session bootstrap begins");
            await BootstrapRealAsync();
            return;
        }

        Program.Startup?.Mark("session.ready", "mock session ready");
        Program.Startup?.FinishAfterRender();
        if (DataContext is MainViewModel vm)
        {
            await vm.InitializeCommand.ExecuteAsync(null);
        }

        ScrollToEnd();
    }

    /// <summary>
    /// 真实组合根：启动 Pi 子进程、恢复（或新建）持久会话、回放历史，然后才接收新工作
    /// （计划 §7.2）。失败时保留遮罩并给出可操作诊断，不静默退回 mock。
    /// </summary>
    private async Task BootstrapRealAsync()
    {
        try
        {
            StartupRetryButton.IsVisible = false;
            ShowStartup("正在启动会话…", inProgress: true);
            Core.Diagnostics.StartupProbe.Mark("session.open.begin", "RealSessionHost.OpenAsync");
            var host = await ProjectTrustFlow.RunAsync(
                () => OpenHostForTesting is { } testOpen
                    ? testOpen(_bootstrapCts.Token)
                    : Task.Run(() => RealSessionHost.OpenAsync(_options, _bootstrapCts.Token, sessionToolProviders: GraphSessionTools), _bootstrapCts.Token),
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));
            Core.Diagnostics.StartupProbe.Mark("session.open.end", "RealSessionHost.OpenAsync returned");
            if (_closed)
            {
                await host.DisposeAsync();
                return;
            }

            _host = host;
            Integration.SessionWindowRegistry.RegisterOwner(host.Current.Session.Id, host, this);
            _dialogHost = CreateDialogHost(host.ProjectPath);
            await AttachRealSessionLoadedAsync();
            ProjectPreferences.RecordOpened(host.Manager.Metadata, host.ProjectPath);
            HideStartupOverlay();
            StartupPickProject.IsVisible = false;
            ScrollToEnd();
            Core.Diagnostics.StartupProbe.Mark("session.ready", "startup overlay hidden, timeline scrolled");
            Program.Startup?.FinishAfterRender();
            // 由系统通知按钮启动的实例：会话就绪后应答那条审批（找不到对应请求就什么也不做）。
            if (Program.StartupActivationPayload is { } startPayload)
            {
                Program.StartupActivationPayload = null;
                _ = HandleApprovalPayloadAsync(startPayload);
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口在启动期间被关闭，属正常路径。
        }
        catch (ProjectTrustDeclinedException)
        {
            // 用户放弃信任决定：不启动会话，保留遮罩并给出重试入口。
            ShowStartup("未作出信任决定，会话未启动。", inProgress: false);
            StartupRetryButton.IsVisible = true;
            StartupOpenOtherButton.IsVisible = true;
        }
        catch (Exception ex)
        {
            // 启动失败（扩展加载失败会导致 Pi 启动即退出）——记入扩展页 LastStartupFailure。
            _lastStartupFailure = ex.GetBaseException().Message;
            _startupFailedExtensionPath = ex switch
            {
                UserExtensionLoadException load => load.ExtensionPath,
                ProjectExtensionNotTrustedException trust => trust.ExtensionPath,
                _ => null,
            };
            ShowStartup(_startupFailedExtensionPath is { } extPath
                    ? $"扩展 {System.IO.Path.GetFileName(extPath)} 加载失败：{_lastStartupFailure}"
                    : "启动失败：" + _lastStartupFailure,
                inProgress: false);
            StartupRetryButton.IsVisible = true;
            StartupDisableExtensionButton.IsVisible = _startupFailedExtensionPath is not null;
            StartupOpenOtherButton.IsVisible = true;
            (DataContext as MainViewModel)?.Extensions.SetStartupFailure(_lastStartupFailure);
        }
    }

    // ── M3.1 项目选择与运行中切换 ──

    /// <summary>启动遮罩“选择项目”态：主按钮弹文件夹选择器，下方列最近项目（最多 5 个）。</summary>
    private void ShowProjectPicker(IReadOnlyList<string> recent)
    {
        ShowStartup("选择一个可信项目开始。FUMO 默认以你的完整系统权限运行；命令及其后果由你负责。", inProgress: false);
        StartupArt.IsVisible = false;
        StartupPickProject.IsVisible = true;
        StartupRecentProjects.ItemsSource = recent;
        // 从失败/未信任态转入：隐藏原操作按钮。
        StartupRetryButton.IsVisible = false;
        StartupDisableExtensionButton.IsVisible = false;
        StartupOpenOtherButton.IsVisible = false;
    }

    /// <summary>失败/未信任态“打开其他项目…”：进入与首次启动相同的选择项目态（最近列表含当前失败项目）。</summary>
    private void StartupOpenOther_Click(object? sender, RoutedEventArgs e)
    {
        var metadata = new DesktopMetadataStore(_options.CreateAppDataLayout());
        var recent = ProjectPreferences.LoadRecent(metadata).Where(Directory.Exists).Take(5).ToArray();
        ShowProjectPicker(recent);
    }

    private async void StartupOpenProject_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "打开项目文件夹",
            AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path is not null)
        {
            BeginProject(path);
        }
        // 取消选择器：停留在“选择项目”态。
    }

    private void StartupRecentProject_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is string path)
        {
            BeginProject(path);
        }
    }

    /// <summary>选定项目后走标准真实启动流程（放弃任何 --session 指定，恢复该项目最近会话）。</summary>
    private void BeginProject(string path)
    {
        _options = _options with { ProjectPath = path, SessionId = null };
        StartupPickProject.IsVisible = false;
        if (_options.StartGraph) _ = OpenProjectGraphAsync(path);
        else _ = BootstrapRealAsync();
    }

    /// <summary>运行中切换项目（先开后放：新项目打开成功才释放旧 host，失败/放弃旧会话原样保留）。</summary>
    private async Task SwitchProjectAsync(string path)
    {
        if (_switching || _restarting || _closed) return;
        if (WorkMode == AppPage.Graph)
        {
            _switching = true;
            try { await OpenProjectGraphAsync(path); }
            catch (Exception error) { _vm?.Timeline.AddNotification("打开项目失败：" + error.Message); }
            finally { _switching = false; }
            return;
        }
        if (_host is null) return;


        if (RealSessionHost.PathEquals(_host.ProjectPath, path))
        {
            return;
        }

        _switching = true;
        try
        {
            if (!await ConfirmLeaveSettingsAsync()) return;
            if (DataContext is MainViewModel pre)
            {
                _host.SaveDraft(pre.Input.ComposePrompt());
            }

            // 旧 vm 的防抖 Tick 可能在 Dispose/打开的 await 间隙触发并写入新 host——先停掉。
            _draftDebounce?.Stop();
            ShowStartup("正在打开项目…", inProgress: true);
            var newOptions = _options with { ProjectPath = path, SessionId = null };
            var next = await ProjectTrustFlow.RunAsync(
                () => Task.Run(() => RealSessionHost.OpenAsync(newOptions, _bootstrapCts.Token, sessionToolProviders: GraphSessionTools), _bootstrapCts.Token),
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(newOptions, status, decision));
            if (_closed)
            {
                await next.DisposeAsync();
                return;
            }

            _dialogHost?.Detach();
            var previous = _host;
            var previousSessionId = previous.Current.Session.Id;
            _options = newOptions;
            await CloseSideChatAsync();
            // 旧项目宿主保留在后台，其他窗口继续持有各自的引用。
            Integration.SessionWindowRegistry.TryUnregisterOwner(previousSessionId, this);
            _host = next;
            Integration.SessionWindowRegistry.RegisterOwner(next.Current.Session.Id, next, this);
            _dialogHost = CreateDialogHost(next.ProjectPath);
            _backgroundHosts.Add(previous);
            await AttachRealSessionLoadedAsync();
            ProjectPreferences.RecordOpened(_host.Manager.Metadata, _host.ProjectPath);
            HideStartupOverlay();
            StartupPickProject.IsVisible = false;
            ScrollToEnd();
            Integration.SessionChangeBus.Publish(this);
        }
        catch (ProjectTrustDeclinedException)
        {
            HideStartupOverlay();
            (DataContext as MainViewModel)?.Timeline.AddNotification(
                "未切换项目：未作出信任决定，已保留当前会话。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HideStartupOverlay();
            (DataContext as MainViewModel)?.Timeline.AddNotification(
                $"未切换项目：{ex.GetBaseException().Message}");
        }
        finally
        {
            _switching = false;
        }
    }

    /// <summary>“打开其他文件夹…”：系统文件夹选择器 → 与最近项目同一切换路径。</summary>
    private async Task OpenProjectAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "打开项目文件夹",
            AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path is not null)
        {
            await SwitchProjectAsync(path);
        }
    }

    /// <summary>自测入口：与侧栏项目 Flyout“最近项目”同一路径。</summary>
    internal Task SwitchProjectForTestingAsync(string path) => SwitchProjectAsync(path);

    /// <summary>自测观察口：启动解析/项目切换后的生效选项。</summary>
    internal AppOptions OptionsForTesting => _options;

    private async void StartupRetryButton_Click(object? sender, RoutedEventArgs e)
    {
        StartupRetryButton.IsVisible = false;
        StartupDisableExtensionButton.IsVisible = false;
        await (_startupRetry ?? BootstrapRealAsync)();
    }

    /// <summary>启动期扩展加载失败：把该扩展从持久启用列表移除后重开（不再触它）。</summary>
    private async void StartupDisableExtensionButton_Click(object? sender, RoutedEventArgs e)
    {
        StartupDisableExtensionButton.IsVisible = false;
        var path = _startupFailedExtensionPath;
        _startupFailedExtensionPath = null;
        if (path is not null)
        {
            if (DisableExtensionForTesting is { } testDisable)
            {
                testDisable(path);
            }
            else
            {
                RealSessionHost.DisableExtension(_options, path);
            }
        }

        await BootstrapRealAsync();
    }

    /// <summary>项目信任询问：模态对话框返回决定；点 X 放弃（null）。</summary>
    private Task<ProjectTrustDecision?> AskTrustAsync(ProjectTrustStatus status) =>
        AskTrustForTesting?.Invoke(status) ?? AskTrustDialogAsync(status);

    private async Task<ProjectTrustDecision?> AskTrustDialogAsync(ProjectTrustStatus status)
    {
        var dialog = new ProjectTrustDialog(status);
        return await Fufucode.App.Views.SkinDialog.ShowAsync<ProjectTrustDecision?>(dialog, this);
    }

    /// <summary>按宿主当前会话重建视图模型：历史回放、草稿恢复、审批弹窗与通知接线。</summary>
    private void AttachRealSession(bool preservePage = false, bool deferHistory = false)
    {
        // 会话成功打开/重启/切换后，此前的启动失败记录已过时。
        _lastStartupFailure = null;
        var host = _host!;
        // Read the current page at attachment time, so navigation during maintenance wins.
        var page = preservePage ? _vm?.CurrentPage ?? AppPage.Chat : AppPage.Chat;
        var current = host.Current.Session;
        var callbacks = new SidebarViewModel.Callbacks(
            SwitchRequested: id => SwitchSessionAsync(id),
            NewSessionRequested: () => WorkMode == AppPage.Graph ? NewGraphAsync() : SwitchSessionAsync(sessionId: null),
            RenameRequested: name => RenameSessionAsync(name),
            ProjectText: host.ProjectPath,
            CurrentName: current.Name ?? string.Empty,
            CurrentSessionId: current.Id,
            SwitchProjectRequested: path => SwitchProjectAsync(path),
            OpenProjectRequested: () => OpenProjectAsync(),
            // 独立工作区是内部目录，不作为“最近项目”展示。
            RecentProjects: ProjectPreferences.LoadRecent(host.Manager.Metadata)
                .Where(path => !ProjectArchive.IsArchivedPath(host.Manager.Metadata, path) &&
                    !ScratchWorkspace.Matches(_options.CreateAppDataLayout(), path))
                .ToArray(),
            NewSessionBackends: BuildNewSessionBackendOptions(host),
            NewSessionWithBackendRequested: key => WorkMode == AppPage.Graph
                ? NewGraphAsync() : SwitchSessionAsync(null, BackendCapabilities.Parse(key)));

        AttachSession(host.Chat, BuildSessionItems(host), callbacks,
            new RealPromptSteering(host), page);
        Core.Diagnostics.StartupProbe.Mark("session.viewmodel", "main view model attached");
        // 概览不是进入会话的必要内容：放到空闲优先级，等首帧与布局队列排空后再计算。
        Dispatcher.UIThread.Post(RenderOverview, DispatcherPriority.ApplicationIdle);
        Core.Diagnostics.StartupProbe.Mark("session.overview", "overview queued");
        var vm = (MainViewModel)DataContext!;
        if (deferHistory) vm.Timeline.BeginHistoryLoad();
        else vm.Timeline.LoadLiveHistory(host.CurrentTranscriptSnapshot());
        Core.Diagnostics.StartupProbe.Mark("session.history", "timeline history replayed");
        if (host.Diagnostic is { } diagnostic)
        {
            vm.Timeline.AddNotification(diagnostic);
        }

        if (host.Chat.LastOutcome == SessionOutcome.Interrupted)
        {
            vm.Timeline.AddNotification("上次运行被中断（进程退出或已停止）；不会自动重发，可继续提出新要求。");
        }

        // 草稿按会话隔离恢复（M4；desktop.db drafts 表）。
        vm.Input.DraftText = host.LoadDraft() ?? string.Empty;
        RestoreGraphDraft(vm.Input, current.Id);
        // 每个窗口拥有自己的输入视图；已提交内容由共享会话同步。
        WireDraftPersistence(vm);

        AttachGraphConversation(host.Current);
        _perfWiring?.AttachSession(host.Chat, current.Name ?? current.Id, host.Chat.CurrentModel, deferHistory ? [] : host.CurrentTranscript(), current.Id);
        _dialogHost!.Attach(host.Chat);
        if (!ReferenceEquals(_resyncWiredChat, host.Current.Chat))
        {
            if (_resyncWiredChat is not null && _resyncHandler is not null)
                _resyncWiredChat.Resynced -= _resyncHandler;
            var chatRef = host.Current.Chat;
            var hostRef = host;
            var vmRef = vm;
            _resyncHandler = _ => Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !ReferenceEquals(_host, hostRef) || !ReferenceEquals(_vm, vmRef)) return;
                vmRef.Timeline.LoadLiveHistory(hostRef.CurrentTranscriptSnapshot());
                RefreshSessionList();
            });
            chatRef.Resynced += _resyncHandler;
            _resyncWiredChat = chatRef;
        }
        if (!ReferenceEquals(_extensionUiWiredSession, host.Chat))
        {
            // 换会话/重建：先解除旧接线，避免旧时间线与输入框继续接收扩展事件。
            _extensionUiWiring?.Dispose();
            _extensionUiWiring = SessionUiWiring.AttachExtensionUi(host.Chat, vm.Timeline, vm.Input, vm.StatusBar,
                title => Title = $"Fufucode — {title}");
            _extensionUiWiredSession = host.Chat;
        }

        // H3/H4 扩展目录：get_commands + 磁盘发现 + 扩展错误订阅；
        // 启停上下文（H4）：pending/active 持久状态与"应用并重启"由 host 提供。
        var catalog = new ExtensionCatalog(host.Current.Coordinator, host.ProjectPath, host.AgentDirectory);
        var manage = new ExtensionManageContext(
            ActivePaths: host.ActiveExtensionPaths,
            EnabledPaths: host.EnabledExtensionPaths,
            AddedPaths: host.AddedExtensionPaths,
            MissingPaths: host.SkippedMissingExtensionPaths,
            LoadErrors: host.ExtensionLoadErrors,
            ApplyAsync: (paths, ct) => ApplyExtensionsAsync(paths, ct),
            PickExtensionAsync: PickExtensionFolderAsync,
            AddExtension: host.AddExtensionPath,
            RemoveAddedExtension: host.RemoveAddedExtensionPath);
        vm.Extensions.AttachRealSession(
            catalog, host.Chat, host.ProjectPath, host.AgentDirectory,
            RestartSessionAsync, AskTrustAsync,
            (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision),
            () => _host?.TrustStatus,
            FillCommand,
            manage: manage);
        _localPluginViewModel.NotifyHostChanged();
        _ = _localPluginViewModel.RefreshHostAsync();
        Core.Diagnostics.StartupProbe.Mark("session.attach.end", "dialogs, extensions and plugins wired");
    }

    /// <summary>“添加扩展…”文件夹选择（Pi 目录入口：index.ts/index.js 或 package.json pi.extensions）。</summary>
    private async Task<string?> PickExtensionFolderAsync(CancellationToken _)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择扩展目录",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// 应用扩展变更并安全重启（H4）：走与 RestartSessionAsync 相同的遮罩/信任流程。
    /// 返回 null=成功；扩展加载失败已回滚时返回 <see cref="ExtensionApplyFailure"/>；
    /// 信任拒绝且旧会话仍存活时隐藏遮罩并重抛给 VM（VM 保留 pending）。
    /// </summary>
    private async Task<ExtensionApplyFailure?> ApplyExtensionsAsync(
        IReadOnlyList<string> pending, CancellationToken cancellationToken, RealSessionHost? expectedHost = null)
    {
        if (_restarting || _closed || _host is null)
        {
            return new ExtensionApplyFailure(string.Empty, "重启进行中", string.Empty);
        }

        var target = _host;
        if (expectedHost is not null && !ReferenceEquals(expectedHost, target))
            return new ExtensionApplyFailure(string.Empty, "原项目/会话已改变，未应用扩展。", string.Empty);
        var options = _options;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _bootstrapCts.Token);

        _restarting = true;
        if (DataContext is MainViewModel preVm && _host.HasLiveSession)
        {
            target.SaveDraft(preVm.Input.ComposePrompt());
        }

        try
        {
            ShowStartup("正在应用扩展变更并重启会话…", inProgress: true);
            var failure = await ProjectTrustFlow.RunAsync(
                async () =>
                {
                    if (!ReferenceEquals(target, _host) || _closed) throw new InvalidOperationException("原会话已改变，未应用扩展。");
                    return await target.ApplyExtensionsAndRestartAsync(pending, linked.Token);
                },
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(options, status, decision));

            if (_closed)
            {
                return new ExtensionApplyFailure(string.Empty, "窗口已关闭，应用结果未确认。", string.Empty);
            }

            if (failure is not null)
            {
                // 已回滚到旧启用列表：会话恢复可用，隐藏遮罩，把失败明细还给 VM 行展示。
                // 旧Chat已在安全重启中释放；必须重新接恢复后的真实连接，不能留指向已退出进程的VM。
                if (ReferenceEquals(target, _host) && target.HasLiveSession) await AttachRealSessionLoadedAsync(preservePage: true);
                HideStartupOverlay();
                return failure;
            }

            await AttachRealSessionLoadedAsync(preservePage: true);
            HideStartupOverlay();
            ScrollToEnd();
            _startupRetry = null;
            return null;
        }
        catch (ProjectTrustDeclinedException)
        {
            if (target.HasLiveSession)
            {
                // 信任预检在释放前抛出：旧会话仍然存活，仅提示并保留 pending。
                HideStartupOverlay();
                if (DataContext is MainViewModel declined)
                {
                    declined.Timeline.AddNotification("未作出信任决定，扩展变更未应用。");
                }
            }
            else
            {
                ShowStartup("未作出信任决定，会话未恢复。", inProgress: false);
                StartupRetryButton.IsVisible = true;
                _startupRetry = RetryRestartAsync;
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            if (!_closed && ReferenceEquals(target, _host))
            {
                if (target.HasLiveSession)
                {
                    await AttachRealSessionLoadedAsync(preservePage: true);
                    HideStartupOverlay();
                }
                else
                {
                    ShowStartup("扩展应用已取消。可重试恢复原会话与原启用列表。", inProgress: false);
                    StartupRetryButton.IsVisible = true;
                    StartupOpenOtherButton.IsVisible = true;
                    _startupRetry = RetryRestartAsync;
                }
            }
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastStartupFailure = ex.GetBaseException().Message;
            if (target.HasLiveSession)
            {
                // 未走到释放阶段的失败：会话仍可用，不盖遮罩。
                HideStartupOverlay();
            }
            else
            {
                ShowStartup("应用扩展变更失败：" + _lastStartupFailure, inProgress: false);
                StartupRetryButton.IsVisible = true;
                _startupRetry = RetryRestartAsync;
            }

            if (DataContext is MainViewModel vm)
            {
                vm.Extensions.SetStartupFailure(_lastStartupFailure);
            }

            throw;
        }
        finally
        {
            _restarting = false;
            _localPluginViewModel.NotifyHostChanged();
        }
    }

    /// <summary>
    /// 安全重启当前会话（H3）：同一 session id 关旧开新，历史恢复、草稿保留、
    /// 扩展目录与 UI/审批/扩展请求接线整体重建。守卫（回合中/待决请求）在 VM 层完成；
    /// 失败记录 LastStartupFailure，旧进程已释放时启动遮罩会显示错误。
    /// </summary>
    private async Task RestartSessionAsync(CancellationToken cancellationToken)
    {
        var testOp = RestartOperationForTesting;
        if (_restarting || _closed || (_host is null && testOp is null))
        {
            return;
        }

        _restarting = true;
        // 重启前把输入框草稿显式落盘：AttachRealSession 恢复草稿读的是持久层，
        // 600ms 防抖可能尚未触发（H3 复审 #2）。
        if (DataContext is MainViewModel preVm && _host is { HasLiveSession: true } liveHost)
        {
            liveHost.SaveDraft(preVm.Input.ComposePrompt());
        }
        // 重启的独占条件由共享会话池检查，不能顺带关闭其他窗口。
        try
        {
            ShowStartup("正在安全重启会话…", inProgress: true);
            await ProjectTrustFlow.RunAsync(
                async () =>
                {
                    if (testOp is not null)
                    {
                        await testOp(cancellationToken);
                    }
                    else
                    {
                        await _host!.RestartCurrentAsync(_bootstrapCts.Token);
                    }

                    return true;
                },
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));

            if (_closed)
            {
                return;
            }

            if (_host is not null)
            {
                await AttachRealSessionLoadedAsync();
            }

            HideStartupOverlay();
            ScrollToEnd();
            _startupRetry = null;
        }
        catch (ProjectTrustDeclinedException)
        {
            // 旧进程已释放、会话实际未恢复：遮罩保持可见并给重试，不得谎称“已保留当前会话”。
            ShowStartup("未作出信任决定，会话未恢复。", inProgress: false);
            StartupRetryButton.IsVisible = true;
            _startupRetry = RetryRestartAsync;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 旧进程已释放：保留遮罩 + 重试按钮（RetryRestartAsync 不再重复释放）。
            _lastStartupFailure = ex.GetBaseException().Message;
            ShowStartup("重启失败：" + _lastStartupFailure, inProgress: false);
            StartupRetryButton.IsVisible = true;
            _startupRetry = RetryRestartAsync;
            if (DataContext is MainViewModel vm)
            {
                vm.Extensions.SetStartupFailure(_lastStartupFailure);
                vm.Timeline.AddNotification($"重启会话失败：{_lastStartupFailure}");
            }
        }
        finally
        {
            _restarting = false;
        }
    }

    private Task RetryRestartAsync() => RestartSessionAsync(CancellationToken.None);

    /// <summary>自测入口：与扩展页“安全重启会话”命令同一路径。</summary>
    internal Task RestartSessionForTestingAsync() => RestartSessionAsync(CancellationToken.None);

    /// <summary>扩展页「填入」/命令 Flyout：调用名填入输入框并切回对话页聚焦。</summary>
    private void FillCommand(CommandEntry entry)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        vm.Input.InsertInvocation(entry.Invocation);
        vm.CurrentPage = AppPage.Chat;
    }

    private static IReadOnlyList<SessionItemViewModel> BuildSessionItems(RealSessionHost host)
    {
        var currentId = host.Current.Session.Id;
        var currentModel = host.Chat.CurrentModel;
        var archivedProjects = ProjectArchive.LoadSet(host.Manager.Metadata);
        // 还没发过第一条消息的空会话不进入列表（包括当前会话）：会话在第一次发送时才“成立”。
        return host.Sessions.Where(record => SessionPresence.IsEstablished(host.Manager.Metadata, record))
            .Where(record => record.Id == currentId ||
                !SessionArchive.IsArchived(host.Manager.Metadata, record, archivedProjects))
            .OrderByDescending(record => SessionPresentation.Load(host.Manager.Metadata, record.Id).Pinned).Select(record =>
        {
            var isCurrent = record.Id == currentId;
            // 没有名字的会话显示「新会话」，不再显示一串 id。
            var title = SessionTitles.Display(record);
            var subtitle = BackendCapabilities.For(record.Backend).Name + " · " +
                (isCurrent ? "当前活跃会话" : record.LastOpened.LocalDateTime.ToString("MM-dd HH:mm"));
            var item = new SessionItemViewModel(
                title: title,
                subtitle: subtitle,
                id: record.Id,
                isCurrent: isCurrent,
                isInterrupted: record.WasActive && !isCurrent,
                modelName: isCurrent ? currentModel : null,
                tokenSummary: null,
                lastOpened: record.LastOpened);
            item.MarkUnread(SessionPresentation.Load(host.Manager.Metadata, record.Id).Unread);
            if (Integration.LiveSessionPool.Find(host.Manager, record.Id)?.Chat is { } live)
                item.UpdateLiveState(live.Activity, live.LastOutcome, live.Connection);
            return item;
        }).ToArray();
    }

    /// <summary>
    /// 当前项目里可复用的空会话：同一后端、既没有名字也没有用户消息、未归档，
    /// 并且不是当前会话。找不到时返回 null，由调用方新建。
    /// </summary>
    private SessionRecord? FindReusableEmptySession(BackendId backend)
    {
        if (_host is null) return null;
        var metadata = _host.Manager.Metadata;
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        return _host.Sessions.FirstOrDefault(record =>
            record.Id != _host.Current.Session.Id &&
            record.Backend == backend &&
            string.IsNullOrWhiteSpace(record.Name) &&
            !SessionPresentation.Load(metadata, record.Id).HasUserMessage &&
            !SessionArchive.IsArchived(metadata, record, archivedProjects) &&
            !SessionPresence.HasUserMessage(metadata, record));
    }

    /// <summary>切换（或新建）会话：先落当前草稿，换会话后整体重建视图模型。</summary>
    private async Task SwitchSessionAsync(string? sessionId, BackendId? requestedBackend = null)
    {
        if (_switching || _restarting || _host is null || _closed)
        {
            return;
        }


        var previousSessionId = _host.Current.Session.Id;



        _switching = true;
        NavigationProgress.IsVisible = true;
        try
        {
            // 新建聊天不再弹后端选择窗：直接使用设置里的默认 Agent 内核。
            var newBackend = BackendId.NativeCSharp;
            string? backendNote = null;
            if (sessionId is null)
            {
                (newBackend, backendNote) = ResolveNewSessionBackend(requestedBackend);
            }
            if (!await ConfirmLeaveSettingsAsync())
            {
                if (_vm is { } retained)
                    retained.Sidebar.UpdateSessions(BuildSessionItems(_host), _host.Current.Session.Id, _host.Current.Session.Name ?? retained.Sidebar.CurrentName);
                return;
            }
            if (DataContext is MainViewModel previous)
            {
                _host.SaveDraft(previous.Input.ComposePrompt());
            }

            // 同上：先停防抖，避免旧 vm 的 Tick 在切换间隙把旧草稿写进新会话。
            _draftDebounce?.Stop();
            // 保留原工作台，用顶栏加载线反馈，并先让出一帧，不能隐藏动画后同步解析历史。
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await ProjectTrustFlow.RunAsync<bool>(
                async () =>
                {
                    if (sessionId is null)
                    {
                        // 已经有一个还没发消息的空会话时直接复用它，
                        // 避免归档后每次“新建”都在项目里堆一条空会话。
                        if (FindReusableEmptySession(newBackend) is { } empty)
                            await _host!.SwitchToAsync(empty.Id, _bootstrapCts.Token);
                        else
                            await _host!.NewSessionAsync(cancellationToken: _bootstrapCts.Token, backend: newBackend);
                    }
                    else
                    {
                        await _host!.SwitchToAsync(sessionId, _bootstrapCts.Token);
                    }

                    return true;
                },
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));

            var presentation = SessionPresentation.Load(_host.Manager.Metadata, _host.Current.Session.Id);
            if (presentation.Unread) SessionPresentation.Save(_host.Manager.Metadata, _host.Current.Session.Id, presentation with { Unread = false });
            // 只更新本窗口的发现索引，其他窗口与旧回合均不受影响。
            Integration.SessionWindowRegistry.TryUnregisterOwner(previousSessionId, this);
            Integration.SessionWindowRegistry.RegisterOwner(_host.Current.Session.Id, _host, this);
            await AttachRealSessionLoadedAsync();
            if (backendNote is not null) _vm?.Timeline.AddNotification(backendNote);
            HideStartupOverlay();
            ScrollToEnd();
            Integration.SessionChangeBus.Publish(this);
        }
        catch (ProjectTrustDeclinedException)
        {
            // 信任决定被放弃：旧会话保持可用（RealSessionHost 先开后放），仅提示。
            HideStartupOverlay();
            if (DataContext is MainViewModel declined)
            {
                declined.Timeline.AddNotification("未作出信任决定，已保留当前会话。");
            }
        }
        catch (Exception ex)
        {
            // 切换失败：旧会话保持可用（RealSessionHost 先开后放），如实报告。
            HideStartupOverlay();
            if (DataContext is MainViewModel vm)
            {
                vm.Timeline.AddNotification($"切换会话失败：{ex.GetBaseException().Message}");
            }
        }
        finally
        {
            _switching = false;
            NavigationProgress.IsVisible = _navigationPending || _switching;
        }
    }

    private async Task RenameSessionAsync(string name)
    {
        if (_host is null)
        {
            return;
        }

        try
        {
            var targetHost = _host;
            var targetSession = targetHost.Current;
            var id = targetSession.Session.Id;
            await targetSession.RenameAsync(name);
            // await 期间本窗口可能已经切换，名称和手动命名标记仍属于原目标会话。
            var metadata = targetHost.Manager.Metadata;
            SessionPresentation.Save(metadata, id,
                SessionPresentation.Load(metadata, id) with { NameUserSet = true, NameAutoAttempted = true });
            if (DataContext is MainViewModel vm)
            {
                vm.Sidebar.UpdateSessions(BuildSessionItems(_host), _host.Current.Session.Id, _host.Current.Session.Name ?? string.Empty);
            }
            Integration.SessionChangeBus.Publish(this);
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.Timeline.AddNotification($"重命名失败：{ex.GetBaseException().Message}");
            }
        }
    }

    /// <summary>
    /// 草稿防抖落盘：编辑停顿 250ms 后写入 desktop.db（按当前会话隔离）。
    /// 中断安全：窗口失焦、关闭、切换会话时立即刷盘，不等防抖；
    /// 这样崩溃/强杀/关机最多丢最后 250ms 的按键，而不是整段草稿。
    /// </summary>
    private void WireDraftPersistence(MainViewModel vm)
    {
        DetachDraftPersistence();

        if (_host is null)
        {
            return;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void FlushDraft()
        {
            timer.Stop();
            _host?.SaveDraft(vm.Input.ComposePrompt());
        }
        timer.Tick += (_, _) => FlushDraft();
        _draftFlush = FlushDraft;
        // 失焦与关闭立即刷盘：崩溃/关机前把最后一段输入落库，不等防抖。
        Deactivated += OnDraftFlushRequested;
        Closing += OnDraftFlushRequested;
        // 局部函数在方法内即已确定，DetachDraftPersistence 解绑的是同一委托。
        void OnInputPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(InputViewModel.DraftText) or nameof(InputViewModel.ReferenceContext))
            {
                timer.Stop();
                timer.Start();
            }
        }

        vm.Input.PropertyChanged += OnInputPropertyChanged;
        _draftDebounce = timer;
        _draftVm = vm;
    }

    /// <summary>解除草稿防抖：移除旧 VM 的输入订阅并停掉计时器（重建/关闭时调用）。</summary>
    private void DetachDraftPersistence()
    {
        if (_draftVm is not null) _draftVm.Input.PropertyChanged -= OnInputPropertyChanged;
        _draftVm = null;
        _draftDebounce?.Stop();
        _draftDebounce = null;
        Deactivated -= OnDraftFlushRequested;
        Closing -= OnDraftFlushRequested;
        _draftFlush = null;
    }

    private void OnDraftFlushRequested(object? sender, EventArgs e) => _draftFlush?.Invoke();

    private void OnInputPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(InputViewModel.DraftText) or nameof(InputViewModel.ReferenceContext)
            && _draftDebounce is { } timer)
        {
            timer.Stop();
            timer.Start();
        }
    }

    private void ShowStartup(string message, bool inProgress)
    {
        // 启动/切换进行中仍显示启动卡：否则露出半成品工作台，只剩右下角转圈。
        NavigationProgress.IsVisible = false;
        StartupText.Text = message;
        StartupProgress.IsVisible = inProgress;
        // 失败态（非进行中）显示 interrupted 空态插画；进行中保持原标识。
        StartupArt.IsVisible = !inProgress;
        // 进行中态不显示“打开其他项目…”；失败态由各自 catch 分支决定。
        if (inProgress)
        {
            StartupOpenOtherButton.IsVisible = false;
        }

        // 进行中只显示页面骨架与顶边进度；结果与选择留给中央卡片。状态文字仍供无障碍读取。
        _startupSkeleton ??= CreateStartupSkeleton();
        _startupSkeleton.IsVisible = inProgress;
        StartupCard.IsVisible = !inProgress;
        Avalonia.Automation.AutomationProperties.SetName(_startupSkeleton, message);
        StartupOverlay.Opacity = 1;
        StartupOverlay.IsVisible = true;
        if (inProgress) _startupSkeleton.Restart();
    }

    private Views.SkeletonSurface? _startupSkeleton;

    private Views.SkeletonSurface CreateStartupSkeleton()
    {
        var skeleton = Views.WorkbenchSkeleton.Create();
        StartupSkeletonHost.Child = skeleton;
        return skeleton;
    }

    private DispatcherTimer? _startupFadeTimer;

    /// <summary>启动页淡出：180ms 透明度过渡期间不阻塞 UI；结束后从可视化树移除。</summary>
    private void HideStartupOverlay()
    {
        NavigationProgress.IsVisible = _navigationPending || _switching;
        if (!StartupOverlay.IsVisible) return;
        if (Program.SelfTestMode || MotionPreference.ReducedMotion || _closed)
        {
            StartupOverlay.IsVisible = false;
            StartupOverlay.Opacity = 1;
            return;
        }
        if (StartupOverlay.Transitions is not { Count: > 0 })
            StartupOverlay.Transitions = new Transitions
            {
                new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut() },
            };
        StartupOverlay.Opacity = 0;
        _startupFadeTimer ??= CreateFadeTimer();
        _startupFadeTimer.Stop();
        _startupFadeTimer.Start();
    }

    private DispatcherTimer CreateFadeTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            StartupOverlay.IsVisible = false;
            StartupOverlay.Opacity = 1;
        };
        return timer;
    }

    // ── 后台常驻（托盘） ──

    /// <summary>设置页写入的存储；真实模式为 host.Manager.Settings，mock 为进程级设置。</summary>
    private AppSettingsStore EffectiveSettingsStore =>
        _backgroundStore ?? (_settingsStore ??= App.SettingsStore);

    private bool CloseToTrayEnabled => EffectiveSettingsStore.Current.Background?.CloseToTray == true;

    /// <summary>托盘入口是否真实可用。创建失败时不隐藏窗口，避免用户失去恢复入口。</summary>
    private bool TrayAvailable => ApplicationWindows.TrayAvailable || SimulateTrayAvailableForTesting;

    /// <summary>自测接缝：当前窗口生效的设置存储。</summary>
    internal AppSettingsStore BackgroundStoreForTesting => EffectiveSettingsStore;

    private static AppSettingsStore SelfTestSettingsStore(string root)
    {
        if (_selfTestSettingsStore is null || !string.Equals(_selfTestSettingsRoot, root, StringComparison.Ordinal))
        {
            _selfTestSettingsStore = new AppSettingsStore(new AppDataLayout(root));
            _selfTestSettingsRoot = root;
        }
        return _selfTestSettingsStore;
    }

    private void AttachBackgroundMode(AppSettingsStore store)
    {
        if (!ReferenceEquals(_backgroundStore, store))
        {
            if (_backgroundStore is not null) _backgroundStore.Changed -= OnBackgroundSettingsChanged;
            _backgroundStore = store;
            _backgroundStore.Changed += OnBackgroundSettingsChanged;
        }
        ApplyBackgroundMode();
    }

    private void OnBackgroundSettingsChanged(AppSettings settings)
    {
        // 设置存储也可能被后台代码更新；托盘是 UI 对象，统一切回 UI 线程。
        if (Dispatcher.UIThread.CheckAccess()) ApplyBackgroundMode();
        else Dispatcher.UIThread.Post(ApplyBackgroundMode);
    }

    /// <summary>应用运行时托盘图标常驻可见；关闭窗口时是退出还是最小化到托盘由 CloseToTrayEnabled 决定。</summary>
    private void ApplyBackgroundMode()
    {
        if (_closed) return;
        EnsureTrayIcon();
        if (!CloseToTrayEnabled && _hiddenToTray) ShowFromTray();
    }

    private void EnsureTrayIcon()
    {
        _trayRegistration ??= ApplicationWindows.Register(this, ShowFromTray, FillTrayMenu);
    }

    /// <summary>
    /// 组装托盘右键菜单。NativeMenu 的 NeedsUpdate 会在每次打开前调用，
    /// 因此固定/最近会话、当前主题色和设置状态都不会变成启动时的旧快照。
    /// </summary>
    private void FillTrayMenu(NativeMenu menu)
    {
        AddTrayAction(menu, "显示主窗口", ShowFromTray);
        if (ApplicationWindows.OpenWindows.Length > 1)
        {
            var windows = new NativeMenu();
            foreach (var window in ApplicationWindows.OpenWindows)
            {
                var target = window;
                AddTrayAction(windows, target._vm?.Sidebar.CurrentName is { Length: > 0 } name ? name : target.Title ?? "Fufucode", target.ShowFromTray);
            }
            menu.Add(new NativeMenuItem("窗口") { Menu = windows });
        }
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(CreateTraySessionMenu("固定会话", pinned: true));
        menu.Add(CreateTraySessionMenu("最近会话", pinned: false));
        menu.Add(new NativeMenuItemSeparator());

        AddTrayAction(menu, "新建会话", () => _ = RunTrayActionAsync(async () =>
        {
            ShowFromTray();
            await NewChatAsync();
            await NavigateWorkspaceAsync(AppPage.Chat);
        }));
        AddTrayAction(menu, "关于 Fufucode", () => OpenFufucodeRepository());
        menu.Add(CreateTrayThemeMenu());
        AddTrayAction(menu, "设置", () => _ = RunTrayActionAsync(OpenSettingsFromTrayAsync));

        menu.Add(new NativeMenuItemSeparator());
        AddTrayAction(menu, "退出", ExitApplication);
    }

    internal void FillTrayMenuForTesting(NativeMenu menu) => FillTrayMenu(menu);

    private static void AddTrayAction(NativeMenu menu, string title, Action action)
    {
        var item = new NativeMenuItem(title);
        item.Click += (_, _) => action();
        menu.Add(item);
    }

    private NativeMenuItem CreateTraySessionMenu(string title, bool pinned)
    {
        var submenu = new NativeMenu();
        var sessions = TraySessions(pinned);
        if (sessions.Count == 0)
        {
            submenu.Add(new NativeMenuItem(pinned ? "暂无固定会话" : "暂无最近会话") { IsEnabled = false });
        }
        else
        {
            foreach (var session in sessions.Take(3))
            {
                var target = session;
                var item = new NativeMenuItem(TraySessionTitle(target));
                item.Click += (_, _) => _ = ActivateTraySessionAsync(target);
                submenu.Add(item);
            }
        }
        return new NativeMenuItem(title) { Menu = submenu };
    }

    private IReadOnlyList<SessionRecord> TraySessions(bool pinned)
    {
        if (_host is null) return [];
        var metadata = _host.Manager.Metadata;
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        var sessions = metadata.ListProjects()
            .SelectMany(project => metadata.ListSessions(project.Id))
            .Where(record => SessionPresence.IsEstablished(metadata, record))
            .Where(record => !SessionArchive.IsArchived(metadata, record, archivedProjects))
            .Select(record => (Record: record, Presentation: SessionPresentation.Load(metadata, record.Id)))
            .Where(pair => pinned ? pair.Presentation.Pinned : !pair.Presentation.Pinned)
            .OrderByDescending(pair => pair.Record.LastOpened)
            .Select(pair => pair.Record)
            .Take(3)
            .ToArray();
        return sessions;
    }

    private string TraySessionTitle(SessionRecord session)
    {
        var title = SessionTitles.Display(session);
        if (_host is null) return title;
        try
        {
            var project = _host.Manager.Metadata.GetProject(session.ProjectId);
            var projectName = Path.GetFileName(project.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(projectName) ? title : $"{title} · {projectName}";
        }
        catch (Exception) { return title; }
    }

    private NativeMenuItem CreateTrayThemeMenu()
    {
        var submenu = new NativeMenu();
        var accent = _customization?.Current.Accent ?? "system";
        AddTrayAccent(submenu, "默认色（跟随系统）", "system", accent);
        submenu.Add(new NativeMenuItemSeparator());
        AddTrayAccent(submenu, "Fufucode 蓝", "#0078D4", accent);
        AddTrayAccent(submenu, "青绿色", "#087E66", accent);
        AddTrayAccent(submenu, "紫色", "#7B51B5", accent);
        AddTrayAccent(submenu, "玫瑰红", "#B14670", accent);
        AddTrayAccent(submenu, "琥珀橙", "#B15B00", accent);
        AddTrayAccent(submenu, "中性灰", "#6B7075", accent);
        return new NativeMenuItem("主题色") { Menu = submenu };
    }

    private void AddTrayAccent(NativeMenu menu, string title, string value, string current)
    {
        var item = new NativeMenuItem(title)
        {
            IsChecked = string.Equals(current, value, StringComparison.OrdinalIgnoreCase),
            ToggleType = MenuItemToggleType.Radio,
        };
        item.Click += (_, _) => _customization?.Change(current => current with { Accent = value });
        menu.Add(item);
    }

    private async Task ActivateTraySessionAsync(SessionRecord session)
    {
        try
        {
            ShowFromTray();
            await ActivateOverviewSessionAsync(session);
            await NavigateWorkspaceAsync(AppPage.Chat);
        }
        catch (Exception error)
        {
            _vm?.Timeline.AddNotification("打开托盘会话失败：" + error.GetBaseException().Message);
        }
    }

    private async Task OpenSettingsFromTrayAsync()
    {
        ShowFromTray();
        await NavigateWorkspaceAsync(AppPage.Settings);
    }

    private async Task RunTrayActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { _vm?.Timeline.AddNotification("托盘操作失败：" + error.GetBaseException().Message); }
    }

    private static void OpenFufucodeRepository()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://github.com/iron-water/Fufucode",
                UseShellExecute = true,
            });
        }
        catch (Exception) { }
    }

    /// <summary>只有用户主动关窗才隐藏；系统注销/关闭与显式退出仍走真实退出流程。</summary>
    private bool ShouldHideToTray(WindowCloseReason reason) =>
        !_closed && !_exitRequested &&
        reason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined &&
        CloseToTrayEnabled && TrayAvailable;

    private void HideToTray()
    {
        if (_hiddenToTray || _closed) return;
        _hiddenToTray = true;
        // 辅助栏窗口由主窗口拥有：Hide() 不会连带隐藏，逐个收起；恢复时由布局重新显示。
        foreach (var host in _floatingDocks.Values) host.Window.Hide();
        Hide();
    }

    /// <summary>托盘左键/菜单“显示主窗口”/第二个实例启动时恢复主窗口。</summary>
    internal void ShowFromTray()
    {
        if (_closed) return;
        _hiddenToTray = false;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        RenderFloatingWindows();
        Activate();
        // 进程外激活（第二个实例）时 Windows 可能拒绝前台切换：短暂置顶一次把窗口带到用户面前。
        var previous = Topmost;
        Topmost = true;
        Topmost = previous;
    }

    /// <summary>托盘“退出”：标记为显式退出，交给既有关闭流程释放会话与子进程。</summary>
    internal async void ExitApplication()
    {
        if (_closed || _applicationExitPending) return;
        _applicationExitPending = true;
        try
        {
            var windows = ApplicationWindows.OpenWindows;
            foreach (var window in windows)
            {
                if (window._hiddenToTray && window._vm?.Settings.HasUnsavedChanges == true) window.ShowFromTray();
                if (!await window.ConfirmLeaveSettingsAsync()) return;
            }
            foreach (var window in windows)
            {
                window._exitRequested = true;
                window.Close();
            }
        }
        finally { _applicationExitPending = false; }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved)
        {
            return;
        }

        // 托盘与设置草稿确认对所有独立窗口一致。
        if (ShouldHideToTray(e.CloseReason))
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        e.Cancel = true;
        if (_closingInProgress) return;
        _closingInProgress = true;
        var leaveConfirmed = _exitRequested;
        if (!leaveConfirmed)
        {
            try { leaveConfirmed = await ConfirmLeaveSettingsAsync(); }
            catch (Exception error)
            {
                // 确认流程本身失败时按“允许关闭”处理，不能让窗口永远卡在 Closing。
                System.Diagnostics.Trace.TraceError("ConfirmLeaveSettings failed: {0}", error);
                leaveConfirmed = true;
            }
        }
        if (!leaveConfirmed)
        {
            _closingInProgress = false;
            return;
        }
        var stopOnExit = false;
        if (!Program.SelfTestMode && AnyWindowSessionRunning())
        {
            var decision = await ResolveExitWhileRunningAsync();
            if (decision is null)
            {
                _closingInProgress = false;
                return;
            }
            stopOnExit = decision.Value;
        }
        _closed = true;
        try
        {
            if (_extensionHost is { } extHostForUnhook)
            {
                extHostForUnhook.StateChanged -= OnExtensionRuntimeChanged;
                extHostForUnhook.Ui.Changed -= OnUiExtensionsChanged;
            }
            await DisposeBrowserControlAsync();
            await CloseSideChatAsync();
            _bootstrapCts.Cancel();

            _dialogHost?.Detach();
            _draftDebounce?.Stop();
            SaveWorkspaceDimensions();
            SaveWorkModeLayout();
            DisposeFloatingDocks();
            try { SaveModulePreferences(); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { LayoutStateText.Text = "模块状态保存失败：" + error.Message; }
            _pluginPageHost?.Dispose();
            DisposePerformance();
            if (_extensionHost is { } extHostToRelease)
            {
                _extensionHost = null;
                await extHostToRelease.ReleaseAsync();
            }
            foreach (var page in _workbenchPages.Values)
                foreach (var browser in page.Content.GetVisualDescendants().OfType<Views.BrowserViewHost>()) browser.Dispose();
            foreach (var subscription in _graphChatSubscriptions.Values) subscription.Session.Event -= subscription.Handler;
            _graphChatSubscriptions.Clear();
            foreach (var workspace in _graphProjects.Values)
            {
                workspace.Runtime.StopCoordinator();
                try { await workspace.Service.StopAllAsync(); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Graph stop: " + error.Message); }
                workspace.Model.Dispose();
                workspace.Runtime.Dispose();
            }
            _graphProjects.Clear();
            _workbenchPages.Dispose();
            _actions.Changed -= OnShortcutCapabilitiesChanged;
            _shortcuts.Changed -= UpdateShortcutLabels;
            _storageManager.Dispose();
            _localPluginViewModel?.Dispose();
            _libraryService?.Dispose();
            _palette.Dispose();
            Infrastructure.NoticeHub.Shared.CornerRequested -= ShowCornerNotice;
            _notifications.Dispose();
            if (_workspaceSession is not null) _workspaceSession.Event -= OnWorkspaceSessionEvent;
            _vm?.WorkspacePanel.Dispose();
            _vm?.Sidebar.Dispose();
            _vm?.Input.Dispose();
            if (DataContext is MainViewModel vm && _host is not null)
            {
                _host.SaveDraft(vm.Input.ComposePrompt());
            }

            // 释放主 VM：解除草稿防抖、扩展接线、定制/全局处理器与时间线的会话订阅
            // （_vm 可能不是 DataContext 绑定的实例，须单独释放）。
            DetachDraftPersistence();
            DetachCustomizationSession();
            if (_vm is not null && _globalVmPropertyChanged is not null) _vm.PropertyChanged -= _globalVmPropertyChanged;
            _globalVmPropertyChanged = null;
            if (_resyncWiredChat is not null && _resyncHandler is not null)
                _resyncWiredChat.Resynced -= _resyncHandler;
            _resyncWiredChat = null;
            _resyncHandler = null;
            _extensionUiWiring?.Dispose();
            _extensionUiWiring = null;
            _extensionUiWiredSession = null;
            try { _vm?.Timeline.Dispose(); }
            catch
            {
                // 关闭路径尽力而为；异常不阻止退出。
            }

            // 仅按退出策略显式选择“停止任务”时中止运行中回合；否则只退订，回合在 FumoHost 中继续。
            var releasingHosts = _backgroundHosts.ToList();
            if (_host is not null) releasingHosts.Add(_host);
            var distinctHosts = releasingHosts.Distinct().ToList();
            if (stopOnExit)
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                foreach (var releasing in distinctHosts)
                {
                    try { await releasing.StopRunningSessionsAsync(stopCts.Token); }
                    catch { }
                }
            }
            foreach (var releasing in distinctHosts)
            {
                try { await releasing.DisposeAsync(); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError("Session host release: {0}", error); }
            }
            _backgroundHosts.Clear();
        }
        catch (Exception error)
        {
            // 任一清理步骤失败都不能把窗口留在“已标记关闭但未关闭”的不可用状态。
            System.Diagnostics.Trace.TraceError("Window shutdown failed: {0}", error);
        }
        finally
        {
            _closeApproved = true;
            Close();
        }
    }

    private bool AnyWindowSessionRunning()
    {
        if (_host is { AnySessionRunning: true }) return true;
        if (_sideSession is { Remote.State.Busy: true }) return true;
        return _backgroundHosts.Any(h => h.AnySessionRunning);
    }

    private async Task<bool?> ResolveExitWhileRunningAsync()
    {
        var store = _host?.Manager.Settings ?? EffectiveSettingsStore;
        var policy = (store.Current.Background ?? new BackgroundSettings()).EffectiveExitWhileRunning;
        if (policy == "background") return false;
        if (policy == "stop") return true;

        var dialog = new Window
        {
            Title = "运行中任务",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var bgBtn = new Button { Content = "后台继续" };
        var stopBtn = new Button { Content = "停止任务" };
        var cancelBtn = new Button { Content = "取消", IsCancel = true };
        bgBtn.Click += (_, _) => dialog.Close("background");
        stopBtn.Click += (_, _) => dialog.Close("stop");
        cancelBtn.Click += (_, _) => dialog.Close(null);
        dialog.Content = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Avalonia.Thickness(16),
            Children = { cancelBtn, stopBtn, bgBtn }
        };
        var picked = await Views.SkinDialog.ShowAsync<string?>(dialog, this);
        if (picked is not ("background" or "stop")) return null;
        store.Update(s => s with
        {
            Background = (s.Background ?? new BackgroundSettings()) with { ExitWhileRunning = picked }
        });
        return picked == "stop";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Integration.SessionChangeBus.Changed -= OnSessionMetadataChanged;
        if (_host is { } host)
            Integration.SessionWindowRegistry.TryUnregisterOwner(host.Current.Session.Id, this);
        DisposeComputerCursorOverlay();
        _bootstrapCts.Dispose();
        if (_backgroundStore is not null)
        {
            _backgroundStore.Changed -= OnBackgroundSettingsChanged;
            _backgroundStore = null;
        }
        _trayRegistration?.Dispose();
        _trayRegistration = null;
    }

    private void OnScrollToEndRequested() => ScrollToEnd();

    private void ScrollToEnd() => FindChatPage()?.ScrollToEnd();

    /// <summary>对话页由页面模板实例化，滚动/输入细节封装在 ChatPage 内。</summary>
    private Views.ChatPage? FindChatPage() =>
        this.GetVisualDescendants().OfType<Views.ChatPage>().FirstOrDefault();

    /// <summary>
    /// 参考 UniGetUI Styles.WindowsMica.axaml 的做法：只有当 ActualTransparencyLevel == Mica
    /// 时才覆盖页面/侧栏背景为透明层，让 Mica 透出；回退（含无头渲染）保持实色令牌。
    /// </summary>
    private void ApplyMicaOverrides()
    {
        if (ActualTransparencyLevel != WindowTransparencyLevel.Mica && ActualTransparencyLevel != WindowTransparencyLevel.AcrylicBlur)
        {
            if (_micaOverrides is not null)
            {
                Resources.MergedDictionaries.Remove(_micaOverrides);
                _micaOverrides = null;
            }
            return;
        }

        if (_micaOverrides is not null)
        {
            return;
        }

        var dict = (ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://Fufucode.App/Styles/MicaOverrides.axaml"));
        Resources.MergedDictionaries.Add(dict);
        _micaOverrides = dict;
    }

}
