using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using SkiaSharp;

namespace FuFuCode.Fui.Tests;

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
        SidebarCloseButtonsAndAltLToggle();
        EnterV1MigrationAndWin32ShortParams();
        PromptParityAndImmutablePrefix();
        await SharedSessionSyncTurnLockAndToolPairingAsync();
        IncrementalMarkdownExactnessAndScrollPerf();
        DualSidebarPartialDiffSgrCoalescingAndSubBandScroll();
        IncrementalRichRowsAndPasteFlushExactness();
        TimelinePreviewPagingScrollAndEscapeRestore();
        ToolCardGroupingAndDetailedBoxLayout();
        FumoHeaderOnlyOncePerTurn();
        MoveCommandAliasAndDirectorySuggestions();
        await TierBConsolidationCoverageAsync();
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

        // First click on timeline strip enters 1:1 aligned session preview WITHOUT jumping yet.
        var topTick = tickFrame.Mouse.LeftTimelineTicks!.OrderBy(kv => kv.Key).First();
        var tickClick = new MouseEvent(0, tickFrame.Mouse.LeftTimelineStartCol + 1, topTick.Key, false, MouseWheel.None, false, true);
        var tickHit = MouseInput.HitTest(tickFrame.Mouse, tickClick);
        Eq(MouseHitKind.TimelineTick, tickHit.Kind, "clicking timeline tick hits TimelineTick");
        ui.Mouse(tickClick, tickFrame.ViewportRows, tickFrame.MaxScroll, tickFrame.PickerRows, tickHit);
        Eq(true, ui.SidePanelTimelinePreview, "first click on timeline enters session preview mode");
        Eq(0, ui.View().Scroll, "first click previews without jumping transcript");

        var previewFrame = layout.Arrange(ui.View(), 140, 26);
        ui.UpdateLayoutMetrics(140, previewFrame.Mouse!.SidebarWidth, previewFrame.Mouse.SidebarMaxScroll,
            previewFrame.Mouse.RightSidebarWidth, previewFrame.Mouse.RightSidebarMaxScroll, previewFrame);
        Require(previewFrame.Mouse.LeftTimelinePreviewOpen, "preview frame publishes LeftTimelinePreviewOpen");
        var alignedTick = previewFrame.Mouse.LeftTimelineTicks!.First(kv => kv.Value.TurnIndex == topTick.Value.TurnIndex);
        Require(previewFrame.Rows[alignedTick.Key].Text.Contains("#1", StringComparison.Ordinal) &&
                previewFrame.Rows[alignedTick.Key].Text.Contains("第一轮问题", StringComparison.Ordinal),
            "preview row is 1:1 row-aligned with its timeline tick");

        // Second click on the same aligned preview item jumps transcript AND restores the original panel.
        var confirmClick = new MouseEvent(0, 2, alignedTick.Key, false, MouseWheel.None, false, true);
        var confirmHit = MouseInput.HitTest(previewFrame.Mouse, confirmClick);
        Eq(MouseHitKind.TimelinePreviewItem, confirmHit.Kind, "clicking aligned preview row hits TimelinePreviewItem");
        ui.Mouse(confirmClick, previewFrame.ViewportRows, previewFrame.MaxScroll, previewFrame.PickerRows, confirmHit);
        Require(ui.View().Scroll > 0, "second click on same preview item jumps transcript to that turn");
        Eq(false, ui.SidePanelTimelinePreview, "second click restores original sidebar panel");
        Eq("plan", ui.SidePanelId, "restored panel keeps previously active tab");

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
        Require(rows.Length == 9, $"expected 9 boxed table rows with OMP row separators, got {rows.Length}");
        var topWidth = TerminalText.Width(rows[0]);
        Require(rows.All(r => TerminalText.Width(r) == topWidth),
            "every boxed CJK table border and data row has exact identical display width");
        Require(rows[0].StartsWith('┌') && rows[0].EndsWith('┐') &&
                rows[2].StartsWith('├') && rows[2].EndsWith('┤') &&
                rows[4].StartsWith('├') && rows[4].EndsWith('┤') &&
                rows[^1].StartsWith('└') && rows[^1].EndsWith('┘'),
            "boxed table renders complete top, middle, inter-row and bottom Unicode borders");

        // Multi-line CJK table wrapping (OMP table.ts port): never truncate cells with '…'!
        const string multiLineMd = """
            | 工具 | 功能 | 优点 | 局限 |
            | --- | --- | --- | --- |
            | read_file | 读取已知路径的文本文件，支持按行范围精确分段读取 | 适合精确查看代码，输出可控，避免上下文爆炸 | 需要先知道文件路径，不能用于目录遍历 |
            | write_file | 新建文件或完整覆盖文件，并自动创建父目录 | 生成新文件很方便，适合一次写入完整内容 | 覆盖已有文件的风险较高，不能只改局部 |
            | edit_file | 按 old_string 和 new_string 精确替换文本 | 适合安全修改已有代码，支持 CRLF 保留 | 依赖原文锚点稳定且唯一，代码已改则失败 |
            """;
        var multi = new MarkdownLines();
        multi.Project(multiLineMd, 68);
        var multiRows = Enumerable.Range(0, multi.Count).Select(i => multi[i].Text).ToArray();
        Require(multiRows.Length > 12, $"multi-line table must wrap into multiple rows per entry, got {multiRows.Length}");
        var multiWidth = TerminalText.Width(multiRows[0]);
        Require(multiWidth <= 68 && multiRows.All(r => TerminalText.Width(r) == multiWidth),
            "every wrapped multi-line table row keeps exact uniform display width within viewport");
        var joinedMulti = string.Join('\n', multiRows);
        Require(!joinedMulti.Contains('…'), "multi-line table cells wrap cleanly without ellipsis truncation");
        // Reassemble each column vertically across wrapped rows to confirm 100% of text is preserved per column.
        var colStreams = new string[4];
        for (var c = 0; c < 4; c++) colStreams[c] = "";
        foreach (var r in multiRows)
        {
            if (!r.StartsWith('│')) continue;
            var parts = r.Split('│');
            if (parts.Length < 5) continue;
            for (var c = 0; c < 4; c++) colStreams[c] += parts[c + 1].Trim();
        }
        Require(colStreams[0].Contains("read_file", StringComparison.Ordinal) &&
                colStreams[0].Contains("write_file", StringComparison.Ordinal) &&
                colStreams[0].Contains("edit_file", StringComparison.Ordinal) &&
                colStreams[1].Contains("读取已知路径的文本文件，支持按行范围精确分段读取", StringComparison.Ordinal) &&
                colStreams[1].Contains("新建文件或完整覆盖文件，并自动创建父目录", StringComparison.Ordinal) &&
                colStreams[2].Contains("适合精确查看代码，输出可控，避免上下文爆炸", StringComparison.Ordinal) &&
                colStreams[3].Contains("依赖原文锚点稳定且唯一，代码已改则失败", StringComparison.Ordinal),
            "multi-line table preserves 100% of wrapped cell content across all columns");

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

        // Default CopyOnSelect == false: double-click selects whole word WITHOUT auto-copying to clipboard!
        var press1 = new MouseEvent(0, betaStart + 2, rowIdx, false, MouseWheel.None, false, true);
        var hit1 = MouseInput.HitTest(frame.Mouse, press1);
        ui.Mouse(press1, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit1);
        ui.Mouse(new MouseEvent(0, betaStart + 2, rowIdx, true, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        var press2 = new MouseEvent(0, betaStart + 2, rowIdx, false, MouseWheel.None, false, true);
        ui.Mouse(press2, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, press2));
        ui.Mouse(new MouseEvent(0, betaStart + 2, rowIdx, true, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq(null, clip.LastText, "default copyOnSelect=false does NOT auto-copy on double-click");
        Eq(null, osc52, "default copyOnSelect=false does NOT emit OSC 52 on double-click");
        Require(ui.TranscriptSelection is not null && !TranscriptSelectionHelper.IsEmpty(ui.TranscriptSelection.Value),
            "double-click keeps visual highlight ready for explicit copy");

        // Explicit right-click copies the highlighted selection via clipboard + OSC 52!
        ui.Mouse(new MouseEvent(2, betaStart + 2, rowIdx, false, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq("BetaToken", clip.LastText, "right-click copies exact selected word to clipboard");
        Eq("BetaToken", osc52, "right-click also emits OSC 52 clipboard copy");

        // Click + drag across multiple characters -> highlights in Ink.Selection, does NOT auto-copy, then Ctrl+Shift+C copies!
        clip.LastText = null;
        osc52 = null;
        var alphaStart = frame.Rows[rowIdx].Text.IndexOf("AlphaToken", StringComparison.Ordinal);
        var dragStart = new MouseEvent(0, alphaStart, rowIdx, false, MouseWheel.None, false, true);
        ui.Mouse(dragStart, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, dragStart));
        ui.Mouse(new MouseEvent(32, alphaStart + 10, rowIdx, false, MouseWheel.None, true, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        var highlighted = layout.Arrange(ui.View(), 80, 20);
        Require(highlighted.Rows[rowIdx].Spans?.Any(s => s.Ink == Ink.Selection) == true,
            "active drag renders Ink.Selection highlight in frame");
        ui.Mouse(new MouseEvent(0, alphaStart + 10, rowIdx, true, MouseWheel.None, false, false),
            frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq(null, clip.LastText, "default copyOnSelect=false does NOT auto-copy on drag-release");
        ui.Key(new('\0', ConsoleKey.C, true, false, true), frame.ViewportRows, frame.MaxScroll);
        Eq("AlphaToken", clip.LastText, "Ctrl+Shift+C copies selected range cleanly");

        // Opt-in copyOnSelect=true: drag-release auto-copies immediately for users who prefer it!
        clip.LastText = null;
        var optInStore = FuiSettingsStore.CreateEphemeral();
        optInStore.Update(s => s with { CopyOnSelect = true });
        var optInUi = new TuiController(new WaveSession(lines), CancellationToken.None,
            settings: optInStore, clipboard: clip, osc52Copy: text => osc52 = text);
        var optFrame = layout.Arrange(optInUi.View(), 80, 20);
        optInUi.UpdateLayoutMetrics(80, 0, 0, 0, 0, optFrame);
        optInUi.Mouse(dragStart, optFrame.ViewportRows, optFrame.MaxScroll, optFrame.PickerRows, MouseInput.HitTest(optFrame.Mouse, dragStart));
        optInUi.Mouse(new MouseEvent(32, alphaStart + 10, rowIdx, false, MouseWheel.None, true, false),
            optFrame.ViewportRows, optFrame.MaxScroll, optFrame.PickerRows, MouseHit.None);
        optInUi.Mouse(new MouseEvent(0, alphaStart + 10, rowIdx, true, MouseWheel.None, false, false),
            optFrame.ViewportRows, optFrame.MaxScroll, optFrame.PickerRows, MouseHit.None);
        Eq("AlphaToken", clip.LastText, "opt-in copyOnSelect=true auto-copies on drag-release");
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
        var thinkingRow = frame.Rows.LastOrDefault(r =>
            r.Text.Contains("正在分析并发调度路径", StringComparison.Ordinal) &&
            r.Text.IndexOfAny(['♩', '♪', '♫', '♬']) >= 0);
        Require(!string.IsNullOrEmpty(thinkingRow.Text) &&
                thinkingRow.Spans is { Count: > 3 } &&
                thinkingRow.Spans.Any(s => s.FgRgb is not null),
            "FuFuCode Thinking dock renders bouncing musical notes and purple fracture animation");
        var holdSpans = FuiComposerDocks.BuildFractureThinkingSpans(2400, isLightTheme: false);
        Require(string.Concat(holdSpans.Select(s => s.Text)).Contains("Thinking", StringComparison.Ordinal),
            "Thinking fracture animation reassembles cleanly to intact 'Thinking' during hold phase");
        var crackedSpans = FuiComposerDocks.BuildFractureThinkingSpans(600, isLightTheme: false);
        var crackedText = string.Concat(crackedSpans.Select(s => s.Text));
        Require(!crackedText.Contains("Thinking", StringComparison.Ordinal),
            "Thinking fracture animation cracks/fragments letters mid-wave");
        var intactRgb = FuiComposerDocks.InterpolateFracturePurple(0.0, isLightTheme: false);
        var fracturedRgb = FuiComposerDocks.InterpolateFracturePurple(1.0, isLightTheme: false);
        Require(((fracturedRgb >> 8) & 0xFF) > ((intactRgb >> 8) & 0xFF) &&
                ((fracturedRgb >> 16) & 0xFF) > ((intactRgb >> 16) & 0xFF),
            "more fractured characters fade to lighter purple");
        var workingRow = frame.Rows.FirstOrDefault(r => r.Text.Contains("Working…", StringComparison.Ordinal));
        Require(!string.IsNullOrEmpty(workingRow.Text) &&
                workingRow.Text.IndexOfAny(['▁', '▂', '▃', '▄', '▅', '▆', '▇', '█']) >= 0 &&
                workingRow.Spans is { Count: > 6 },
            "FuFuCode Working dock renders EDM equalizer bars and dark-to-bright letter sweep");
        Require(text.Contains("插队: 请顺便检查测试", StringComparison.Ordinal),
            "queued/steering pill bar renders above composer");

        // /plan hide hides plan dock; /plan expand restores expanded mode.
        Type(ui, "/plan hide");
        Submit(ui);
        Eq("hide", ui.PlanDockMode, "/plan hide hides plan dock");
        Type(ui, "/plan expand");
        Submit(ui);
        Eq("expanded", ui.PlanDockMode, "/plan expand expands plan dock");

        // Tier B consolidated 33 core commands & concise aliases.
        string[] tierBCore =
        [
            "commands", "help", "panel", "quit",
            "settings", "extensions", "doctor",
            "new", "resume", "fork", "move", "rename", "compact", "kernel",
            "model", "connect", "thinking", "capabilities",
            "mode", "steer", "queue", "stop", "retry", "jobs",
            "plan", "context", "attach", "paste", "diff", "transcript", "copy", "tools", "history"
        ];
        Require(tierBCore.All(id => FuiCommands.Get(id)?.Id == id), "all 33 Tier B core commands are registered");
        Require(FuiCommands.Get("clear")?.Id == "new", "/clear aliases /new");
        Require(FuiCommands.Get("effort")?.Id == "thinking", "/effort aliases /thinking");
        Require(FuiCommands.Get("exit")?.Id == "quit", "/exit aliases /quit");
        Require(FuiCommands.Get("q")?.Id == "quit", "/q aliases /quit");
        Require(FuiCommands.Get("ext")?.Id == "extensions", "/ext aliases /extensions");
        Require(FuiCommands.Get("plugins") is null && FuiCommands.Get("plugin") is null, "legacy /plugins and /plugin aliases are removed");
        string[] removedTierB =
        [
            "hotkeys", "bg", "paste-image", "todo", "theme", "keys", "layout", "terminal",
            "plugins", "plugin", "mcp", "skills", "agents", "outline", "links", "find",
            "stats", "usage", "info", "session", "export", "changes", "review",
            "preview", "detach", "expand", "collapse", "thoughts", "vim", "title-model",
            "tree", "reload"
        ];
        Require(removedTierB.All(id => FuiCommands.Get(id) is null),
            "all removed legacy Tier B command ids are absent");

        // Direct /settings theme argument applies immediately.
        Type(ui, "/settings theme light");
        Submit(ui);
        Eq("light", ui.View().Theme, "/settings theme light applies directly without picker");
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
        var f6 = layout.Arrange(baseView with { Scroll = 16 }, 80, 20);
        var sixLineDiff = TerminalSurface.Diff(f1, f6, true);
        Require(sixLineDiff.Contains("6T\x1b[r", StringComparison.Ordinal),
            "full-width 6-line OMP accelerated scroll still uses DECSTBM hardware scroll region");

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

    private static void SidebarCloseButtonsAndAltLToggle()
    {
        var store = FuiSettingsStore.CreateEphemeral();
        var ui = new TuiController(new WaveSession([new("user", "hello"), new("assistant", "world")]),
            CancellationToken.None, settings: store);
        var layout = new TerminalLayout();

        // Alt+L opens left sidebar in 1 key; Alt+R opens right sidebar in 1 key.
        ui.Key(new('l', ConsoleKey.L, false, true, false), 20, 40);
        Require(ui.SidePanelOpen, "Alt+L should open left sidebar");
        ui.Key(new('r', ConsoleKey.R, false, true, false), 20, 40);
        Require(ui.RightPanelOpen, "Alt+R should open right sidebar");

        var frame = layout.Arrange(ui.View(), 140, 24);
        ui.UpdateLayoutMetrics(140, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
            frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
        Require(frame.Mouse.LeftCloseZone.HasValue && frame.Mouse.RightCloseZone.HasValue,
            "both left and right sidebars should expose clickable close zones on row 1");
        var leftClose = frame.Mouse.LeftCloseZone!.Value;
        Require(frame.Rows[1].Text.Contains("×", StringComparison.Ordinal), "row 1 should visibly paint × close buttons");

        // Click left × closes left sidebar only.
        var clickLeftClose = new MouseEvent(0, leftClose.Start, 1, false, MouseWheel.None, false, true);
        var leftHit = MouseInput.HitTest(frame.Mouse, clickLeftClose);
        Eq(MouseHitKind.SidebarCloseLeft, leftHit.Kind, "clicking left × hits SidebarCloseLeft");
        ui.Mouse(clickLeftClose, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, leftHit);
        Require(!ui.SidePanelOpen && ui.RightPanelOpen, "left × closes left sidebar while keeping right open");

        // Click right × closes right sidebar.
        var frame2 = layout.Arrange(ui.View(), 140, 24);
        var rightClose2 = frame2.Mouse!.RightCloseZone!.Value;
        var clickRightClose = new MouseEvent(0, frame2.Mouse.RightSidebarStart + rightClose2.Start, 1, false, MouseWheel.None, false, true);
        var rightHit = MouseInput.HitTest(frame2.Mouse, clickRightClose);
        Eq(MouseHitKind.SidebarCloseRight, rightHit.Kind, "clicking right × hits SidebarCloseRight");
        ui.Mouse(clickRightClose, frame2.ViewportRows, frame2.MaxScroll, frame2.PickerRows, rightHit);
        Require(!ui.RightPanelOpen, "right × closes right sidebar");

        // Alt+L opens and immediately closes again (1-key symmetric toggle).
        ui.Key(new('l', ConsoleKey.L, false, true, false), 20, 40);
        Require(ui.SidePanelOpen, "Alt+L reopens left sidebar");
        ui.Key(new('l', ConsoleKey.L, false, true, false), 20, 40);
        Require(!ui.SidePanelOpen, "second Alt+L immediately closes left sidebar");
    }

    private static void EnterV1MigrationAndWin32ShortParams()
    {
        var root = Path.Combine(Path.GetTempPath(), "fui-v1-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "fui"));
        try
        {
            var settingsPath = Path.Combine(root, "fui", "settings.json");
            File.WriteAllText(settingsPath, """{"version":1,"enterScheme":"send","theme":"dark"}""");
            var store = FuiSettingsStore.Load(root);
            Eq(FuiSettings.CurrentVersion, store.Current.Version, "v1 settings auto-migrates to v2");
            Eq("newline", store.Current.EnterScheme, "v1 enterScheme=send migrates to newline");
            Eq("dark", store.Current.Theme, "other v1 preferences are preserved");
            Require(File.ReadAllText(settingsPath).Contains("\"version\": 2", StringComparison.Ordinal),
                "migrated v2 settings are persisted back to disk");

            // Explicit user choice at v2 must NOT be overwritten on reload.
            var upd = store.Update(s => s with { EnterScheme = "send" });
            Require(upd.Ok, "v2 update to send should succeed");
            var reloaded = FuiSettingsStore.Load(root);
            Eq("send", reloaded.Current.EnterScheme, "explicit v2 enterScheme=send is preserved on reload");

            // Hardened Win32 input parser: omitted parameters default cleanly per win32-input-mode spec.
            var keys = new PasteKeys();
            foreach (var ch in "\x1b[13;;13;1;8;1_") keys.Feed(new(ch, (ConsoleKey)0, false, false, false), 10);
            var ctrlEnter = keys.Read();
            Require(ctrlEnter is { Key: ConsoleKey.Enter } ke && ke.Modifiers.HasFlag(ConsoleModifiers.Control),
                "win32-input-mode Ctrl+Enter with omitted scan code decodes cleanly");

            foreach (var ch in "\x1b[13;;;1_") keys.Feed(new(ch, (ConsoleKey)0, false, false, false), 20);
            var bareEnter = keys.Read();
            Require(bareEnter is { Key: ConsoleKey.Enter, Modifiers: 0 },
                "abbreviated win32-input-mode CSI 13;;;1 _ decodes as bare Enter");

            foreach (var ch in "\x1b[13_") keys.Feed(new(ch, (ConsoleKey)0, false, false, false), 30);
            Require(keys.Read() is null, "win32-input-mode CSI 13 _ with omitted Kd=0 key-up is ignored");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void PromptParityAndImmutablePrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), "fui-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dataRoot = Path.Combine(root, "data");
            Directory.CreateDirectory(dataRoot);
            var runtime = new ExtensionRuntime(new() { DataRoot = dataRoot, Face = ExtensionFaces.Fui, Roots = [], WatchState = false });
            try
            {
                var fuiProvider = new FuiSystemPromptProvider(runtime.ComposePrompt);
                Eq(runtime.ComposePrompt(), fuiProvider.Current, "FUI and App system prompt providers must be 100% identical");
            }
            finally { runtime.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task SharedSessionSyncTurnLockAndToolPairingAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "fui-shared-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(root, "proj");
        Directory.CreateDirectory(projectDir);
        try
        {
            var layout = new AppDataLayout(Path.Combine(root, "data"));
            var appMgr = new PersistentSessionManager(layout) { ClientName = "app" };
            var fuiMgr = new PersistentSessionManager(layout) { ClientName = "fui" };

            await using var appSess = await appMgr.CreateAsync(projectDir);
            await using var fuiSess = await fuiMgr.ResumeAsync(appSess.Session.Id);
            Eq(appSess.Session.Id, fuiSess.Session.Id, "App and FUI open the exact same FUMO session concurrently");

            // Verify SessionTurnLock blocks concurrent writers and reports busy owner.
            var fumoDir = Path.Combine(layout.ProjectSessionsDirectory(appSess.Project.Id), "fumo");
            Require(SessionTurnLock.TryAcquire(fumoDir, appSess.Session.Id, "app", out var lockA, out _) && lockA is not null,
                "first turn lock acquisition succeeds");
            using (lockA)
            {
                Require(SessionTurnLock.IsBusy(fumoDir, appSess.Session.Id, out var busyOwner) &&
                        busyOwner?.Contains("app", StringComparison.Ordinal) == true,
                    "IsBusy reports active owner client name");
                var acquiredB = SessionTurnLock.TryAcquire(fumoDir, appSess.Session.Id, "fui", out var lockB, out var blocker);
                Require(!acquiredB && lockB is null && blocker?.Contains("app", StringComparison.Ordinal) == true,
                    "second concurrent turn lock is rejected with owner info");
            }
            Require(!SessionTurnLock.IsBusy(fumoDir, appSess.Session.Id, out _), "released turn lock is no longer busy");

            // Write history with a paired tool call + tool result on disk, then verify live sync + FUI tool pairing.
            var historyPath = appSess.Session.FilePath!;
            var persistedMessages = new PureAgentMessage[]
            {
                new(PureAgentRole.User, "读取配置"),
                new(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall("tc_1", "read_file", "{\"path\":\"a.txt\"}")]),
                new(PureAgentRole.Tool, "hello world", ToolCallId: "tc_1"),
                new(PureAgentRole.Assistant, "已读取完成。")
            };
            var journal = new KernelEventLog(); journal.Bind(historyPath);
            foreach (var message in persistedMessages) journal.Append(new("message", Message: message));
            journal.Append(new("selection") { Selection = new("test-model", "off", "full", ApprovalLevel.Full) });
            File.SetLastWriteTimeUtc(historyPath, DateTime.UtcNow.AddSeconds(2));

            var changed = fuiSess.TryRefreshFromExternalDisk(out var histChanged, out _);
            Require(changed && histChanged, "FUI peer detects external disk write from App");
            var (lines, _) = FumoEventProjection.ReadHistoryWithSources(
                fuiSess.History,
                (fuiSess.Chat as NativeCSharpChatSession)?.GetHistoryMessages(),
                fuiSess.Session.FilePath);
            var toolLines = lines.Where(l => l.Kind == "tool").ToArray();
            Eq(1, toolLines.Length, "restored tool call + tool result must pair into 1 tool card (no duplicate raw row)");
            Require(toolLines[0].Tool is { Status: ToolCallStatus.Completed, Output: "hello world" },
                "paired restored tool card preserves Completed status and output");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void IncrementalMarkdownExactnessAndScrollPerf()
    {
        const string sample = """
            # 一级标题

            普通中文与 English 混合段落，包含 **加粗**、`行内代码` 和 [链接](https://example.com)。

            Setext 标题测试
            ===============

            > 引用块第一行
            > > 二级嵌套引用

            | 列名 | 状态 | 说明 |
            | --- | :---: | ---: |
            | 编译 | 通过 | 100% 正常 |
            | 渲染 | 丝滑 | 增量缓存生效 |

            ```csharp
            public static int Add(int a, int b)
            {
                return a + b;
            }
            ```

            ```mermaid
            flowchart LR
                A[输入] --> B[解析]
                B --> C[渲染]
            ```

            mermaid:
            flowchart TD
                X[开始] --> Y[结束]

            收尾段落：增量解析必须与全量解析逐行完全一致。
            """;

        var incremental = new MarkdownLines();
        for (var len = 1; len <= sample.Length; len += 3)
            incremental.Project(sample[..len], 68);
        incremental.Project(sample, 68);

        var full = new MarkdownLines();
        full.Project(sample, 68);

        Eq(full.Count, incremental.Count, "incremental Markdown row count must match full parse");
        for (var i = 0; i < full.Count; i++)
        {
            Eq(full[i].Text, incremental[i].Text, $"row {i} text mismatch");
            Eq(full[i].Ink, incremental[i].Ink, $"row {i} ink mismatch");
            Eq(full[i].Spans, incremental[i].Spans, $"row {i} spans mismatch");
        }

        // 200-turn (400-message) scroll micro-benchmark: 50 arranged frames + diffs must stay fast.
        var bigTranscript = new List<TuiLine>(400);
        for (var i = 0; i < 200; i++)
        {
            bigTranscript.Add(new("user", $"第 {i + 1} 轮：请检查模块 src/Core/Module{i}.cs 的行为"));
            bigTranscript.Add(new("assistant",
                $"### 第 {i + 1} 轮分析\n\n已完成核对，路径 `src/Core/Module{i}.cs` 状态正常。\n\n- 变更项 A\n- 变更项 B"));
        }
        var layout = new TerminalLayout();
        var theme = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var baseView = new TuiView(@"C:\Projects\FuFuCode", "perf-sess", "gpt-5", "就绪", bigTranscript,
            "", 0, 0, null, false, null, false, false);
        var prev = layout.Arrange(baseView, 120, 36);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var step = 1; step <= 50; step++)
        {
            var next = layout.Arrange(baseView with { Scroll = step * 3 }, 120, 36);
            _ = TerminalSurface.Diff(prev, next, theme);
            prev = next;
        }
        sw.Stop();
        Require(sw.ElapsedMilliseconds < 1500, $"50 scroll frames over 400 messages took too long: {sw.ElapsedMilliseconds} ms");
    }

    private static void DualSidebarPartialDiffSgrCoalescingAndSubBandScroll()
    {
        var lines = Enumerable.Range(1, 40)
            .Select(i => new TuiLine("assistant", $"第 {i} 行内容：普通文本与 English 代码片段"))
            .ToArray();
        var layout = new TerminalLayout();
        var leftSide = new FuiSidePanelView("info", false, false, 0.25, 0,
            [new("info", "ⓘ", "信息", "信")],
            [new("UNIQUE_LEFT_SIDEBAR_MARKER", Ink.Info), new("左侧固定信息行", Ink.Plain)], "左侧提示",
            FuiSidePanelSide.Left, TimelineExpanded: false);
        var rightSide = new FuiSidePanelView("plan", false, false, 0.25, 0,
            [new("plan", "≡", "计划", "计")],
            [new("UNIQUE_RIGHT_SIDEBAR_MARKER", Ink.Info), new("右侧固定计划行", Ink.Plain)], "右侧提示",
            FuiSidePanelSide.Right, TimelineExpanded: false);

        var baseView = new TuiView("C:/demo", "S1", "m", "就绪", lines, "", 0, 10, null,
            SidePanel: leftSide, RightPanel: rightSide);
        var s1 = layout.Arrange(baseView, 160, 24);
        var s2 = layout.Arrange(baseView with { Scroll = 11 }, 160, 24);
        var theme = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var diff = TerminalSurface.Diff(s1, s2, theme);

        Require(!diff.Contains("UNIQUE_LEFT_SIDEBAR_MARKER", StringComparison.Ordinal),
            "dual-sidebar chat scroll must NOT retransmit unchanged left sidebar content");
        Require(!diff.Contains("UNIQUE_RIGHT_SIDEBAR_MARKER", StringComparison.Ordinal),
            "dual-sidebar chat scroll must NOT retransmit unchanged right sidebar content");
        Require(!diff.Contains("\x1b[2K", StringComparison.Ordinal),
            "dual-sidebar pure chat scroll should use bounded pane repaint instead of full-row EL 2K");

        // Left-only sidebar scroll uses EL 0 (\x1b[K) and never retransmits left sidebar.
        var l1 = layout.Arrange(baseView with { RightPanel = null }, 140, 24);
        var l2 = layout.Arrange(baseView with { RightPanel = null, Scroll = 11 }, 140, 24);
        var leftOnlyDiff = TerminalSurface.Diff(l1, l2, theme);
        Require(!leftOnlyDiff.Contains("UNIQUE_LEFT_SIDEBAR_MARKER", StringComparison.Ordinal),
            "left-sidebar chat scroll must NOT retransmit unchanged left sidebar");
        Require(leftOnlyDiff.Contains("\x1b[K", StringComparison.Ordinal),
            "left-only sidebar chat scroll should clear tail via EL 0 (\\x1b[K)");

        // SGR coalescing: consecutive spans with identical Ink emit only 1 style introducer and 1 Reset.
        var coalescedRow = new ScreenRow("abcdef", Ink.Plain, Spans: StyledSpanList.From([
            new("abc", Ink.Tool), new("def", Ink.Tool)
        ]));
        var frameA = new TerminalFrame(20, [coalescedRow], -1, 0, 1, 0);
        var singleDiff = TerminalSurface.Diff(null, frameA, theme);
        var toolStyle = theme.Style(Ink.Tool);
        var firstIdx = singleDiff.IndexOf(toolStyle, StringComparison.Ordinal);
        Require(firstIdx >= 0 && singleDiff.IndexOf(toolStyle, firstIdx + toolStyle.Length, StringComparison.Ordinal) < 0,
            "adjacent spans with identical Ink should coalesce into a single SGR sequence");

        // SIXEL-free sub-band DECSTBM: 2 image rows at top of transcript + 12 text rows below still hardware-scrolls text band.
        var rows1 = new ScreenRow[16];
        var rows2 = new ScreenRow[16];
        rows1[0] = rows2[0] = new("header");
        rows1[1] = new("img-row", Images: [new ImageStrip(0, "\x1bPq#0;2;0;0;0~\x1b\\")]);
        rows2[1] = new("img-row-2", Images: [new ImageStrip(0, "\x1bPq#0;2;0;0;0~\x1b\\")]);
        for (var r = 2; r < 15; r++)
        {
            rows1[r] = new($"text line {r}");
            rows2[r] = new($"text line {r - 1}");
        }
        rows1[15] = rows2[15] = new("footer");
        var mouse = new MouseRegions(TranscriptTopRow: 1, TranscriptBottomRow: 14);
        var imgFrame1 = new TerminalFrame(80, rows1, -1, 0, 14, 10, Mouse: mouse);
        var imgFrame2 = new TerminalFrame(80, rows2, -1, 0, 14, 11, Mouse: mouse);
        var subBandDiff = TerminalSurface.Diff(imgFrame1, imgFrame2, theme);
        Require(subBandDiff.Contains("\x1b[3;15r", StringComparison.Ordinal) && subBandDiff.Contains("T\x1b[r", StringComparison.Ordinal),
            "SIXEL image at top of viewport should still allow DECSTBM hardware scrolling on the contiguous text sub-band");
    }

    private static void IncrementalRichRowsAndPasteFlushExactness()
    {
        const string richSample = """
            # 带变量的富文本流式测试

            PowerShell 变量 `$env:PATH` 与 $HOME 会触发 RichRows 路径。

            | 项 | 值 |
            | --- | --- |
            | 价格 | $100 |
            | 状态 | 正常 |

            ```csharp
            public async Task<int> RunAsync(string name)
            {
                // comment with spaces
                var count = 42;
                return count;
            }
            ```

            ```mermaid
            flowchart LR
                A[开始] --> B[完成]
            ```

            最后一行普通文本，校验与全量投影逐行逐 span 完全一致。
            """;

        var inc = new RichRows();
        for (var len = 1; len <= richSample.Length; len += 4)
            inc.Project(richSample[..len], 72, null, allowMarkdown: true, allowMath: true, resolveImage: null, baseInk: Ink.Assistant);
        inc.Project(richSample, 72, null, allowMarkdown: true, allowMath: true, resolveImage: null, baseInk: Ink.Assistant);

        var full = new RichRows();
        full.Project(richSample, 72, null, allowMarkdown: true, allowMath: true, resolveImage: null, baseInk: Ink.Assistant);

        Eq(full.Rows.Count, inc.Rows.Count, "incremental RichRows count must match full parse");
        for (var i = 0; i < full.Rows.Count; i++)
        {
            Eq(full.Rows[i].Text, inc.Rows[i].Text, $"RichRows[{i}] text mismatch");
            Eq(full.Rows[i].Ink, inc.Rows[i].Ink, $"RichRows[{i}] ink mismatch");
            Eq(full.Rows[i].Spans, inc.Rows[i].Spans, $"RichRows[{i}] spans mismatch");
        }

        // PasteKeys precise flush deadline: idle returns int.MaxValue, buffered ESC returns <= 50ms.
        var pk = new PasteKeys();
        Eq(int.MaxValue, pk.NextFlushDelayMs(1000), "idle PasteKeys has no pending flush deadline");
        pk.Feed(new('\x1b', ConsoleKey.Escape, false, false, false), 1000);
        var delay = pk.NextFlushDelayMs(1010);
        Require(delay is >= 1 and <= 40, $"buffered ESC should report exact remaining flush delay (got {delay}ms)");
        pk.FlushExpired(1060);
        Eq(true, pk.HasReadyInput, "expired lone ESC becomes ready immediately");
        Eq(ConsoleKey.Escape, pk.Read()?.Key, "flushed lone ESC decodes as Escape");
    }

    private static void TimelinePreviewPagingScrollAndEscapeRestore()
    {
        var lines = new List<TuiLine>(44);
        for (var t = 1; t <= 22; t++)
        {
            lines.Add(new("user", $"第{t}轮任务：检查模块 {t}"));
            lines.Add(new("assistant", string.Join('\n', Enumerable.Range(1, 5).Select(k => $"T{t}-L{k}"))));
        }

        var store = FuiSettingsStore.CreateEphemeral();
        var ui = new TuiController(new WaveSession(lines), CancellationToken.None, settings: store);
        var layout = new TerminalLayout();
        Type(ui, "/panel l info");
        Submit(ui);
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 40);

        // Short height (14 rows) forces both paging (22 > 16) AND vertical scrolling within a 16-item page.
        var initFrame = layout.Arrange(ui.View(), 120, 14);
        ui.UpdateLayoutMetrics(120, initFrame.Mouse!.SidebarWidth, initFrame.Mouse.SidebarMaxScroll,
            initFrame.Mouse.RightSidebarWidth, initFrame.Mouse.RightSidebarMaxScroll, initFrame);
        Eq(2, initFrame.Mouse.LeftTimelinePageCount, "22 turns split across 2 bounded timeline pages");
        Eq(1, initFrame.Mouse.LeftTimelinePage, "auto-follows latest page (page 2 of 2)");
        Require(initFrame.Mouse.LeftTimelineStripPrevRow >= 0, "timeline strip renders clickable ▲ previous page button");

        // Click timeline strip to enter preview mode without jumping.
        var stripTick = initFrame.Mouse.LeftTimelineTicks!.First();
        var enterClick = new MouseEvent(0, initFrame.Mouse.LeftTimelineStartCol + 1, stripTick.Key, false, MouseWheel.None, false, true);
        ui.Mouse(enterClick, initFrame.ViewportRows, initFrame.MaxScroll, initFrame.PickerRows,
            MouseInput.HitTest(initFrame.Mouse, enterClick));
        Eq(true, ui.SidePanelTimelinePreview, "clicking timeline opens preview mode");
        Eq(0, ui.View().Scroll, "entering preview never jumps transcript");

        var page2Frame = layout.Arrange(ui.View(), 120, 14);
        ui.UpdateLayoutMetrics(120, page2Frame.Mouse!.SidebarWidth, page2Frame.Mouse.SidebarMaxScroll,
            page2Frame.Mouse.RightSidebarWidth, page2Frame.Mouse.RightSidebarMaxScroll, page2Frame);
        Require(page2Frame.Mouse.LeftTimelinePrevPage is not null && page2Frame.Mouse.LeftTimelinePageButtonRow >= 0,
            "preview footer exposes clickable ‹上页 button");
        Require(page2Frame.Rows[page2Frame.Mouse.LeftTimelinePageButtonRow].Text.Contains("2/2", StringComparison.Ordinal),
            "preview footer shows page 2/2");

        // Click ‹上页 to go to page 1 (turns #1..#16) and scroll down within page 1.
        var prevZone = page2Frame.Mouse.LeftTimelinePrevPage!.Value;
        var prevClick = new MouseEvent(0, prevZone.Start, page2Frame.Mouse.LeftTimelinePageButtonRow, false, MouseWheel.None, false, true);
        var prevHit = MouseInput.HitTest(page2Frame.Mouse, prevClick);
        Eq(MouseHitKind.TimelinePagePrev, prevHit.Kind, "clicking ‹上页 hits TimelinePagePrev");
        ui.Mouse(prevClick, page2Frame.ViewportRows, page2Frame.MaxScroll, page2Frame.PickerRows, prevHit);

        var page1Frame = layout.Arrange(ui.View(), 120, 14);
        ui.UpdateLayoutMetrics(120, page1Frame.Mouse!.SidebarWidth, page1Frame.Mouse.SidebarMaxScroll,
            page1Frame.Mouse.RightSidebarWidth, page1Frame.Mouse.RightSidebarMaxScroll, page1Frame);
        Eq(0, page1Frame.Mouse.LeftTimelinePage, "clicking ‹上页 moves to page 1");
        Require(page1Frame.Mouse.SidebarMaxScroll > 0, "16 items in a 14-row window can scroll vertically");
        var firstTickBeforeScroll = page1Frame.Mouse.LeftTimelineTicks!.OrderBy(kv => kv.Key).First();
        Eq(0, firstTickBeforeScroll.Value.TurnIndex, "top visible item on page 1 starts at turn #1");

        // Scroll down inside the preview sidebar -> both preview text and tick targets advance in 1:1 lockstep.
        var wheelDown = new MouseEvent(65, 4, 4, false, MouseWheel.Down, false, false, TimestampMs: 1000);
        ui.Mouse(wheelDown, page1Frame.ViewportRows, page1Frame.MaxScroll, page1Frame.PickerRows,
            MouseInput.HitTest(page1Frame.Mouse, wheelDown));
        var scrolledPage1 = layout.Arrange(ui.View(), 120, 14);
        var firstTickAfterScroll = scrolledPage1.Mouse!.LeftTimelineTicks!.OrderBy(kv => kv.Key).First();
        Require(firstTickAfterScroll.Value.TurnIndex > 0, "wheel scrolling advances timeline preview window");
        Require(scrolledPage1.Rows[firstTickAfterScroll.Key].Text.Contains($"#{firstTickAfterScroll.Value.TurnIndex + 1}", StringComparison.Ordinal),
            "scrolled preview row remains 1:1 aligned with its adjacent tick");

        // Pressing Esc restores the original panel without jumping the transcript.
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), scrolledPage1.ViewportRows, scrolledPage1.MaxScroll);
        Eq(false, ui.SidePanelTimelinePreview, "Esc exits timeline preview mode and restores panel");
        Eq(0, ui.View().Scroll, "Esc restore does not alter transcript scroll");
    }

    private static void ToolCardGroupingAndDetailedBoxLayout()
    {
        var lines = new TuiLine[]
        {
            new("user", "分析项目"),
            new("tool", "read_file", new ToolCallSnapshot("read_file",
                """{"path":"FuFuCode/src/FuFuCode.App/ViewModels/TimelineEntryViewModels.cs"}""",
                ToolCallStatus.Completed, null, string.Join('\n', Enumerable.Range(1, 736).Select(i => $"{i}\tline")), false, 72)),
            new("tool", "grep_search", new ToolCallSnapshot("grep_search",
                """{"pattern":"Timeline","path":"src"}""",
                ToolCallStatus.Completed, null, "## a.cs (2 处命中)\n1: Timeline\n2: Timeline", false, 1200)),
            new("tool", "run_command", new ToolCallSnapshot("run_command",
                """{"command":"dotnet build"}""",
                ToolCallStatus.Failed, "退出码 1", "ExitCode: 1\nSTDOUT:\n\nSTDERR:\nerror CS0103", true, 3400))
        };
        var layout = new TerminalLayout();
        var view = new TuiView(@"C:\Projects\FuFuCode", "S1", "model", "就绪", lines, "", 0, 0, null);
        var collapsed = layout.Arrange(view, 100, 30);
        var collapsedRows = collapsed.Rows.Select(r => r.Text).ToArray();
        var collapsedAll = string.Join('\n', collapsedRows);
        Require(collapsedAll.Contains("╭ ● 工具调用 (3)", StringComparison.Ordinal) &&
                collapsedAll.Contains("1 失败", StringComparison.Ordinal),
            "consecutive collapsed tools render a cohesive group header aligned at col 4 with summary and failure count");
        var readRow = collapsedRows.First(r => r.Contains("TimelineEntryViewModels.cs", StringComparison.Ordinal));
        Require(readRow.StartsWith("├ ✓ 读取", StringComparison.Ordinal) &&
                !readRow.Contains("FuFuCode/src/", StringComparison.Ordinal) &&
                readRow.Contains("736 行", StringComparison.Ordinal) &&
                readRow.Contains("72ms", StringComparison.Ordinal),
            "grouped succeeded tool aligns verb at col 4 with status glyph, strips project prefix, and formats compact stats");
        var failRow = collapsedRows.First(r => r.Contains("dotnet build", StringComparison.Ordinal));
        Require(failRow.StartsWith("╰ ✕ 命令", StringComparison.Ordinal),
            "last failed tool closes the tree with ╰ ✕ and aligns verb at exact col 4");

        // Verify standalone single collapsed tool also places its verb at exact col 4 (same as grouped items & header).
        var singleLines = new TuiLine[]
        {
            new("tool", "edit_file", new ToolCallSnapshot("edit_file", """{"path":"src/App.cs"}""",
                ToolCallStatus.Completed, null, "ok", false, 20))
        };
        var singleFrame = layout.Arrange(view with { Lines = singleLines }, 100, 20);
        var singleEditRow = singleFrame.Rows.First(r => r.Text.Contains("编辑", StringComparison.Ordinal)).Text;
        Require(singleEditRow.StartsWith("▸ ✓ 编辑", StringComparison.Ordinal),
            $"standalone collapsed tool aligns verb at col 4: [{singleEditRow}]");
        var headerRow = collapsedRows.First(r => r.Contains("工具调用 (3)", StringComparison.Ordinal));
        var headerCol = TerminalText.Width(headerRow.AsSpan(0, headerRow.IndexOf("工具调用", StringComparison.Ordinal)));
        var readCol = TerminalText.Width(readRow.AsSpan(0, readRow.IndexOf("读取", StringComparison.Ordinal)));
        var failCol = TerminalText.Width(failRow.AsSpan(0, failRow.IndexOf("命令", StringComparison.Ordinal)));
        var singleCol = TerminalText.Width(singleEditRow.AsSpan(0, singleEditRow.IndexOf("编辑", StringComparison.Ordinal)));
        Eq(4, headerCol, "group header label starts at col 4");
        Eq(4, readCol, "grouped succeeded verb starts at col 4");
        Eq(4, failCol, "grouped failed verb starts at col 4");
        Eq(4, singleCol, "standalone collapsed verb starts at col 4");

        // Detailed view renders open left-rail card with header, section divider, and clean copyable body rows.
        var detailed = layout.Arrange(view with { ExpandTools = true, DetailedTools = true }, 90, 60);
        var detailedText = string.Join('\n', detailed.Rows.Select(r => r.Text));
        Require(detailedText.Contains("╭── ", StringComparison.Ordinal) &&
                detailedText.Contains("├── ", StringComparison.Ordinal) &&
                detailedText.Contains("╰── 点击折叠", StringComparison.Ordinal) &&
                !detailed.Rows.Where(r => r.Ink != Ink.Composer).Any(r => r.Text.TrimEnd().EndsWith(" │", StringComparison.Ordinal)),
            "detailed expanded tool renders open left-rail card without closing right borders");
    }

    private static void FumoHeaderOnlyOncePerTurn()
    {
        var lines = new TuiLine[]
        {
            new("user", "第一轮问题"),
            new("assistant", "先帮你检查一下源码。"),
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"a.cs"}""", ToolCallStatus.Completed, null, "ok")),
            new("assistant", "第一张截图里堆满正文的，已经是逐条折叠后的。"),
            new("tool", "update_plan", new ToolCallSnapshot("update_plan", """{"steps":[]}""", ToolCallStatus.Completed, null, "[计划已更新]")),
            new("assistant", "已经全部改完，测试通过。"),
            new("user", "第二轮问题"),
            new("assistant", "第二轮的首次回复。"),
            new("tool", "grep_search", new ToolCallSnapshot("grep_search", """{"pattern":"x"}""", ToolCallStatus.Completed, null, "ok")),
            new("assistant", "第二轮的中途续写回复。")
        };
        var layout = new TerminalLayout();
        var view = new TuiView(@"C:\Projects\FuFuCode", "S1", "model", "就绪", lines, "", 0, 0, null);
        var frame = layout.Arrange(view, 96, 50);
        var headerCount = frame.Rows.Count(r => r.Text.StartsWith("◆ FUMO", StringComparison.Ordinal));
        Eq(2, headerCount, "◆ FUMO header appears exactly once per user turn (2 turns -> 2 headers)");
        var allText = string.Join('\n', frame.Rows.Select(r => r.Text));
        Require(allText.Contains("│ 先帮你检查一下源码。", StringComparison.Ordinal) &&
                allText.Contains("│ 第一张截图里堆满正文的", StringComparison.Ordinal) &&
                allText.Contains("│ 第二轮的首次回复。", StringComparison.Ordinal),
            "intermediate mid-turn assistant replies keep their left vertical rail without repeating ◆ FUMO");
        Require(frame.Rows.Any(r => r.Text == "已经全部改完，测试通过。") &&
                frame.Rows.Any(r => r.Text == "第二轮的中途续写回复。") &&
                !allText.Contains("│ 已经全部改完，测试通过。", StringComparison.Ordinal) &&
                !allText.Contains("│ 第二轮的中途续写回复。", StringComparison.Ordinal),
            "final assistant reply of each turn omits the left vertical rail for clean full-width reading");

        // When a trailing reply is later followed by a tool call, it automatically transitions to an intermediate rail.
        var expandedLines = lines.Append(new TuiLine("tool", "read_file",
            new ToolCallSnapshot("read_file", """{"path":"b.cs"}""", ToolCallStatus.Completed, null, "ok")))
            .Append(new TuiLine("assistant", "第二轮的最终总结。"))
            .ToArray();
        var afterTool = layout.Arrange(view with { Lines = expandedLines }, 96, 55);
        var afterText = string.Join('\n', afterTool.Rows.Select(r => r.Text));
        Require(afterText.Contains("│ 第二轮的中途续写回复。", StringComparison.Ordinal) &&
                afterTool.Rows.Any(r => r.Text == "第二轮的最终总结。") &&
                !afterText.Contains("│ 第二轮的最终总结。", StringComparison.Ordinal),
            "reply transitions to left rail once followed by tool activity, while the new final reply renders rail-free");

        // Compact non-card mode also emits "FUMO › " only once per turn.
        var compact = layout.Arrange(view with { CompactCards = false }, 96, 50);
        var compactHeaderCount = compact.Rows.Count(r => r.Text.StartsWith("FUMO › ", StringComparison.Ordinal));
        Eq(2, compactHeaderCount, "compact mode FUMO › label also appears only once per turn");
    }

    private static void MoveCommandAliasAndDirectorySuggestions()
    {
        Eq("move", FuiCommands.Get("move")?.Id, "/move command is registered");
        Eq("move", FuiCommands.Get("mv")?.Id, "/mv aliases /move");

        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        var root = Directory.CreateDirectory(Path.Combine(baseDir, "fui-move-dir-" + Guid.NewGuid().ToString("N")));
        try
        {
            var cur = root.CreateSubdirectory("cur-proj").FullName;
            var siblingRegistered = root.CreateSubdirectory("alpha-registered").FullName;
            var siblingFresh = root.CreateSubdirectory("beta-fresh").FullName;
            var nested = Directory.CreateDirectory(Path.Combine(siblingFresh, "inner-sub")).FullName;

            var baseChoices = new FuiChoice[]
            {
                FuiChoiceGroups.Header("分区 · 研发"),
                new("project:p1", "Alpha项目", $"分区：研发 · 2 个会话 · {siblingRegistered}", SearchText: $"Alpha项目 研发 {siblingRegistered}")
            };

            // Typing "../" lists sibling folders and distinguishes registered projects from fresh folders.
            var siblings = FuiMoveDirectorySource.BuildDynamicChoices("../", cur, baseChoices);
            Require(siblings.Any(c => c.Value == "project:p1" && c.Label.Contains("alpha-registered/", StringComparison.Ordinal)),
                "directory suggestions recognize existing registered project");
            Require(siblings.Any(c => c.Value == "path:" + siblingFresh && c.Label.Contains("beta-fresh/", StringComparison.Ordinal)),
                "directory suggestions expose unregistered sibling folder as path target");

            // Typing exact unregistered folder path offers auto-create project + lists its child folders.
            var freshList = FuiMoveDirectorySource.BuildDynamicChoices(siblingFresh, cur, baseChoices);
            Require(freshList.Any(c => c.Value == "path:" + siblingFresh && c.Label.Contains("新建项目并移入", StringComparison.Ordinal)),
                "exact unregistered folder offers 新建项目并移入");
            Require(freshList.Any(c => c.Value == "path:" + nested && c.Label.Contains("inner-sub/", StringComparison.Ordinal)),
                "exact folder query lists nested subdirectories for Tab drill-down");

            // Typing nonexistent folder whose parent exists offers explicit mkdir confirmation entry.
            var newFolder = Path.Combine(root.FullName, "gamma-new");
            var missingList = FuiMoveDirectorySource.BuildDynamicChoices(newFolder, cur, baseChoices);
            Require(missingList.Any(c => c.Value == "mkdir:" + newFolder && c.Label.Contains("创建目录并新建项目", StringComparison.Ordinal)),
                "missing folder with existing parent offers explicit mkdir + auto-project choice");
        }
        finally { root.Delete(true); }
    }

    private static async Task TierBConsolidationCoverageAsync()
    {
        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        var root = Directory.CreateDirectory(Path.Combine(baseDir, "fui-tierb-" + Guid.NewGuid().ToString("N")));
        var projectDir = root.CreateSubdirectory("proj").FullName;
        var dataDir = root.CreateSubdirectory("data").FullName;
        try
        {
            static void RunGit(string cwd, string args)
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", args)
                {
                    WorkingDirectory = cwd,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                })!;
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException($"git {args} failed: {p.StandardError.ReadToEnd()}");
            }
            RunGit(projectDir, "init");
            RunGit(projectDir, "config user.email test@example.com");
            RunGit(projectDir, "config user.name Test");
            var targetFile = Path.Combine(projectDir, "note.txt");
            File.WriteAllText(targetFile, "hello\n");
            RunGit(projectDir, "add note.txt");
            RunGit(projectDir, "commit -m init");
            File.WriteAllText(targetFile, "hello\nworld\n");

            var session = new TierBStubSession(projectDir);
            var ui = new TuiController(session, CancellationToken.None, dataDir, FuiSettingsStore.Load(dataDir));
            async Task WaitFor(Func<bool> ok, string msg)
            {
                for (var i = 0; i < 400; i++)
                {
                    ui.Update();
                    if (ok()) return;
                    await Task.Delay(5);
                }
                throw new InvalidOperationException(msg + " / last=" + ui.View().Lines.LastOrDefault()?.Text);
            }

            try
            {
                // 1. F1 opens interactive help modal and toggles closed; /help also opens it.
                ui.Key(new('\0', ConsoleKey.F1, false, false, false), 20, 40);
                Eq(FuiOverlayKind.Help, ui.View().Overlay?.Kind, "F1 opens interactive help modal");
                ui.Key(new('\0', ConsoleKey.F1, false, false, false), 20, 40);
                Eq(null, ui.View().Overlay, "second F1 closes help modal");

                // 2. /attach, /attach preview <file>, /attach detach <file>
                Type(ui, "/attach preview note.txt");
                Submit(ui);
                await WaitFor(() => ui.View().Lines.Any(l => l.Kind == "info" && l.Text.Contains("world", StringComparison.Ordinal)),
                    "/attach preview reads file content");
                Type(ui, "/attach note.txt");
                Submit(ui);
                await WaitFor(() => ui.View().Attachments?.Count == 1, "/attach attaches file");
                Type(ui, "/attach detach note.txt");
                Submit(ui);
                Eq(0, ui.View().Attachments?.Count ?? 0, "/attach detach removes named attachment");

                // 3. /diff (workspace picker), /diff note.txt (direct file diff), /diff review (overview)
                Type(ui, "/diff");
                Submit(ui);
                await WaitFor(() => ui.View().Overlay is { Items.Count: >= 1 } ov && ov.Items.Any(i => i.Value == "note.txt"),
                    "bare /diff opens workspace change picker");
                ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 40);

                Type(ui, "/diff note.txt");
                Submit(ui);
                await WaitFor(() => ui.View().Lines.Any(l => l.Kind == "info" && l.Text.Contains("+world", StringComparison.Ordinal)),
                    "/diff <path> shows direct unified diff");

                Type(ui, "/diff review");
                Submit(ui);
                await WaitFor(() => ui.View().Lines.Any(l => l.Kind == "info" && l.Text.Contains("工作区变更", StringComparison.Ordinal)),
                    "/diff review prints workspace summary");

                // 4. /kernel reload / bare /kernel / rollback / invalid
                Type(ui, "/kernel");
                Submit(ui);
                await WaitFor(() => session.Executed.Contains(("reload", "")), "bare /kernel executes reload");
                Type(ui, "/kernel rollback");
                Submit(ui);
                await WaitFor(() => session.Executed.Contains(("kernel", "rollback")), "/kernel rollback executes rollback");
                Type(ui, "/kernel badarg");
                Submit(ui);
                Require(ui.View().Lines.Any(l => l.Kind == "error" && l.Text.Contains("reload", StringComparison.Ordinal)),
                    "invalid /kernel subcommand shows error");

                // 5. /context export & /context stats
                Type(ui, "/context export out.md");
                Submit(ui);
                await WaitFor(() => session.Executed.Contains(("export", "out.md")), "/context export passes target path");
                Type(ui, "/context stats");
                Submit(ui);
                await WaitFor(() => session.Executed.Contains(("usage", "")), "/context stats queries usage + stats");
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            var objects = Path.Combine(projectDir, ".git", "objects");
            if (OperatingSystem.IsWindows() && Directory.Exists(objects))
                foreach (var obj in new DirectoryInfo(objects).EnumerateFiles("*", SearchOption.AllDirectories))
                    obj.IsReadOnly = false;
            root.Delete(true);
        }
    }

    private sealed class TierBStubSession(string project) : ITuiSession, IFuiWorkbenchSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public List<(string Action, string Arg)> Executed { get; } = [];
        public string Project => project;
        public string Id => "tierb-stub";
        public string? Model => "stub-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        public Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
        {
            Executed.Add((action, argument));
            return Task.FromResult(new FuiActionResult($"ok:{action}:{argument}"));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        public string Project => @"C:\Projects\FuFuCode";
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
