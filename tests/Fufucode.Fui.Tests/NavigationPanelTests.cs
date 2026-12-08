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
        SlashCommandScrollableRightDocs();
        ComposerMarkdownPreviewToggle();
        UserMarkdownAndMonoImageSubmitFix();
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

        // Typing '?' on empty draft opens spacious shortcut-only Help overlay (no /slash command column).
        ui.Key(new('?', (ConsoleKey)0, false, false, false), 20, 0);
        var openView = ui.View();
        Require(openView.Overlay is { Kind: FuiOverlayKind.Help, Title: FuiHelpOverlay.ModalTitle, Items.Count: 0 },
            "empty composer '?' opens shortcut-only Help modal without slash command items");
        Eq("", openView.Draft, "opening Help does not insert '?' into draft");

        var wide = layout.Arrange(openView, 110, 30);
        var wideText = string.Join('\n', wide.Rows.Select(r => r.Text));
        Require(wideText.Contains("发送与对话控制", StringComparison.Ordinal) &&
                wideText.Contains("输入编辑与剪贴板", StringComparison.Ordinal) &&
                wideText.Contains("Alt+M", StringComparison.Ordinal) &&
                wideText.Contains("Markdown 预览", StringComparison.Ordinal),
            "wide Help modal renders spacious 2-column categorized shortcuts including Alt+M Markdown preview");
        Require(!wideText.Contains("/settings", StringComparison.Ordinal) &&
                !wideText.Contains("/resume", StringComparison.Ordinal),
            "Help modal does not dump /slash command list");
        var helpBodyRows = wide.Rows.Skip(wide.Mouse!.PickerTop + 1)
            .Take(Math.Max(0, wide.Mouse.PickerBottom - wide.Mouse.PickerTop - 2)).ToArray();
        Require(helpBodyRows.All(r => !r.Text.Contains('…')),
            $"wide 110-col Help modal has zero ellipsis truncation:\n{string.Join('\n', helpBodyRows.Select(r => r.Text))}");

        // Narrow terminal falls back cleanly to scrollable single-column layout.
        var narrow = layout.Arrange(openView, 60, 18);
        Require(narrow.Rows.Any(r => r.Text.Contains(FuiHelpOverlay.ModalTitle, StringComparison.Ordinal)),
            "narrow Help modal renders compact single-column layout");
        Require(narrow.Mouse!.PickerDetailMaxScroll > 0, "narrow Help modal exposes scroll range");
        ui.UpdateLayoutMetrics(60, 0, 0, 0, 0, narrow);
        ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
        Eq(1, ui.View().Overlay!.DetailScroll, "DownArrow scrolls Help modal");

        // Typing '/' while Help is open closes Help and immediately opens the '/' slash command popup.
        ui.Key(new('/', (ConsoleKey)0, false, false, false), 20, 0);
        Require(ui.View().Overlay is { Kind: FuiOverlayKind.Slash },
            "typing '/' from Help transitions directly into '/' slash command picker");
        Eq("/", ui.View().Draft, "'/' flows into composer");
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 20, 0);

        // Typing '?' on non-empty composer stays literal.
        ui.Key(new('a', ConsoleKey.A, false, false, false), 20, 0);
        ui.Key(new('?', (ConsoleKey)0, false, false, false), 20, 0);
        Require(ui.View().Overlay is null, "non-empty composer '?' stays literal");
        Eq("a?", ui.View().Draft, "literal '?' appended to draft");
    }

    private static void SlashCommandScrollableRightDocs()
    {
        var session = new NavSession([]);
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        // Typing "/set" opens Slash overlay with concise-then-detailed scrollable docs in right pane.
        foreach (var ch in "/settings")
            ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
        var openView = ui.View();
        Require(openView.Overlay is { Kind: FuiOverlayKind.Slash } ov &&
                ov.Items.Count >= 1 && ov.Items[ov.Selected].Value == "settings",
            "typing /settings keeps Slash overlay open showing /settings docs");

        var frame0 = layout.Arrange(openView, 110, 22);
        ui.UpdateLayoutMetrics(110, 0, 0, 0, 0, frame0);
        var text0 = string.Join('\n', frame0.Rows.Select(r => r.Text));
        Require(text0.Contains("命令说明", StringComparison.Ordinal) &&
                text0.Contains("简介", StringComparison.Ordinal) &&
                text0.Contains("用法", StringComparison.Ordinal),
            "Slash right pane opens with concise summary and usage first");
        Require(frame0.Mouse!.PickerDetailMaxScroll > 0,
            $"long /settings documentation should be scrollable on 22-row viewport (maxScroll={frame0.Mouse.PickerDetailMaxScroll})");

        // Scroll right pane via Shift+DownArrow and mouse wheel over right pane.
        ui.Key(new('\0', ConsoleKey.DownArrow, shift: true, alt: false, control: false), 20, 0);
        Require(ui.View().Overlay!.DetailScroll > 0, "Shift+DownArrow scrolls right documentation pane");
        var midScroll = ui.View().Overlay!.DetailScroll;

        var rightCol = frame0.Mouse.ChatOffsetX + frame0.Mouse.PickerDetailStartCol + 2;
        var rightRow = frame0.Mouse.PickerTop + 2;
        var wheelDown = new MouseEvent(0, rightCol, rightRow, false, MouseWheel.Down, false, false);
        ui.Mouse(wheelDown, frame0.ViewportRows, frame0.MaxScroll, frame0.PickerRows, MouseHit.None);
        Require(ui.View().Overlay!.DetailScroll > midScroll, "mouse wheel over right pane scrolls command documentation");

        // Verify scrolled view exposes deeper detailed sections (示例 / 快捷键).
        var frameScrolled = layout.Arrange(ui.View() with
        {
            Overlay = ui.View().Overlay! with { DetailScroll = frame0.Mouse.PickerDetailMaxScroll }
        }, 110, 22);
        var scrolledText = string.Join('\n', frameScrolled.Rows.Select(r => r.Text));
        Require(scrolledText.Contains("示例", StringComparison.Ordinal) &&
                scrolledText.Contains("/settings rendering", StringComparison.Ordinal),
            "scrolling right pane reveals detailed examples and hints");

        // Switching selected command on the left resets right-pane scroll back to 0.
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        for (var i = 0; i < 9; i++) ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 20, 0);
        ui.Key(new('/', (ConsoleKey)0, false, false, false), 20, 0);
        var allSlashFrame = layout.Arrange(ui.View(), 110, 22);
        ui.UpdateLayoutMetrics(110, 0, 0, 0, 0, allSlashFrame);
        ui.Key(new('\0', ConsoleKey.DownArrow, shift: true, alt: false, control: false), 20, 0);
        ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
        Eq(0, ui.View().Overlay!.DetailScroll, "moving to another slash command resets right-pane scroll to top");
    }

    private static void ComposerMarkdownPreviewToggle()
    {
        var session = new NavSession([]);
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        var markdown = "# 标题一\n\n包含 **加粗** 与 `code` 以及 $E=mc^2$";
        ui.PasteText(markdown);
        Eq(markdown, ui.View().Draft, "raw markdown draft populated");
        Eq(false, ui.View().ComposerMarkdownPreview, "composer starts in raw edit mode");

        // Press Alt+M -> enters Markdown preview mode without mutating raw draft.
        ui.Key(new('m', ConsoleKey.M, shift: false, alt: true, control: false), 20, 0);
        var previewView = ui.View();
        Eq(true, previewView.ComposerMarkdownPreview, "Alt+M toggles composer Markdown preview ON");
        Eq(markdown, previewView.Draft, "toggling preview keeps raw draft intact");

        var previewFrame = layout.Arrange(previewView, 100, 26);
        ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, previewFrame);
        Eq(-1, previewFrame.CursorRow, "text cursor hides during Markdown preview");
        var previewText = string.Join('\n', previewFrame.Rows.Select(r => r.Text));
        Require(previewText.Contains("MD 预览", StringComparison.Ordinal) &&
                previewText.Contains("标题一", StringComparison.Ordinal) &&
                previewText.Contains("加粗", StringComparison.Ordinal) &&
                !previewText.Contains("**加粗**", StringComparison.Ordinal) &&
                previewText.Contains("$E=mc^2$", StringComparison.Ordinal),
            "composer Markdown preview renders Markdown formatting while keeping non-Markdown math literal");
        Require(previewFrame.Rows.All(r => r.Images is null),
            "composer Markdown preview renders Markdown only with zero graphics/formula images");
        Require(previewFrame.Rows.Any(r => r.Spans?.Any(s =>
                s.Ink is Ink.Heading or Ink.Heading1 && s.Text.Contains("标题一", StringComparison.Ordinal)) == true),
            "composer Markdown preview applies Heading1/Heading ink to headings");

        // Typing a normal character in preview mode does not corrupt the hidden raw draft.
        ui.Key(new('x', ConsoleKey.X, false, false, false), 20, 0);
        Eq(markdown, ui.View().Draft, "typing in preview mode preserves raw draft verbatim");
        Eq(true, ui.View().ComposerMarkdownPreview, "typing a normal key keeps preview mode active");

        // Press Alt+M again -> returns to original editable raw format.
        ui.Key(new('m', ConsoleKey.M, shift: false, alt: true, control: false), 20, 0);
        var rawView = ui.View();
        Eq(false, rawView.ComposerMarkdownPreview, "second Alt+M exits preview back to raw format");
        Eq(markdown, rawView.Draft, "raw draft completely intact after round-trip");
        var rawFrame = layout.Arrange(rawView, 100, 26);
        Require(rawFrame.CursorRow >= 0 && rawFrame.Rows.Any(r => r.Text.Contains("**加粗**", StringComparison.Ordinal)),
            "raw edit mode restores caret and raw Markdown markers");
    }

    private static void UserMarkdownAndMonoImageSubmitFix()
    {
        // 1. PromptDocument strips the auto-inserted space after an empty-expansion image atom.
        var composer = new Composer();
        composer.InsertAttachmentAtom(ComposerAtomKind.Image, "shot.png", "shot.png", "");
        composer.InsertLiteralText("看来我缺字了");
        Eq("[📷 #1] 看来我缺字了", composer.Text, "composer draft has chip + separator space");
        var doc = composer.BuildPromptDocument();
        Eq("看来我缺字了", doc.ToModelText(), "empty-expansion image chip strips trailing separator space");
        Eq("看来我缺字了", doc.ToVerbatimText(), "verbatim text also has no stray leading space");

        // 2. Submitted user message auto-renders pure Markdown (bold/heading/code) without rendering math/diagrams.
        var tinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAADklEQVR4nGNg+M/AAAQAAf8D/wUAAAAASUVORK5CYII=");
        var userLine = new TuiLine("user",
            "## 需求说明\n请看 **关键点** 和 `foo()` 以及 $\\alpha + \\beta$\n[图片 × 1]",
            Images: [new TuiImage("shot.png", "image/png", tinyPng, MaxRows: 8)]);
        var monoMath = new FormulaRenderOptions(ColorMode: "mono", InlineMode: "unicode");
        var view = new TuiView("C:/project", "s1", "model", "就绪", [userLine], "", 0, 0, null,
            MathOptions: monoMath, GraphicsMode: "off");
        var frame = new TerminalLayout().Arrange(view, 90, 26, cell: null);
        var allText = string.Join('\n', frame.Rows.Select(r => r.Text));
        Require(allText.Contains("需求说明", StringComparison.Ordinal) &&
                allText.Contains("关键点", StringComparison.Ordinal) &&
                !allText.Contains("**关键点**", StringComparison.Ordinal) &&
                allText.Contains("$\\alpha + \\beta$", StringComparison.Ordinal),
            "submitted user message renders pure Markdown while keeping math literal");
        Require(frame.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.ToolWarn && s.Text.Contains("图片 × 1", StringComparison.Ordinal)) == true),
            "submitted user message preserves amber chip styling on [图片 × 1]");
        Require(frame.Rows.All(r => r.Images is null),
            "mono/text-only mode suppresses blurry half-block mosaic for attached user images");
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
