using System.Threading.Channels;
using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

internal static class NavigationPanelTests
{
    internal static void Run()
    {
        PinnedPromptAndJumpLatest();
        TimelineOnlyCountsRealUserInput();
        HelpModalKeyboardAndClick();
        LeftSidebarCtrlLAndCommands();
        LeftSidebarMouseAndWheelIsolation();
        TimelinePreviewKeyboardAndToolsHubGroupSkip();
        SidePanelSettingsPersistence();
    }

    private static void PinnedPromptAndJumpLatest()
    {
        var history = new List<TuiLine>
        {
            new("user", "第一个历史提问：帮我排查滚轮跳页问题"),
            new("assistant", string.Join("\n", Enumerable.Range(1, 18).Select(i => $"第一轮回复第 {i} 行内容"))),
            new("user", "第二个问题：继续接入左侧栏"),
            new("assistant", string.Join("\n", Enumerable.Range(1, 18).Select(i => $"第二轮回复第 {i} 行内容")))
        };
        var session = new NavSession(history);
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        var bottomFrame = layout.Arrange(ui.View(), 100, 22);
        Eq(-1, bottomFrame.Mouse!.PinnedPromptRow, "pinned header hidden at live bottom");
        Eq(-1, bottomFrame.Mouse.JumpLatestRow, "jump-latest pill hidden at live bottom");
        Require(bottomFrame.MaxScroll > 15, "transcript must overflow viewport");

        // Scroll up into middle of turn 1's assistant answer so turn 1's user prompt scrolled past top.
        var midScroll = Math.Max(1, bottomFrame.MaxScroll - 6);
        ui.ScrollTo(midScroll);
        session.Emit(new TuiEvent.Message("live-1", "assistant", "新到达的一条消息"));
        ui.Update();

        var scrolledFrame = layout.Arrange(ui.View(), 100, 22);
        Require(scrolledFrame.Mouse!.PinnedPromptRow == 1, "pinned user prompt renders right under header");
        Require(scrolledFrame.Rows[1].Text.Contains("第一个历史提问", StringComparison.Ordinal),
            "pinned header previews the active scrolled-past user prompt");
        Require(scrolledFrame.Mouse.JumpLatestRow > 1, "jump-latest pill renders when scrolled up");
        var pillRow = scrolledFrame.Rows[scrolledFrame.Mouse.JumpLatestRow].Text;
        Require(pillRow.Contains("回到最新", StringComparison.Ordinal) && pillRow.Contains("1 条新内容", StringComparison.Ordinal),
            "jump-latest pill shows unseen count");

        // Click pinned header -> jumps directly to turn 1 user prompt.
        var clickPinned = new MouseEvent(0, 4, scrolledFrame.Mouse.PinnedPromptRow, false, MouseWheel.None, false, true);
        var hitPinned = MouseInput.HitTest(scrolledFrame.Mouse, clickPinned);
        Eq(MouseHitKind.PinnedPrompt, hitPinned.Kind, "clicking pinned header hits PinnedPrompt");
        ui.Mouse(clickPinned, scrolledFrame.ViewportRows, scrolledFrame.MaxScroll, scrolledFrame.PickerRows, hitPinned);
        var jumpedFrame = layout.Arrange(ui.View(), 100, 22);
        Require(jumpedFrame.Rows.Any(r => r.Text.Contains("第一个历史提问", StringComparison.Ordinal)),
            "clicking pinned header scrolls target user prompt into view");

        // Click jump-latest pill -> returns to bottom (scroll=0) and clears unseen count.
        ui.ScrollTo(midScroll);
        scrolledFrame = layout.Arrange(ui.View(), 100, 22);
        var pillCol = (scrolledFrame.Mouse!.JumpLatestStart + scrolledFrame.Mouse.JumpLatestEnd) / 2;
        var clickLatest = new MouseEvent(0, pillCol, scrolledFrame.Mouse.JumpLatestRow, false, MouseWheel.None, false, true);
        var hitLatest = MouseInput.HitTest(scrolledFrame.Mouse, clickLatest);
        Eq(MouseHitKind.JumpLatest, hitLatest.Kind, "clicking pill hits JumpLatest");
        ui.Mouse(clickLatest, scrolledFrame.ViewportRows, scrolledFrame.MaxScroll, scrolledFrame.PickerRows, hitLatest);
        Eq(0, ui.View().Scroll, "clicking jump-latest returns to scroll 0");
        Eq(0, ui.View().UnseenLines, "returning to bottom clears unseen counter");

        // Keyboard End on empty draft also jumps to latest.
        ui.ScrollTo(8);
        ui.Key(new('\0', ConsoleKey.End, false, false, false), 14, bottomFrame.MaxScroll);
        Eq(0, ui.View().Scroll, "End on empty draft jumps to latest");
    }

    private static void TimelineOnlyCountsRealUserInput()
    {
        var layout = new TerminalLayout();
        var nonUserOnly = new TuiLine[]
        {
            new("info", "插件 chat.interactive-ui：Method ActivateAsync does not have an implementation."),
            new("info", "插件 preview.enhanced：Method ActivateAsync does not have an implementation."),
            new("error", "请求失败：网络超时"),
            new("thinking", "内部推理"),
            new("tool", "read_file [完成] {}"),
            new("assistant", "自动恢复的系统播报")
        };
        var uiEmpty = new TuiController(new NavSession(nonUserOnly), CancellationToken.None);
        uiEmpty.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
        var frameEmpty = layout.Arrange(uiEmpty.View(), 120, 24);
        Require(frameEmpty.Mouse!.LeftTimelineTicks is null or { Count: 0 },
            "plugin notices, errors, tools, and assistant-only rows must not create timeline ticks");

        var mixed = new TuiLine[]
        {
            new("info", "插件 workspace.browser：加载失败"),
            new("user", "<shell_output command=\"git status\" exit_code=\"0\">\nclean\n</shell_output>"),
            new("user", "<system-reminder>internal context note</system-reminder>"),
            new("user", "[上下文摘要：早先 10 条消息已压缩]\n摘要"),
            new("user", "真正的用户问题 1"),
            new("assistant", string.Join("\n", Enumerable.Range(1, 20).Select(i => $"回复第 {i} 行"))),
            new("user", "", Images: [new TuiImage("pic.png", "image/png", [1, 2, 3])]),
            new("assistant", "收到图片")
        };
        var uiMixed = new TuiController(new NavSession(mixed), CancellationToken.None);
        uiMixed.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
        var frameMixed = layout.Arrange(uiMixed.View(), 120, 24);
        Eq(2, frameMixed.Mouse!.LeftTimelineTicks?.Count ?? 0,
            "only real user prompt and image-only user prompt occupy timeline ticks");
        var previews = frameMixed.Mouse.LeftTimelineTicks!.Values.Select(t => t.Preview).ToArray();
        Require(previews.Contains("真正的用户问题 1", StringComparer.Ordinal) &&
                previews.Contains("[图片附件]", StringComparer.Ordinal),
            "timeline tick previews reflect real user inputs only");
        Require(!previews.Any(p => p.Contains("shell_output", StringComparison.Ordinal) ||
                                   p.Contains("插件", StringComparison.Ordinal) ||
                                   p.Contains("system-reminder", StringComparison.Ordinal)),
            "synthetic system/plugin/shell_output wrappers never appear in timeline ticks");
    }

    private static void HelpModalKeyboardAndClick()
    {
        var session = new NavSession([]);
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        // Typing '?' on empty draft opens Help overlay.
        ui.Key(new('?', (ConsoleKey)0, false, false, false), 20, 0);
        var openView = ui.View();
        Require(openView.Overlay is { Kind: FuiOverlayKind.Help }, "empty composer '?' opens Help modal");
        Eq("", openView.Draft, "opening Help does not insert '?' into draft");

        var wide = layout.Arrange(openView, 110, 24);
        Require(wide.Rows.Any(r => r.Text.Contains("高频快捷键", StringComparison.Ordinal) &&
                                   r.Text.Contains("编辑与导航", StringComparison.Ordinal)),
            "wide Help modal renders 3-column layout");
        var narrow = layout.Arrange(openView, 60, 18);
        Require(narrow.Rows.Any(r => r.Text.Contains("快捷键与命令", StringComparison.Ordinal)),
            "narrow Help modal renders compact single-column layout");

        // Typing a normal character closes Help and inserts the character into composer.
        ui.Key(new('a', ConsoleKey.A, false, false, false), 20, 0);
        Require(ui.View().Overlay is null, "typing normal char closes Help modal");
        Eq("a", ui.View().Draft, "typed char flows into composer");

        // Typing '?' on non-empty composer inserts literal '?' without opening Help.
        ui.Key(new('?', (ConsoleKey)0, false, false, false), 20, 0);
        Require(ui.View().Overlay is null, "non-empty composer '?' stays literal");
        Eq("a?", ui.View().Draft, "literal '?' appended to draft");

        // Clear draft, reopen Help, click a command item in column 3 -> inserts '/<cmd>' into composer.
        ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 20, 0);
        ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 20, 0);
        ui.Key(new('?', (ConsoleKey)0, false, false, false), 20, 0);
        wide = layout.Arrange(ui.View(), 110, 24);
        var clickCol = wide.Mouse!.PickerLeftColumn + 2;
        var clickRow = wide.Mouse.PickerTop + 1;
        var clickCmd = new MouseEvent(0, clickCol, clickRow, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(wide.Mouse, clickCmd);
        Eq(MouseHitKind.PickerItem, hit.Kind, "clicking command in Help column 3 hits PickerItem");
        ui.Mouse(clickCmd, wide.ViewportRows, wide.MaxScroll, wide.PickerRows, hit);
        Require(ui.View().Overlay is null, "clicking Help command closes modal");
        Require(ui.View().Draft.StartsWith("/", StringComparison.Ordinal), "clicking Help command fills '/cmd' into composer");
    }

    private static void LeftSidebarCtrlLAndCommands()
    {
        var session = new NavSession([new("user", "hello")],
            planSnippet: "[计划已更新]\n[x] 1. 调研完成 (completed)\n[>] 2. 实现左侧栏 (in_progress)");
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        // Ctrl+L 3-state toggle: closed -> open+focused -> closed; Esc unfocuses keeping open.
        ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
        Require(ui.SidePanelOpen && ui.SidePanelFocused, "first Ctrl+L opens and focuses left sidebar");

        var frame = layout.Arrange(ui.View(), 120, 26);
        ui.UpdateLayoutMetrics(120, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll);
        Require(frame.Mouse.SidebarWidth >= FuiSidePanelCatalog.MinPanelColumns, "left sidebar allocates width >= 26");
        Eq(frame.Mouse.SidebarWidth + FuiSidePanelCatalog.DividerColumns, frame.Mouse.ChatOffsetX,
            "chat content keeps a 1-column breathing gutter right of left sidebar divider");
        Eq(frame.Mouse.SidebarWidth, frame.Mouse.LeftDividerColumn, "left divider sits directly after sidebar width");
        Require(frame.Rows[0].Text.Contains("│ FUI", StringComparison.Ordinal),
            "left sidebar divider renders a blank breathing space before chat header");
        Eq(-1, frame.CursorRow, "composer cursor hides while sidebar has focus");
        Require(frame.Rows[0].Text.Contains("信息", StringComparison.Ordinal), "default sidebar tab is info");
        Require(frame.Rows[0].Text.Contains("FUI", StringComparison.Ordinal), "chat header renders to the right of sidebar");
        Require(frame.Rows.Any(r => r.Text.Contains("环境与健康", StringComparison.Ordinal)) &&
                frame.Rows.Any(r => r.Text.Contains("终端：", StringComparison.Ordinal)) &&
                frame.Rows.Any(r => r.Text.Contains("Shell：", StringComparison.Ordinal)) &&
                frame.Rows.Any(r => r.Text.Contains("工作区：", StringComparison.Ordinal)) &&
                frame.Rows.Any(r => r.Text.Contains("完整实时诊断", StringComparison.Ordinal)),
            "info sidebar merges session summary with condensed environment & health block and /doctor link");
        Require(!frame.Rows.Any(r => r.Text.Contains("窗口：", StringComparison.Ordinal)) &&
                !frame.Rows.Any(r => r.Text.Contains("队列：", StringComparison.Ordinal)),
            "info sidebar avoids duplicating context/agents rows that live in dedicated tabs");

        // Switch tabs via keyboard right arrow -> plan tab renders real update_plan items.
        ui.Key(new('\0', ConsoleKey.RightArrow, false, false, false), 20, 0);
        Eq("plan", ui.SidePanelId, "RightArrow moves sidebar to plan tab");
        frame = layout.Arrange(ui.View(), 120, 26);
        Require(frame.Rows.Any(r => r.Text.Contains("实现左侧栏", StringComparison.Ordinal)),
            "plan sidebar projects live FUMO update_plan items");

        // Esc returns focus to chat while keeping sidebar open; Ctrl+L refocuses; next Ctrl+L closes.
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        Require(ui.SidePanelOpen && !ui.SidePanelFocused, "Esc unfocuses sidebar without closing it");
        ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
        Require(ui.SidePanelOpen && ui.SidePanelFocused, "Ctrl+L refocuses open unfocused sidebar");
        ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
        Require(!ui.SidePanelOpen && !ui.SidePanelFocused, "Ctrl+L closes focused sidebar");

        // /panel commands: /panel agents, /panel zoom, /panel toggle
        Type(ui, "/panel agents");
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
        Require(ui.SidePanelOpen && ui.SidePanelId == "agents", "/panel agents opens agents tab");

        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        Type(ui, "/panel zoom");
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
        var zoomed = layout.Arrange(ui.View(), 120, 26);
        Require(zoomed.Mouse!.SidebarWidth > frame.Mouse!.SidebarWidth, "/panel zoom widens sidebar");

        // Bare /panel opens picker listing built-in panels (both left & right).
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        Type(ui, "/panel");
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
        Require(ui.View().Overlay is { Items.Count: >= 6 } ov && ov.Title.Contains("侧栏面板", StringComparison.Ordinal),
            "bare /panel opens panel picker");
    }

    private static void LeftSidebarMouseAndWheelIsolation()
    {
        var many = Enumerable.Range(1, 30).Select(i => new TuiLine("assistant", $"chat line {i}")).ToArray();
        var session = new NavSession(many);
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 16, 0);
        // Resize short so info panel has scrollable overflow (> 12 rows).
        var frame = layout.Arrange(ui.View(), 120, 12);
        ui.UpdateLayoutMetrics(120, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll);
        Require(frame.Mouse.SidebarMaxScroll > 0, "short info panel has scrollable overflow");

        // Wheel over left sidebar scrolls ONLY sidebar, chat scroll stays 0.
        var sidebarWheel = new MouseEvent(65, 3, 5, false, MouseWheel.Down, false, false);
        ui.Mouse(sidebarWheel, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq(0, ui.View().Scroll, "wheel over sidebar does not scroll chat transcript");
        Eq(1, ui.View().SidePanel!.Scroll, "wheel over sidebar scrolls sidebar content");

        // Wheel over right chat column scrolls ONLY chat, sidebar scroll stays 1.
        var chatWheel = new MouseEvent(64, frame.Mouse.ChatOffsetX + 5, 5, false, MouseWheel.Up, false, false);
        ui.Mouse(chatWheel, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq(1, ui.View().Scroll, "wheel over chat scrolls transcript by 1");
        Eq(1, ui.View().SidePanel!.Scroll, "wheel over chat does not move sidebar scroll");

        // Clicking static sidebar tab switches directly to plan without reordering tabs.
        var planZone = frame.Mouse.SidebarTabZones!.First(z => z.Action == "plan");
        var clickPlan = new MouseEvent(0, planZone.Start, 0, false, MouseWheel.None, false, true);
        var hitPlan = MouseInput.HitTest(frame.Mouse, clickPlan);
        Eq(MouseHitKind.SidebarTab, hitPlan.Kind, "clicking sidebar tab hits SidebarTab");
        ui.Mouse(clickPlan, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hitPlan);
        Eq("plan", ui.SidePanelId, "clicking static plan tab switches active sidebar tab");

        // Clicking inside chat area returns focus to chat.
        var clickChat = new MouseEvent(0, frame.Mouse.ChatOffsetX + 5, 3, false, MouseWheel.None, false, true);
        var hitChat = MouseInput.HitTest(frame.Mouse, clickChat);
        Eq(MouseHitKind.ChatArea, hitChat.Kind, "clicking chat area hits ChatArea");
        ui.Mouse(clickChat, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hitChat);
        Require(!ui.SidePanelFocused && ui.SidePanelOpen, "clicking chat returns focus while keeping sidebar open");
    }

    private static void TimelinePreviewKeyboardAndToolsHubGroupSkip()
    {
        // 1. Timeline Preview: Down/Up arrows move selected turn and Enter actually jumps transcript!
        var history = new List<TuiLine>
        {
            new("user", "第一轮问题"),
            new("assistant", string.Join("\n", Enumerable.Range(1, 20).Select(i => $"第一轮第 {i} 行"))),
            new("user", "第二轮问题"),
            new("assistant", string.Join("\n", Enumerable.Range(1, 20).Select(i => $"第二轮第 {i} 行")))
        };
        var ui = new TuiController(new NavSession(history), CancellationToken.None);
        var layout = new TerminalLayout();
        ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0); // open & focus left sidebar
        var frame = layout.Arrange(ui.View(), 120, 22);
        ui.UpdateLayoutMetrics(120, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll, 0, 0, frame);
        // Open timeline preview via Ctrl+Alt+T (ToggleTimelinePreview).
        ui.Key(new('t', ConsoleKey.T, false, true, true), 20, 0);
        Require(ui.SidePanelTimelinePreview && ui.SidePanelFocused, "Ctrl+Alt+T opens focused timeline preview");
        frame = layout.Arrange(ui.View(), 120, 22);
        ui.UpdateLayoutMetrics(120, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll, 0, 0, frame);
        // Press DownArrow -> selects turn #1 (index 0), then Enter -> scrolls transcript up to turn #1!
        ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
        Eq(0, ui.SidePanelPreviewTurn, "DownArrow in timeline preview selects first turn");
        ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
        Eq(1, ui.SidePanelPreviewTurn, "second DownArrow advances to turn #2");
        ui.Key(new('\0', ConsoleKey.UpArrow, false, false, false), 20, 0);
        Eq(0, ui.SidePanelPreviewTurn, "UpArrow moves back to turn #1");
        ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        Require(ui.View().Scroll > 0 && !ui.SidePanelTimelinePreview,
            "Enter in timeline preview scrolls transcript to selected turn and exits preview");

        // 2. FuiPicker automatically skips FuiChoiceGroups.Header even when caller omits GroupHeader (e.g. 工具 hub).
        var picker = new FuiPicker("工具",
        [
            new("info", "ⓘ 信息"),
            FuiChoiceGroups.Header("侧边栏"),
            new("panel-left", "◧ 展开左侧栏")
        ], options: new FuiPickerOptions(PreserveOrder: true));
        Eq("info", picker.Current?.Value, "initial selection starts on first item");
        picker.Edit(new('\0', ConsoleKey.DownArrow, false, false, false), 5);
        Eq("panel-left", picker.Current?.Value, "DownArrow skips FuiChoiceGroups.Header automatically");
        picker.Edit(new('\0', ConsoleKey.UpArrow, false, false, false), 5);
        Eq("info", picker.Current?.Value, "UpArrow skips FuiChoiceGroups.Header automatically");
    }

    private static void SidePanelSettingsPersistence()
    {
        var root = Path.Combine(
            Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath(),
            $"fui-nav-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = FuiSettingsStore.Load(root);
            var ui = new TuiController(new NavSession([]), CancellationToken.None, settings: store);
            ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
            ui.Key(new('\0', ConsoleKey.RightArrow, false, false, false), 20, 0);
            ui.Key(new('+', (ConsoleKey)0, false, false, false), 20, 0);

            var reloaded = FuiSettingsStore.Load(root).Current;
            Require(reloaded.SidePanelOpen, "SidePanelOpen persisted");
            Eq("plan", reloaded.SidePanelId, "SidePanelId persisted");
            Require(reloaded.SidePanelRatio > FuiSidePanelCatalog.DefaultRatio, "SidePanelRatio persisted");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class NavSession(IReadOnlyList<TuiLine> history, string? planSnippet = null)
        : ITuiSession, IFuiPlanSession, IFuiStatusProvider
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => Environment.CurrentDirectory;
        public string Id => "nav-session-0123456789";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => history;
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public string? CurrentPlanSnippet => planSnippet;
        public string ExecutionMode => FuiPermissionModes.FullAccess;
        public string RuntimeLabel => "FUMO";
        public int QueuedCount => 0;
        public string? UsageSummary => "120/45";
        public string? ThinkingLevel => "medium";
        public long? ContextWindow => 128000;
        public long? ContextTokens => 4200;

        public void Emit(TuiEvent ev) => _events.Writer.TryWrite(ev);
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
