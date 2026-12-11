using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>对话页：页头 chips、时间线、输入卡片。Enter/IME 守卫与时间线滚动都在本页内处理。</summary>
public partial class ChatPage : UserControl
{
    /// <summary>工具组展开指示：把 ▾/▸ 文本映射为 10px 图形，纯图形不再靠字号撑大小。</summary>
    public static readonly Avalonia.Data.Converters.IValueConverter ExpandGlyphGeometry =
        new Avalonia.Data.Converters.FuncValueConverter<string?, Avalonia.Media.Geometry?>(glyph =>
        {
            if (glyph is null) return null;
            var key = glyph == "▾" ? "Icon.ChevronDown" : "Icon.ChevronRight";
            var app = Avalonia.Application.Current;
            return app is not null && app.TryGetResource(key, null, out var value)
                ? value as Avalonia.Media.Geometry
                : null;
        });

    private readonly ImeEnterGuard _imeGuard = new();
    private Avalonia.Controls.Presenters.TextPresenter? _inputPresenter;
    private bool _programmaticScroll;
    private Avalonia.Threading.DispatcherTimer? _scrollTimer;

    /// <summary>滚轮停止后的兜底判定：最后一次 ScrollChanged 可能落在用户输入的忽略窗口内。</summary>
    private IDisposable? _atBottomTimer;

    /// <summary>“回到最新”只在用户上滑时出现，停手 2.4 秒后自动淡出。</summary>
    private Avalonia.Threading.DispatcherTimer? _backToLatestTimer;

    /// <summary>用户主动上滚后暂停自动跟随；只有用户自己滚回底部才恢复。</summary>
    private bool _followSuspended;

    /// <summary>已经播放过进入动画的条目。虚拟化在滚动时会重建容器，不能重复播放。</summary>
    private readonly System.Collections.Generic.HashSet<string> _animatedEntries = new(StringComparer.Ordinal);

    private long _programmaticUntilTicks;
    private long _lastUserInputTicks;
    private MainViewModel? _attachedViewModel;

    public ChatPage()
    {
        InitializeComponent();
        InitializeComposerTools();
        InitializeDraftFold();
        foreach (var picker in new[] { ModelButton.Flyout, CommandFlyoutButton.Flyout })
        {
            if (picker is not Flyout flyout) continue;
            flyout.Opened += (_, _) =>
            {
                if (flyout.Content is Control surface)
                {
                    surface.Focusable = true;
                    surface.Focus();
                }
            };
        }
        ComposerToolbar.SizeChanged += (_, _) => UpdateComposerToolbar();
        SizeChanged += (_, _) => ApplyResponsiveMetrics();
        InitializeComposerMotion();

        // F06：AcceptsReturn 的 TextBox 在自身 OnKeyDown 里处理 Enter 并标记 Handled，
        // XAML 挂的 bubble 处理器根本收不到；必须在 Tunnel 阶段拦截。
        InputBox.AddHandler(InputElement.KeyDownEvent, InputBox_KeyDown, RoutingStrategies.Tunnel);
        InputBox.AddHandler(InputElement.KeyDownEvent, InputBox_KeyDownFallback, RoutingStrategies.Bubble);
        InputBox.TemplateApplied += (_, _) => HookInputPreedit();

        Loaded += (_, _) => { HookInputPreedit(); RefreshSessionContext(); };
        BackToLatestButton.Click += (_, _) => HideBackToLatest();
        SessionProjectChip.Click += async (_, _) =>
        {
            if (SessionContextRequested?.Invoke() is not { CanChangeProject: true } info) return;
            if (ChangeProjectRequested is null) return;
            await ChangeProjectRequested();
        };

        // D-R4-1：会话头与输入区高度会随内容变化（草稿增长、队列条、待恢复提示），
        // 窗口层据此重算抽屉避让带；只发事件，不做任何布局决策。
        ConversationHeader.LayoutUpdated += (_, _) => ContentBandChanged?.Invoke(this, EventArgs.Empty);
        ComposerCard.LayoutUpdated += (_, _) => ContentBandChanged?.Invoke(this, EventArgs.Empty);

        DataContextChanged += (_, _) =>
        {
            PluginContentBridge.Reset();
            _animatedEntries.Clear();
            if (_attachedViewModel is { } previous)
            { previous.Timeline.VisibleEntries.CollectionChanged -= VisibleEntriesChanged; previous.Input.FocusRequested -= OnInputFocusRequested; previous.Input.PropertyChanged -= ComposerChanged; previous.Timeline.Entries.CollectionChanged -= TimelineChanged; previous.Timeline.ScrollToEndSmoothRequested -= AnimateScrollToEnd; }
            _attachedViewModel = DataContext as MainViewModel;
            // 命令填入后聚焦输入框（H3 命令 Flyout / 扩展页「填入」）。
            if (DataContext is MainViewModel vm)
            {
                vm.Input.FocusRequested += OnInputFocusRequested;
                vm.Input.PropertyChanged += ComposerChanged;
                vm.Timeline.Entries.CollectionChanged += TimelineChanged;
                vm.Timeline.VisibleEntries.CollectionChanged += VisibleEntriesChanged;
                MarkEntriesPresent(vm.Timeline.VisibleEntries);
                vm.Timeline.ScrollToEndSmoothRequested += AnimateScrollToEnd;
                // 富内容插件只拿到这两个窄回调：提交一段文本、填入输入框。
                PluginContentBridge.SubmitAsync = text => vm.Input.SubmitExternalAsync(text);
                PluginContentBridge.InsertDraft = text => vm.Input.DraftText = text;
                RefreshComposerPluginMenu();
                RefreshComposerTools();
            }
        };
        AddHandler(PointerReleasedEvent, SelectionReleased, RoutingStrategies.Bubble, handledEventsToo: true);

        // 滚动跟随：用户一操作就标记时间，150ms 内不抢滚动；程序化滚动有短暂 latch。
        // 必须走隧道并接收已处理事件：ScrollViewer 自己在类处理器里就把滚轮标成 Handled，
        // 普通的 += 订阅收不到，之前的“暂停自动跟随”因此从未生效。
        TimelineScroller.AddHandler(InputElement.PointerWheelChangedEvent, OnTimelineWheel,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        ConversationBody.AddHandler(InputElement.PointerWheelChangedEvent, OnConversationMarginWheel,
            RoutingStrategies.Bubble);
        TimelineScroller.PointerPressed += (_, _) => MarkUserScrollInput();
        TimelineScroller.KeyDown += (_, _) => MarkUserScrollInput();
    }

    private void MarkUserScrollInput() => _lastUserInputTicks = Stopwatch.GetTimestamp();

    private void OnConversationMarginWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled || e.Delta.Y == 0 || e.Source is not Visual source) return;
        for (var current = source; current is not null && !ReferenceEquals(current, ConversationBody); current = current.GetVisualParent())
            if (current is ScrollViewer || ReferenceEquals(current, ComposerCard)) return;

        OnTimelineWheel(sender, e);
        TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X,
            Math.Clamp(TimelineScroller.Offset.Y - e.Delta.Y * 50, 0,
                Math.Max(0, TimelineScroller.Extent.Height - TimelineScroller.Viewport.Height)));
        e.Handled = true;
    }

    /// <summary>
    /// 用户一旦滚动就交出自动跟随权。流式输出时若继续跟随，
    /// 触控板双指上滑会被每一段增量反复拉回底部，表现为抖动。
    /// </summary>
    private void OnTimelineWheel(object? sender, PointerWheelEventArgs e)
    {
        MarkUserScrollInput();
        _followSuspended = true;
        if (DataContext is MainViewModel vm) vm.Timeline.SetAutoScrollAtBottom(false);
        // 上滑时显示“回到最新”，停止滚动后由计时器自动收起。
        RevealBackToLatest(true);
        ScheduleAtBottomRecompute();
    }

    /// <summary>消息/回合首次挂到可视树时播放进入动画；流式刷新不会重播。</summary>
    private void OnMessageEntryLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        control.Loaded -= OnMessageEntryLoaded;

        // 虚拟化滚动会重新实例化容器；按条目 id 记账，避免来回滑动时反复淡入闪烁。
        if (control.DataContext is TimelineEntryViewModel entry && !_animatedEntries.Add(entry.Id)) return;
        Motion.AnimateIn(control);
    }

    /// <summary>
    /// 已在时间线上的条目视为已呈现：会话切换、历史回放、“加载更早”一次性出现的条目不播放进入动画，
    /// 否则整段对话会同时从透明淡入，看起来就是主页面闪了一下。只有在末尾逐条追加的实时消息才淡入。
    /// </summary>
    private void MarkEntriesPresent(System.Collections.IEnumerable? entries)
    {
        if (entries is null) return;
        foreach (var item in entries)
            if (item is TimelineEntryViewModel present) _animatedEntries.Add(present.Id);
    }

    private bool _replayingVisible;

    private void VisibleEntriesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // 清空后在同一轮调度里逐条追加的是历史回放（切换会话、重建可见段），不是实时到达。
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset && !_replayingVisible)
        {
            _replayingVisible = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _replayingVisible = false, Avalonia.Threading.DispatcherPriority.Background);
        }
        var appendedOne = e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add &&
            e.NewItems is { Count: 1 } && sender is System.Collections.IList list && e.NewStartingIndex == list.Count - 1;
        if (!appendedOne || _replayingVisible) MarkEntriesPresent(sender as System.Collections.IEnumerable);
    }

    /// <summary>
    /// 变更卡的"查看变更"：打开变更面板并切到"本次会话"口径——
    /// 卡片列的是本回合的写入，工作区口径会把外部改动也混进来。
    /// </summary>
    private async void OnViewChanges(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;
        await window.ShowTurnChangesAsync(null);
    }

    /// <summary>卡里单个文件：打开变更面板并直接选中它。</summary>
    private async void OnOpenFileInChanges(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TurnFileChangeViewModel file }) return;
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;
        await window.ShowTurnChangesAsync(file.Path);
    }

    /// <summary>撤销本轮文件改动：回到每个文件在本回合首次写入前的状态。</summary>
    private async void OnUndoChanges(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AssistantMessageViewModel message })
            await message.ChangeCard.UndoAsync((DataContext as MainViewModel)?.Session as FuFuCode.Core.Backend.NativeCSharpChatSession);
    }

    /// <summary>展开/收起变更卡的文件列表。</summary>
    private void OnToggleChangeList(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AssistantMessageViewModel message })
            message.ChangeCard.ToggleExpanded();
    }

    /// <summary>沉浸式模式下展开被收起的输入区，并把焦点交给输入框。</summary>
    private void OnExpandComposer(object? sender, RoutedEventArgs e)
    {
        if (Appearance.Composer == "hidden") ToggleComposer();
        else SetComposerExpanded(true);
        InputBox.Focus();
    }

    /// <summary>展开/收起某个文件的内联 diff。</summary>
    private void OnToggleFileDiff(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TurnFileChangeViewModel file }) return;
        e.Handled = true;
        file.ToggleDiff(ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light);
    }

    /// <summary>复制工具输出原文，便于在别处继续处理。</summary>
    private async void OnCopyToolOutput(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ToolCallBlockViewModel tool }) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try { await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, tool.Output ?? string.Empty); }
        catch (Exception) { }
    }

    /// <summary>引用 chip：链接在内置浏览器打开，失败退回系统浏览器。</summary>
    private void OnOpenMessageLink(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MessageLinkViewModel link }) return;
        if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)) return;

        if (TopLevel.GetTopLevel(this) is MainWindow window && window.OpenUrlInBrowser(link.Url)) return;
        if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) _ = launcher.LaunchUriAsync(uri);
    }

    private void OnToggleMoreRelatedFiles(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AssistantMessageViewModel message }) message.ToggleMoreRelatedFiles();
        e.Handled = true;
    }

    private void OnToggleRelatedFiles(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AssistantMessageViewModel message })
            message.ToggleRelatedFiles();
    }

    /// <summary>相关文件在当前项目内时打开统一预览；不存在或越界条目保持禁用并显示状态。</summary>
    private void OnOpenMessageFile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MessageFileViewModel file } || !file.Exists) return;
        if (DataContext is not MainViewModel vm || string.IsNullOrWhiteSpace(file.ResolvedPath)) return;

        vm.WorkspacePanel.OpenFilePreview(file.ResolvedPath);
        if (TopLevel.GetTopLevel(this) is MainWindow window) window.OpenDockPage("files", DockZone.Right);
    }

    /// <summary>
    /// 点击工具组：先切换展开；如果展开的是仍在运行的组，说明用户想看最新执行，
    /// 直接回到底部并继续跟随流式输出。非运行中的组只展开，不移动视点。
    /// </summary>
    private void OnToolGroupClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ToolGroupViewModel group }) return;

        if (!group.IsExpanded)
        {
            var offset = TimelineScroller.Offset.Y;
            var followLatest = group.IsActive;
            group.ToggleExpanded();
            if (followLatest) ScrollToEnd();
            else RestoreScrollOffset(offset);
            return;
        }

        group.ToggleExpanded();
        var expandedOffset = TimelineScroller.Offset.Y;
        RestoreScrollOffset(expandedOffset);
    }

    /// <summary>
    /// 展开更早的条目：在窗口顶部插入内容后，把滚动偏移增加同样的高度，
    /// 让用户当前阅读的那一条保持原地，而不是被新插入的历史顶走。
    /// </summary>
    private void OnLoadEarlierClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var beforeExtent = TimelineScroller.Extent.Height;
        var offset = TimelineScroller.Offset.Y;
        vm.Timeline.LoadEarlier();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var added = Math.Max(0, TimelineScroller.Extent.Height - beforeExtent);
            TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X, offset + added);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 展开/收起代码块会显著改变某一条的高度；Avalonia 会把焦点控件带回视野，
    /// 表现为整页跳回这段输出的开头。这里在布局完成后恢复原来的滚动位置。
    /// </summary>
    private void OnBlockLayoutToggled(object? sender, RoutedEventArgs e) =>
        RestoreScrollOffset(TimelineScroller.Offset.Y);

    private void RestoreScrollOffset(double offset)
    {
        var atBottom = DataContext is MainViewModel vm && vm.Timeline.IsAtBottom;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (atBottom) ScrollToEnd();
            else TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X, offset);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 用户停止滚动后重新判断是否贴近底部。
    /// ScrollChanged 在用户输入后的 150ms 内被忽略，最后一次滚动可能刚好落在这个窗口里，
    /// 不补一次判定会导致“已经回到最底部却不再自动跟随”。
    /// </summary>
    private void ScheduleAtBottomRecompute()
    {
        _atBottomTimer?.Dispose();
        _atBottomTimer = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (DataContext is not MainViewModel vm) return;
            var distance = Math.Max(0,
                TimelineScroller.Extent.Height - TimelineScroller.Viewport.Height - TimelineScroller.Offset.Y);
            if (_followSuspended)
            {
                var userActive = Stopwatch.GetTimestamp() - _lastUserInputTicks < Stopwatch.Frequency * 0.3;
                if (userActive && distance <= 8)
                {
                    _followSuspended = false;
                    vm.Timeline.SetAutoScrollAtBottom(true);
                    SetBackToLatest(false);
                }
                return;
            }
            vm.Timeline.SetAutoScrollAtBottom(distance <= 40);
            SetBackToLatest(distance > 120);
        }, TimeSpan.FromMilliseconds(180));
    }

    /// <summary>同步视图模型的“可回到最新”状态，并驱动浮层显隐与自动收起计时。</summary>
    private void SetBackToLatest(bool visible)
    {
        if (DataContext is MainViewModel vm) vm.Timeline.SetBackToLatestVisible(visible);
        RevealBackToLatest(visible);
    }

    /// <summary>显示浮层并重置自动隐藏计时；已回到底部时直接收起。</summary>
    private void RevealBackToLatest(bool visible)
    {
        if (!visible) { HideBackToLatest(); return; }
        var distance = Math.Max(0,
            TimelineScroller.Extent.Height - TimelineScroller.Viewport.Height - TimelineScroller.Offset.Y);
        if (distance <= 120) { HideBackToLatest(); return; }
        BackToLatestHost.Opacity = 1;
        BackToLatestHost.IsHitTestVisible = true;
        _backToLatestTimer ??= CreateBackToLatestTimer();
        _backToLatestTimer.Stop();
        _backToLatestTimer.Start();
    }

    private Avalonia.Threading.DispatcherTimer CreateBackToLatestTimer()
    {
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        timer.Tick += (_, _) => { timer.Stop(); HideBackToLatest(); };
        return timer;
    }

    private void HideBackToLatest()
    {
        _backToLatestTimer?.Stop();
        BackToLatestHost.Opacity = 0;
        BackToLatestHost.IsHitTestVisible = false;
    }

    /// <summary>点工具卡展开/收起明细；点复制等按钮时不触发。</summary>
    private void OnToolCardPointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != Avalonia.Input.MouseButton.Left) return;
        if (sender is not Control { DataContext: ToolCallBlockViewModel tool }) return;

        // 只检查"卡片内部"的可交互元素。时间线本身也在 ScrollViewer 里，
        // 若沿整条祖先链判断，任何一次点击都会被外层滚动区拦掉，卡片永远展不开。
        if (e.Source is Visual source && sender is Visual card)
        {
            for (var ancestor = source; ancestor is not null && !ReferenceEquals(ancestor, card); ancestor = ancestor.GetVisualParent())
            {
                if (ancestor is Button or SelectableTextBlock or ScrollViewer or TextBox) return;
            }
        }

        tool.ToggleExpanded();
        e.Handled = true;
    }

    /// <summary>流式过程中新出现的工具卡：轻微淡入，避免突然插入。</summary>
    private void OnTransientBlockLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        control.Loaded -= OnTransientBlockLoaded;
        // 只在消息仍在输出时淡入；历史里的思考/工具卡随消息一起直接出现。
        if (!RichMarkdownView.GetIsStreaming(control)) return;
        Motion.AnimateIn(control, offsetY: 3, Motion.StandardDuration);
    }

    private void UpdateComposerToolbar()
    {
        var narrow = ComposerToolbar.Bounds.Width < 520;
        foreach (var control in ComposerToolbar.Children) Grid.SetRow(control, narrow ? 1 : 0);
        Grid.SetRow(ComposerModes, 0);
        Grid.SetColumn(ComposerModes, narrow ? 0 : 4);
        Grid.SetColumnSpan(ComposerModes, narrow ? 6 : 1);
        // 项目 chip 始终在第一行；窄窗时模式组换到第二行，避免两者重叠。
        Grid.SetRow(SessionContextBar, 0);
        Grid.SetColumn(SessionContextBar, narrow ? 0 : 3);
        ComposerModes.HorizontalAlignment = narrow ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
        ComposerModes.Margin = narrow ? new Avalonia.Thickness(0, 0, 0, 6) : new Avalonia.Thickness(0, 0, 8, 0);
    }

    private void OnInputFocusRequested()
    {
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
    }

    /// <summary>命令 Flyout 条目点击后关闭弹层并把焦点交还输入框。</summary>
    private void CommandFlyoutItem_Click(object? sender, RoutedEventArgs e)
    {
        (CommandFlyoutButton.Flyout as Flyout)?.Hide();
        OnInputFocusRequested();
    }

    /// <summary>供窗口/自测定位输入框（名称保持在 ChatPage 的 namescope 内）。</summary>
    public TextBox Input => InputBox;

    /// <summary>
    /// D-R4-1 抽屉避让带：窄窗抽屉必须压在「会话头之下、输入区之上」的带内，
    /// 否则会盖住页头动作区与 composer。两个值都相对本页顶端度量；
    /// 未布局完成（Bounds 尚未产生）时为 0，调用方按 0 处理即退化为不避让。
    /// </summary>
    internal double HeaderBandHeight => ConversationHeader.IsVisible ? ConversationHeader.Bounds.Height : 0;

    internal double BottomReserveHeight
    {
        get
        {
            if (Bounds.Height <= 0) return 0;
            if (!ComposerCard.IsVisible) return 0;
            // 定制布局可增加中间容器，按实际视觉坐标定位输入区。
            var top = ComposerCard.TranslatePoint(default, this)?.Y;
            return top is { } y ? Math.Max(0, Bounds.Height - y) : 0;
        }
    }

    /// <summary>会话头/输入区几何变化通知（窗口层重算抽屉避让带）。</summary>
    internal event EventHandler? ContentBandChanged;

    /// <summary>
    /// 显式"回到最新"：220ms 缓出滚动，比瞬移更容易看清落点。
    /// 流式自动跟随仍走 <see cref="ScrollToEnd"/> 的瞬时滚动，两者互不打断。
    /// </summary>
    private void AnimateScrollToEnd()
    {
        _followSuspended = false;
        AnimateScrollTo(Math.Max(0, TimelineScroller.Extent.Height - TimelineScroller.Viewport.Height));
    }

    /// <summary>
    /// 缓出滚动到目标偏移。滚动期间标记为程序化滚动，
    /// 避免被"用户滚动"判定打断自动跟随。
    /// </summary>
    private void AnimateScrollTo(double target)
    {
        if (MotionPreference.ReducedMotion)
        {
            TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X, target);
            return;
        }

        var start = TimelineScroller.Offset.Y;
        var distance = target - start;
        if (Math.Abs(distance) < 4)
        {
            TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X, target);
            return;
        }

        _scrollTimer?.Stop();
        var startedAt = Stopwatch.GetTimestamp();
        const double durationMs = 220;
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _scrollTimer = timer;
        timer.Tick += (_, _) =>
        {
            var elapsed = (Stopwatch.GetTimestamp() - startedAt) * 1000.0 / Stopwatch.Frequency;
            var t = Math.Clamp(elapsed / durationMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);
            _programmaticScroll = true;
            _programmaticUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.12);
            TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X, start + distance * eased);
            if (t < 1) return;
            timer.Stop();
            if (ReferenceEquals(_scrollTimer, timer)) _scrollTimer = null;
        };
        timer.Start();
    }

    public void ScrollToEnd()
    {
        _programmaticScroll = true;
        // 不能立即复位：ScrollChanged 是异步到达的，立即复位会把程序化滚动误判为用户滚动。
        _programmaticUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.12);
        try
        {
            TimelineScroller.ScrollToEnd();
        }
        finally
        {
            _programmaticScroll = false;
        }
    }

    private void ToggleRightPanel_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ToggleRightPanel();
        }
    }

    private void TimelineScroller_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        UpdateCurrentTurnMarker();
        var now = Stopwatch.GetTimestamp();
        if (_programmaticScroll || now < _programmaticUntilTicks || DataContext is not MainViewModel vm)
        {
            return;
        }

        var scroller = (ScrollViewer)sender!;
        var distanceToBottom = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;
        var userActive = now - _lastUserInputTicks < Stopwatch.Frequency * 0.3;

        if (_followSuspended)
        {
            // 只有"用户自己"滚回底部才恢复跟随；内容增长造成的位置变化不算。
            if (userActive && distanceToBottom <= 8)
            {
                _followSuspended = false;
                vm.Timeline.SetAutoScrollAtBottom(true);
                SetBackToLatest(false);
            }
            else
            {
                vm.Timeline.SetAutoScrollAtBottom(false);
                SetBackToLatest(distanceToBottom > 120);
                if (userActive && distanceToBottom > 120) RevealBackToLatest(true);
            }
            return;
        }

        if (now - _lastUserInputTicks < Stopwatch.Frequency * 0.15) return;
        vm.Timeline.SetAutoScrollAtBottom(distanceToBottom <= 40);
        SetBackToLatest(distanceToBottom > 120);
    }

    /// <summary>把输入框模板内 TextPresenter 的真实组合状态（PreeditText）接入回车守卫。</summary>
    private void HookInputPreedit()
    {
        var presenter = InputBox.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.TextPresenter>()
            .FirstOrDefault();
        if (ReferenceEquals(presenter, _inputPresenter)) return;
        if (_inputPresenter is not null) _inputPresenter.PropertyChanged -= InputPreeditChanged;
        _inputPresenter = presenter;
        _imeGuard.OnPreeditChanged(presenter?.PreeditText);
        if (presenter is not null) presenter.PropertyChanged += InputPreeditChanged;
    }

    private void InputPreeditChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Avalonia.Controls.Presenters.TextPresenter.PreeditTextProperty)
            _imeGuard.OnPreeditChanged(args.NewValue as string);
    }

    /// <summary>超过该字符数的粘贴转为会话临时附件，避免长文本挤占输入框。</summary>
    private const int LargePasteThreshold = 600;

    /// <summary>附件内嵌文本上限；超过时只保留前缀并明确说明截断。</summary>
    internal const int MaxEmbeddedPasteChars = 200_000;

    // Tunnel 阶段调用（见构造函数注释）：先于 TextBox 自身处理。
    private void InputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        // 大段粘贴：先接管 Ctrl+V，读完剪贴板再决定是普通粘贴还是转为附件。
        if (e.Key == Key.V &&
            (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt)) == KeyModifiers.Control)
        {
            e.Handled = true;
            _ = PasteComposerAsync();
            return;
        }

        // 输入法拥有合成键；这里只跳过发送，不能阻止平台继续组合与选字。
        if (e.Key == Key.ImeProcessed) return;

        if (e.Key != Key.Enter)
        {
            return;
        }

        // Shift+Enter 放行给 TextBox 插入换行。
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        // 计划 §9 + UI-1，第一重：组合态（preedit 时间窗）命中时 Enter 不发送。
        // 此处 key 已排除 229（第二重已在上面返回），故 isComposing 由 PreeditText 时间窗
        // 等价表达，调用组合态判定即可；纯逻辑组合等价于 ShouldSwallowEnter(keyCode, isComposing)。
        if (_imeGuard.ShouldSwallowEnter())
        {
            e.Handled = true;
            return;
        }

        if (DataContext is MainViewModel vm)
        {
            // RelayCommand.Execute 不检查 CanExecute；空白输入必须在这里拦住，
            // 否则回车会直接发出一个空消息。
            var steering = !e.KeyModifiers.HasFlag(KeyModifiers.Control) && vm.Input.IsTurnActive;
            if (steering ? !vm.Input.CanSteer : !vm.Input.CanSend)
            {
                e.Handled = true;
                return;
            }

            // 运行中 Enter 插入、Ctrl+Enter 排队；空闲两者均发送，仍共用 IME 守卫。
            if (steering) vm.Input.SteerCommand.Execute(null);
            else vm.Input.SendCommand.Execute(null);

            e.Handled = true;
        }
    }

    private void InputBox_KeyDownFallback(object? sender, KeyEventArgs e)
    {
        // 原生向下移动优先；末行无处可移时才跳到文尾，自动折行也由 TextBox 判断。
        if (e.Handled || e.Key != Key.Down || e.KeyModifiers != KeyModifiers.None
            || _inputPresenter is null || _imeGuard.ShouldSwallowEnter()) return;

        var end = InputBox.Text?.Length ?? 0;
        InputBox.CaretIndex = end;
        InputBox.ClearSelection();
        e.Handled = true;
    }

    /// <summary>
    /// 构造大段粘贴附件的上下文。内容直接内嵌，确保 Agent 不依赖读取 workspace 外的临时文件；
    /// 超过上限时保留前缀并明确标注截断与完整文件位置。
    /// </summary>
    internal static string PastedAttachmentContext(string text, string path)
    {
        if (text.Length <= MaxEmbeddedPasteChars) return "粘贴内容：\n" + text;
        return "粘贴内容（已截断）：\n" + text[..MaxEmbeddedPasteChars] +
               $"\n\n[粘贴内容过长，仅内嵌前 {MaxEmbeddedPasteChars:N0} 字符；完整内容已保存到 {path}]";
    }

    /// <summary>时间线提示卡进入：淡入并轻微上移；滚动重建容器时也只播一次。</summary>
    private void NoticeCard_Attached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control card) Motion.AnimateIn(card, offsetY: 4, Motion.FastDuration);
    }

    /// <summary>关闭一条时间线提示：先播放退场动画，动画结束后才从时间线移除。</summary>
    private void NoticeDismiss_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || button.DataContext is not TimelineEntryViewModel entry) return;
        var card = button.FindAncestorOfType<Border>();
        void Remove() => (DataContext as MainViewModel)?.Timeline.Dismiss(entry);
        if (card is null) { Remove(); return; }
        Motion.AnimateOut(card, offsetY: 4, Remove);
    }

    /// <summary>
    /// Ctrl+V 的统一入口：短文本走 TextBox 原生粘贴；长文本写成会话临时文件并作为附件引用。
    /// 临时文件只落在系统临时目录，不写入项目工作区。
    /// </summary>
    private async Task PasteComposerAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            InputBox.Paste();
            return;
        }

        string? text = null;
        try { text = await clipboard.TryGetTextAsync(); }
        catch { /* 剪贴板不可读时退回原生粘贴 */ }

        if (string.IsNullOrEmpty(text) || text.Length <= LargePasteThreshold)
        {
            InputBox.Paste();
            return;
        }

        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "fufucode", "pasted");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory,
                $"pasted-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(false));
            if (DataContext is MainViewModel vm)
            {
                // 直接构造附件上下文：临时文件在 workspace 外，不能只给 Agent 一个读不到的路径。
                vm.Input.AddAttachment(new AttachedFile(path, PastedAttachmentContext(text, path)));
                vm.Timeline.AddNotification($"粘贴内容较长（{text.Length:N0} 字符），已转为附件，发送时一并引用。");
                OnInputFocusRequested();
            }
        }
        catch (Exception error)
        {
            ReportActionError("大段粘贴转附件失败：" + error.GetBaseException().Message);
            InputBox.Paste();
        }
    }

    /// <summary>页头内联重命名：Enter 保存、Esc 取消。</summary>
    private void RenameBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.Sidebar.SaveNameCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.Sidebar.CancelRenameCommand.Execute(null);
            e.Handled = true;
        }
    }
}
