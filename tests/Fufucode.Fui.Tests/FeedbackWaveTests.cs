using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using SkiaSharp;

namespace Fufucode.Fui.Tests;

internal static class FeedbackWaveTests
{
    internal static async Task RunAsync()
    {
        EffortTiersAndAliases();
        DualResizableSidebarsStaticTabsAndTimelineTicks();
        BoxedCjkTablesAndMermaid2D();
        UnrestrictedImagesAndUnderscorePreservation();
        TranscriptMouseDragDoubleClickAndOsc52Copy();
        PerCardToolClickAndScrollAnchorPreservation();
        OmpAnimationsDocksAndSlashParity();
        HardwareScrollRegionDiffSafety();
        await AsyncLiveSteerDetachesRunCommandAsync();
    }

    private static void EffortTiersAndAliases()
    {
        Eq(6, FuiThinkingLevels.All.Length, "six canonical effort levels including xhigh");
        Eq("xhigh", FuiThinkingLevels.Normalize("很高"), "Chinese 很高 normalizes to xhigh");
        Eq("max", FuiThinkingLevels.Normalize("最高"), "Chinese 最高 normalizes to max");
        Eq("off", FuiThinkingLevels.Normalize("关"), "Chinese 关 normalizes to off");
        Require(FuiThinkingLevels.Format("xhigh").Contains("很高", StringComparison.Ordinal), "xhigh formats with 很高");
        var ordered = FuiThinkingLevels.OrderWithOff(["high", "low", "max", "xhigh", "medium"]);
        Eq("off,low,medium,high,xhigh,max", string.Join(',', ordered), "OrderWithOff preserves canonical 6-tier order");
    }

    private static void DualResizableSidebarsStaticTabsAndTimelineTicks()
    {
        var lines = new TuiLine[]
        {
            new("user", "第一轮问题"),
            new("assistant", string.Join('\n', Enumerable.Range(1, 20).Select(i => $"回复 A-{i}"))),
            new("user", "第二轮问题"),
            new("assistant", string.Join('\n', Enumerable.Range(1, 20).Select(i => $"回复 B-{i}"))),
            new("user", "第三轮问题"),
            new("assistant", string.Join('\n', Enumerable.Range(1, 20).Select(i => $"回复 C-{i}")))
        };
        var store = FuiSettingsStore.CreateEphemeral();
        var ui = new TuiController(new WaveSession(lines), CancellationToken.None, settings: store);
        var layout = new TerminalLayout();

        // Open BOTH panel l and panel r!
        Type(ui, "/panel l info");
        Submit(ui);
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 40);
        Type(ui, "/panel r plan");
        Submit(ui);
        Require(ui.SidePanelOpen && ui.RightPanelOpen, "both panel l and panel r can stay open simultaneously");

        var frame = layout.Arrange(ui.View(), 140, 26);
        ui.UpdateLayoutMetrics(140, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
            frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
        Require(frame.Mouse.SidebarWidth >= FuiSidePanelCatalog.MinPanelColumns &&
                frame.Mouse.RightSidebarWidth >= FuiSidePanelCatalog.MinPanelColumns,
            "dual sidebars both receive painted columns");
        Require(frame.Mouse.LeftDividerColumn == frame.Mouse.SidebarWidth &&
                frame.Mouse.RightDividerColumn > frame.Mouse.ChatOffsetX,
            "both left and right dividers publish hit columns");

        // Static-order bright tabs: verify coordinates DO NOT move when switching tabs, and inactive tabs are NOT Ink.Quiet.
        var zonesBefore = frame.Mouse.SidebarTabZones!.ToDictionary(z => z.Action, z => (z.Start, z.End));
        Require(zonesBefore.ContainsKey("info") && zonesBefore.ContainsKey("plan") && zonesBefore.ContainsKey("changes"),
            "all tabs are present in static bar");
        Require(zonesBefore["info"].Start < zonesBefore["plan"].Start &&
                zonesBefore["plan"].Start < zonesBefore["changes"].Start,
            "tabs stay in fixed catalog order");
        var tabRowSpans = frame.Rows[0].Spans!;
        Require(tabRowSpans.Any(s => s.Text.Contains("计划", StringComparison.Ordinal) && s.Ink != Ink.Quiet),
            "inactive sidebar tabs are bright and readable, not Ink.Quiet");

        var planClick = new MouseEvent(0, zonesBefore["plan"].Start, 0, false, MouseWheel.None, false, true);
        ui.Mouse(planClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, planClick));
        Eq("plan", ui.SidePanelId, "clicking plan tab activates plan");
        var frameAfterTab = layout.Arrange(ui.View(), 140, 26);
        var zonesAfter = frameAfterTab.Mouse!.SidebarTabZones!.ToDictionary(z => z.Action, z => (z.Start, z.End));
        Eq(zonesBefore["info"], zonesAfter["info"], "info tab X coordinates never jump after clicking plan");
        Eq(zonesBefore["plan"], zonesAfter["plan"], "plan tab X coordinates never jump after clicking plan");

        // Dragging the left divider resizes panel l width live and persists on release!
        var ratioBefore = ui.SidePanelRatio;
        var divDown = new MouseEvent(0, frameAfterTab.Mouse.LeftDividerColumn, 5, false, MouseWheel.None, false, true);
        var divHit = MouseInput.HitTest(frameAfterTab.Mouse, divDown);
        Eq(MouseHitKind.SidebarDividerLeft, divHit.Kind, "left divider hit detected");
        ui.Mouse(divDown, frameAfterTab.ViewportRows, frameAfterTab.MaxScroll, frameAfterTab.PickerRows, divHit);
        ui.Mouse(new MouseEvent(32, frameAfterTab.Mouse.LeftDividerColumn + 8, 5, false, MouseWheel.None, true, false),
            frameAfterTab.ViewportRows, frameAfterTab.MaxScroll, frameAfterTab.PickerRows, MouseHit.None);
        ui.Mouse(new MouseEvent(0, frameAfterTab.Mouse.LeftDividerColumn + 8, 5, true, MouseWheel.None, false, false),
            frameAfterTab.ViewportRows, frameAfterTab.MaxScroll, frameAfterTab.PickerRows, MouseHit.None);
        Require(ui.SidePanelRatio > ratioBefore, "dragging left divider widens panel l");
        Eq(ui.SidePanelRatio, store.Current.SidePanelRatio, "releasing divider drag persists ratio");

        // Collapsible 会话刻度 inside panel on chat-facing edge: default expanded, clickable ticks jump, toggle icon collapses/re-expands!
        Require(ui.SidePanelTimeline && ui.RightPanelTimeline, "conversation timeline ticks default expanded");
        var tickFrame = layout.Arrange(ui.View(), 140, 26);
        Require(tickFrame.Mouse!.LeftTimelineTicks is { Count: >= 2 } &&
                tickFrame.Mouse.LeftTimelineStartCol == tickFrame.Mouse.SidebarWidth - FuiSidePanelCatalog.TimelineColumns,
            "left timeline ticks are fixed inside left panel on chat-facing edge");
        Require(tickFrame.Mouse.RightTimelineStartCol == 0,
            "right timeline ticks are fixed inside right panel on chat-facing edge");

        // Click earliest tick to jump up in history.
        var topTick = tickFrame.Mouse.LeftTimelineTicks!.OrderBy(kv => kv.Key).First();
        var tickClick = new MouseEvent(0, tickFrame.Mouse.LeftTimelineStartCol + 1, topTick.Key, false, MouseWheel.None, false, true);
        var tickHit = MouseInput.HitTest(tickFrame.Mouse, tickClick);
        Eq(MouseHitKind.TimelineTick, tickHit.Kind, "clicking timeline tick hits TimelineTick");
        ui.Mouse(tickClick, tickFrame.ViewportRows, tickFrame.MaxScroll, tickFrame.PickerRows, tickHit);
        Require(ui.View().Scroll > 0, "clicking earlier timeline tick scrolls transcript to that turn");

        // Click top toggle icon to collapse, then click again to restore!
        var toggleZone = tickFrame.Mouse.LeftTimelineToggle!.Value;
        var toggleClick = new MouseEvent(0, toggleZone.Start, 0, false, MouseWheel.None, false, true);
        var toggleHit = MouseInput.HitTest(tickFrame.Mouse, toggleClick);
        Eq(MouseHitKind.TimelineToggle, toggleHit.Kind, "clicking timeline icon hits TimelineToggle");
        ui.Mouse(toggleClick, tickFrame.ViewportRows, tickFrame.MaxScroll, tickFrame.PickerRows, toggleHit);
        Eq(false, ui.SidePanelTimeline, "clicking timeline icon collapses ticks inside panel");

        var collapsedFrame = layout.Arrange(ui.View(), 140, 26);
        Eq(-1, collapsedFrame.Mouse!.LeftTimelineStartCol, "collapsed timeline gives width back to panel");
        var expandZone = collapsedFrame.Mouse.LeftTimelineToggle!.Value;
        var expandClick = new MouseEvent(0, expandZone.Start, 0, false, MouseWheel.None, false, true);
        ui.Mouse(expandClick, collapsedFrame.ViewportRows, collapsedFrame.MaxScroll, collapsedFrame.PickerRows,
            MouseInput.HitTest(collapsedFrame.Mouse, expandClick));
        Eq(true, ui.SidePanelTimeline, "clicking collapsed timeline icon brings ticks back");
    }

    private static void BoxedCjkTablesAndMermaid2D()
    {
        const string tableMd = """
            | 输入形态 | 支持 | 备注 |
            | --- | --- | --- |
            | 围栏代码块 | 是 | 需带语言标签 |
            | GFM 表格 | 是 | 列不宜过多 |
            | 远程图片 | 是 | 支持自动缓存 |
            """;
        var md = new MarkdownLines();
        md.Project(tableMd, 76);
        var rows = Enumerable.Range(0, md.Count).Select(i => md[i].Text).ToArray();
        Require(rows.Length == 7, $"expected 7 boxed table rows, got {rows.Length}");
        var topWidth = TerminalText.Width(rows[0]);
        Require(rows.All(r => TerminalText.Width(r) == topWidth),
            "every boxed CJK table border and data row has exact identical display width");
        Require(rows[0].StartsWith('┌') && rows[0].EndsWith('┐') &&
                rows[2].StartsWith('├') && rows[2].EndsWith('┤') &&
                rows[^1].StartsWith('└') && rows[^1].EndsWith('┘'),
            "boxed table renders complete top, middle and bottom Unicode borders");

        const string seq = """
            sequenceDiagram
            participant 用户
            participant Agent
            participant 终端
            用户->>Agent: 请显示这个
            Agent->>终端: 输出 Markdown
            终端-->>用户: 渲染为界面
            """;
        Require(MermaidDiagram.TryRender(seq, 80, out var seqLines, out _), "CJK sequenceDiagram renders");
        var seqText = string.Join('\n', seqLines);
        Require(seqText.Contains("用户", StringComparison.Ordinal) &&
                seqText.Contains("Agent", StringComparison.Ordinal) &&
                seqText.Contains("终端", StringComparison.Ordinal) &&
                seqText.Contains("请显示这个", StringComparison.Ordinal) &&
                seqText.Contains('┌') && seqText.Contains('│') && seqText.Contains('▶') && seqText.Contains('◀'),
            "sequenceDiagram renders true 2D boxes, lifelines, and directional arrows");
    }

    private static void UnrestrictedImagesAndUnderscorePreservation()
    {
        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        var root = Directory.CreateDirectory(Path.Combine(baseDir, "fui-wave-img-" + Guid.NewGuid().ToString("N")));
        try
        {
            var project = root.CreateSubdirectory("proj").FullName;
            var data = root.CreateSubdirectory("data").FullName;
            var pixpinDir = root.CreateSubdirectory("PixPinTemp").FullName;
            var imgPath = Path.Combine(pixpinDir, "PixPin_2026-11-30_20-32-16.png");
            using (var bmp = new SKBitmap(16, 12, SKColorType.Bgra8888, SKAlphaType.Premul))
            {
                bmp.Erase(new SKColor(0x22, 0xD3, 0xEE, 0xFF));
                using var skImg = SKImage.FromBitmap(bmp);
                File.WriteAllBytes(imgPath, skImg.Encode(SKEncodedImageFormat.Png, 100).ToArray());
            }

            var files = new ProjectFiles(project, data);
            var resolved = files.TryReadDisplayImage(imgPath);
            Require(resolved is { MimeType: "image/png", Bytes.Length: > 0 },
                "TryReadDisplayImage resolves external absolute local image path");

            // Render bare absolute image path in user message WITHOUT SIXEL -> TrueColor half-block fallback!
            var layout = new TerminalLayout();
            var view = new TuiView(project, "s1", "m", "就绪",
                [new("user", $"{imgPath} 这个试试")], "", 0, 0, null,
                ResolveImage: files.TryReadDisplayImage);
            var frame = layout.Arrange(view, 90, 30, cell: null);
            Require(frame.Rows.Any(r => r.Images is { Count: > 0 } && r.Images.Any(img => img.Sixel.Contains('▀'))),
                "bare external image path in user message renders via half-block fallback without SIXEL");

            // Missing file fallback MUST preserve underscores literally (never stripped as italics!).
            var missingView = new TuiView(project, "s1", "m", "就绪",
                [new("assistant", "![截图](missing_2026-11-30_20-32-16.png)")], "", 0, 0, null,
                ResolveImage: _ => null);
            var missingFrame = layout.Arrange(missingView, 90, 20, cell: null);
            Require(missingFrame.Rows.Any(r => r.Text.Contains("missing_2026-11-30_20-32-16.png", StringComparison.Ordinal)),
                "image fallback keeps underscores verbatim without italic stripping");
        }
        finally { root.Delete(true); }
    }

    private static void TranscriptMouseDragDoubleClickAndOsc52Copy()
    {
        var clip = new MemoryClipboard();
        string? osc52 = null;
        var lines = new TuiLine[]
        {
            new("assistant", "AlphaToken BetaToken GammaToken\n第二行测试内容")
        };
        var ui = new TuiController(new WaveSession(lines), CancellationToken.None,
            clipboard: clip, osc52Copy: text => osc52 = text);
        var layout = new TerminalLayout();
        var frame = layout.Arrange(ui.View(), 80, 20);
        ui.UpdateLayoutMetrics(80, 0, 0, 0, 0, frame);

        var rowIdx = Array.FindIndex(frame.Rows, r => r.Text.Contains("AlphaToken", StringComparison.Ordinal));
        Require(rowIdx >= 0, "target transcript row found");
        var betaStart = frame.Rows[rowIdx].Text.IndexOf("BetaToken", StringComparison.Ordinal);
        Require(betaStart >= 0, "BetaToken column found");

        // Double-click on BetaToken then release -> copies whole word via clipboard + OSC 52!
        var press1 = new MouseEvent(0, betaStart + 2, rowIdx, false, MouseWheel.None, false, true);
        var hit1 = MouseInput.HitTest(frame.Mouse, press1);
        ui.Mouse(press1, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit1);
        ui.Mouse(new MouseEvent(0, betaStart + 2, rowIdx, true, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        var press2 = new MouseEvent(0, betaStart + 2, rowIdx, false, MouseWheel.None, false, true);
        ui.Mouse(press2, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, press2));
        ui.Mouse(new MouseEvent(0, betaStart + 2, rowIdx, true, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq("BetaToken", clip.LastText, "double-click copies exact word to clipboard");
        Eq("BetaToken", osc52, "double-click also emits OSC 52 clipboard copy");

        // Click + drag across multiple characters -> highlights in Ink.Selection & copies on release!
        clip.LastText = null;
        var dragStart = new MouseEvent(0, betaStart, rowIdx, false, MouseWheel.None, false, true);
        // Move column slightly away from last double-click so it starts a fresh single-click drag.
        var alphaStart = frame.Rows[rowIdx].Text.IndexOf("AlphaToken", StringComparison.Ordinal);
        dragStart = new MouseEvent(0, alphaStart, rowIdx, false, MouseWheel.None, false, true);
        ui.Mouse(dragStart, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, dragStart));
        ui.Mouse(new MouseEvent(32, alphaStart + 10, rowIdx, false, MouseWheel.None, true, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        var highlighted = layout.Arrange(ui.View(), 80, 20);
        Require(highlighted.Rows[rowIdx].Spans?.Any(s => s.Ink == Ink.Selection) == true,
            "active drag renders Ink.Selection highlight in frame");
        ui.Mouse(new MouseEvent(0, alphaStart + 10, rowIdx, true, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq("AlphaToken", clip.LastText, "drag-release copies selected range");
    }

    private static void PerCardToolClickAndScrollAnchorPreservation()
    {
        var lines = new List<TuiLine>
        {
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"a.cs"}""", ToolCallStatus.Completed, null, "BODY-ALPHA")),
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"b.cs"}""", ToolCallStatus.Completed, null, "BODY-BETA"))
        };
        for (var i = 0; i < 30; i++) lines.Add(new("assistant", $"后续回复行 {i}"));

        var ui = new TuiController(new WaveSession(lines), CancellationToken.None);
        var layout = new TerminalLayout();
        var init = layout.Arrange(ui.View(), 80, 16);
        // Scroll to the very top so both tool cards are visible near the top of viewport.
        ui.ScrollTo(init.MaxScroll + 5);
        var scrolled = layout.Arrange(ui.View(), 80, 16);
        Require(scrolled.Mouse?.ToolRowBlocks is { Count: >= 2 }, "both tool rows expose exact block indices");
        var firstToolRow = scrolled.Mouse!.ToolRowBlocks!.First(kv => kv.Value == 0).Key;

        // Click ONLY the first tool card -> ONLY card 0 expands; card 1 remains collapsed; scroll stays anchored!
        var click = new MouseEvent(0, 2, firstToolRow, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(scrolled.Mouse, click);
        Eq(MouseHitKind.Tool, hit.Kind, "tool card click hits Tool");
        Eq(0, hit.Index, "tool card click carries exact block index 0");
        ui.Mouse(click, scrolled.ViewportRows, scrolled.MaxScroll, scrolled.PickerRows, hit);

        var viewAfter = ui.View();
        Eq(false, viewAfter.ExpandTools, "per-card click does NOT toggle global ExpandTools");
        Require(viewAfter.ToolOverrides is not null && viewAfter.ToolOverrides[0] == "compact" && !viewAfter.ToolOverrides.ContainsKey(1),
            "only clicked card 0 enters compact; sibling card 1 stays collapsed");
        Require(ui.TakeScrollAnchorRequest(out var anchorRow) && anchorRow == firstToolRow,
            "per-card toggle requests scroll anchor preservation at clicked row");
        Require(viewAfter.Scroll > 0, "per-card toggle never jumps back to latest (scroll 0)");
    }

    private static void OmpAnimationsDocksAndSlashParity()
    {
        var planSnippet = "# 当前执行计划（Task Plan）\n[x] 步骤 1: 审计源码 (completed)\n[>] 步骤 2: 实现功能 (in_progress)\n[ ] 步骤 3: 验证部署 (pending)";
        var session = new WaveSession([], planSnippet);
        var ui = new TuiController(session, CancellationToken.None);
        session.Emit(new TuiEvent.Status("运行中", true));
        session.Emit(new TuiEvent.Message("t1", "thinking", "先检查依赖\n正在分析并发调度路径"));
        session.Emit(new TuiEvent.QueueUpdated([new FuiQueueEntry("请顺便检查测试", Steering: true)]));
        ui.Update();

        var layout = new TerminalLayout();
        var frame = layout.Arrange(ui.View(), 100, 30);
        var text = string.Join('\n', frame.Rows.Select(r => r.Text));
        Require(text.Contains("TODO 1/3", StringComparison.Ordinal) && text.Contains("实现功能", StringComparison.Ordinal),
            "above-composer Plan/Todo dock renders live plan items");
        Require(text.Contains("Thinking", StringComparison.Ordinal) && text.Contains("正在分析并发调度路径", StringComparison.Ordinal),
            "1-line live streaming Thinking preview renders above composer");
        Require(text.Contains("Working…", StringComparison.Ordinal),
            "OMP-style Working... animation renders above composer");
        Require(text.Contains("插队: 请顺便检查测试", StringComparison.Ordinal),
            "queued/steering pill bar renders above composer");

        // /todo hide hides plan dock; /todo expand restores expanded mode.
        Type(ui, "/todo hide");
        Submit(ui);
        Eq("hide", ui.PlanDockMode, "/todo hide hides plan dock");
        Type(ui, "/todo expand");
        Submit(ui);
        Eq("expanded", ui.PlanDockMode, "/todo expand expands plan dock");

        // OMP slash aliases resolve properly.
        Require(FuiCommands.Get("clear")?.Id == "new", "/clear aliases /new");
        Require(FuiCommands.Get("effort")?.Id == "thinking", "/effort aliases /thinking");
        Require(FuiCommands.Get("hotkeys")?.Id == "keys", "/hotkeys aliases /keys");
        Require(FuiCommands.Get("exit")?.Id == "quit", "/exit aliases /quit");
        Require(FuiCommands.Get("compact")?.Id == "compact", "/compact is registered");
        Require(FuiCommands.Get("bg")?.Id == "bg", "/bg is registered");

        // Direct /theme dark argument applies immediately.
        Type(ui, "/theme light");
        Submit(ui);
        Eq("light", ui.View().Theme, "/theme light applies directly without picker");
    }

    private static void HardwareScrollRegionDiffSafety()
    {
        var lines = Enumerable.Range(1, 35).Select(i => new TuiLine("assistant", $"scroll line {i}")).ToArray();
        var layout = new TerminalLayout();
        var baseView = new TuiView("C:/demo", "S1", "m", "就绪", lines, "", 0, 10, null);
        var f1 = layout.Arrange(baseView, 80, 20);
        var f2 = layout.Arrange(baseView with { Scroll = 11 }, 80, 20);
        var fullWidthDiff = TerminalSurface.Diff(f1, f2, true);
        Require(fullWidthDiff.Contains("\x1b[", StringComparison.Ordinal) && fullWidthDiff.Contains("T\x1b[r", StringComparison.Ordinal),
            "full-width 1-line scroll uses DECSTBM hardware scroll region");

        // With sidebar open, DECSTBM MUST NOT fire (would corrupt sidebar!).
        var side = new FuiSidePanelView("info", false, false, 0.28, 0,
            [new("info", "ⓘ", "信息", "信")], [new("panel")], "hint");
        var s1 = layout.Arrange(baseView with { SidePanel = side }, 120, 20);
        var s2 = layout.Arrange(baseView with { Scroll = 11, SidePanel = side }, 120, 20);
        var sidebarDiff = TerminalSurface.Diff(s1, s2, true);
        Require(!sidebarDiff.Contains("T\x1b[r", StringComparison.Ordinal) && !sidebarDiff.Contains("S\x1b[r", StringComparison.Ordinal),
            "DECSTBM hardware scroll is safely disabled when sidebars are open");
    }

    private static async Task AsyncLiveSteerDetachesRunCommandAsync()
    {
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowCmd = new TaskCompletionSource<PureToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelCalls = 0;
        var seenSteerInSecondCall = false;

        var model = new SteerTestModelClient((req, _) =>
        {
            var n = Interlocked.Increment(ref modelCalls);
            if (n == 1)
            {
                return Task.FromResult(new PureModelResponse(
                    "正在运行耗时测试",
                    [new PureToolCall("call-slow-1", "run_command", """{"command":"gradlew.bat test"}""")]));
            }
            seenSteerInSecondCall = req.Messages.Any(m => m.Role == PureAgentRole.User && m.Content.Contains("别等了先回答我", StringComparison.Ordinal));
            return Task.FromResult(PureModelResponse.FromText("收到插话，已立刻回复，后台命令继续执行！"));
        });
        var dispatcher = new SteerTestDispatcher((call, _) =>
        {
            toolStarted.TrySetResult();
            return releaseSlowCmd.Task;
        });

        await using var session = new NativeCSharpChatSession(model, dispatcher, modelId: "steer-test");
        await session.SetExecutionModeAsync("full");
        var settled = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bgNotices = new List<string>();
        var bgCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Event += (_, ev) =>
        {
            if (ev is SessionEvent.TurnSettled ts) settled.TrySetResult(ts);
        };
        session.BackgroundCommandsChanged += (cmds, notice) =>
        {
            if (notice is not null) bgNotices.Add(notice);
            if (cmds.Count == 0 && notice is not null && notice.Contains("后台已完成", StringComparison.Ordinal))
                bgCompleted.TrySetResult();
        };

        await session.SendAsync("运行耗时测试");
        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Steer WHILE run_command is STILL blocked!
        await session.SteerAsync("别等了先回答我");
        var turnResult = await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Eq(SessionOutcome.Completed, turnResult.Outcome, "turn finishes answering steer without waiting for slow run_command");
        Require(seenSteerInSecondCall, "model immediately received the user steer message");
        Eq(1, session.BackgroundCommands.Count, "slow run_command stayed alive in background");

        // Now let the slow command finish in background -> completion notice fires!
        releaseSlowCmd.SetResult(new PureToolResult("call-slow-1", true, "BUILD SUCCESSFUL"));
        await bgCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Eq(0, session.BackgroundCommands.Count, "completed background command cleared from active list");
        Require(bgNotices.Any(n => n.Contains("后台已完成", StringComparison.Ordinal)), "background completion notice emitted");
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 40);
    }

    private static void Submit(TuiController ui) =>
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 40);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class MemoryClipboard : IFuiClipboard
    {
        public string? LastText;
        public FuiClipboardResult CopyText(string text) { LastText = text; return new(true, text.Length, System.Text.Encoding.UTF8.GetByteCount(text), null); }
        public bool TryReadText(out string text, out string? error) { text = LastText ?? ""; error = null; return LastText is not null; }
    }

    private sealed class WaveSession(IReadOnlyList<TuiLine> history, string? planSnippet = null) : ITuiSession, IFuiPlanSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => @"C:\Projects\Fufucode";
        public string Id => "wave-test";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => history;
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public string? CurrentPlanSnippet => planSnippet;
        public string ExecutionMode => "full";
        public void Emit(TuiEvent ev) => _events.Writer.TryWrite(ev);
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SteerTestModelClient(Func<PureModelRequest, CancellationToken, Task<PureModelResponse>> handler) : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            handler(request, cancellationToken);
    }

    private sealed class SteerTestDispatcher(Func<PureToolCall, CancellationToken, Task<PureToolResult>> handler) : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            handler(call, cancellationToken);
    }
}
