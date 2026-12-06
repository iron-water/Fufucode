namespace Fufucode.Fui;

internal enum FuiSidePanelSide
{
    Left,
    Right
}

internal sealed record FuiSidePanelDescriptor(string Id, string Icon, string Title, string ShortTitle,
    string FullscreenCommand, params string[] Aliases);

internal sealed record FuiSidePanelTab(string Id, string Icon, string Title, string ShortTitle = "", string? Badge = null);

internal readonly record struct FuiSidePanelTimelineTick(
    int TurnIndex, int ScrollOffset, double Position, bool Active, int Weight = 1, string Preview = "");

internal readonly record struct TimelineRowTarget(int TurnIndex, int ScrollOffset, string Preview);

internal sealed record FuiSidePanelView(
    string ActiveId,
    bool Focused,
    bool Zoomed,
    double Ratio,
    int Scroll,
    IReadOnlyList<FuiSidePanelTab> Tabs,
    IReadOnlyList<ScreenRow> Lines,
    string FooterHint,
    FuiSidePanelSide Side = FuiSidePanelSide.Left,
    bool TimelineExpanded = true,
    IReadOnlyList<FuiSidePanelTimelineTick>? TimelineTicks = null,
    bool TimelinePreviewOpen = false,
    int TimelinePreviewTurn = -1,
    int TimelinePage = -1,
    int TimelinePageSize = FuiSidePanelCatalog.MaxTicksPerPage,
    IReadOnlyList<string?>? LineActions = null);

internal sealed record SidePanelPaintResult(
    ScreenRow[] Rows,
    MouseZone[] TabZones,
    int MaxScroll,
    MouseZone? TimelineToggleZone,
    int TimelineStartCol,
    int TimelineEndCol,
    IReadOnlyDictionary<int, TimelineRowTarget>? TimelineRowTargets,
    MouseZone? CloseZone = null,
    int TimelinePageCount = 1,
    int TimelinePage = 0,
    MouseZone? TimelinePrevPageZone = null,
    MouseZone? TimelineNextPageZone = null,
    int TimelinePageButtonRow = -1,
    int TimelineStripPrevRow = -1,
    int TimelineStripNextRow = -1,
    bool TimelinePreviewOpen = false,
    IReadOnlyDictionary<int, string>? BodyRowActions = null);

internal static class FuiSidePanelCatalog
{
    internal const int MinTotalColumns = 76;
    internal const int MinDualTotalColumns = 98;
    internal const int MinPanelColumns = 22;
    internal const int MinChatColumns = 44;
    internal const int DividerColumns = 2;
    internal const int TimelineColumns = 3;
    internal const int MaxTicksPerPage = 16;
    internal const double DefaultRatio = 0.28;
    internal const double DefaultRightRatio = 0.26;
    internal const double ZoomRatio = 0.46;
    internal const double MinRatio = 0.16;
    internal const double MaxRatio = 0.55;

    internal static readonly FuiSidePanelDescriptor[] All =
    [
        new("info", "ⓘ", "信息", "信", "info"),
        new("plan", "≡", "计划", "计", "plan", "todo"),
        new("agents", "◆", "代理", "代", "agents"),
        new("jobs", "▸", "作业", "作", "jobs"),
        new("context", "◈", "上下文", "上", "context"),
        new("changes", "⌗", "变更", "变", "changes", "workspace")
    ];

    internal static FuiSidePanelDescriptor? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.Trim();
        foreach (var item in All)
        {
            if (item.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) return item;
            foreach (var alias in item.Aliases)
                if (alias.Equals(key, StringComparison.OrdinalIgnoreCase)) return item;
        }
        return null;
    }

    internal static string NormalizeId(string? id) => Find(id)?.Id ?? All[0].Id;

    internal static int ComputeWidth(int totalColumns, double ratio, bool zoomed)
    {
        if (totalColumns < MinTotalColumns) return 0;
        var maxPanel = Math.Max(MinPanelColumns, totalColumns - MinChatColumns - DividerColumns);
        if (maxPanel < MinPanelColumns) return 0;
        var effectiveRatio = zoomed ? ZoomRatio : Math.Clamp(ratio, MinRatio, MaxRatio);
        var desired = (int)Math.Round(totalColumns * effectiveRatio);
        return Math.Clamp(desired, MinPanelColumns, maxPanel);
    }

    internal static void ComputeWidths(int totalColumns, FuiSidePanelView? left, FuiSidePanelView? right,
        out int leftWidth, out int rightWidth)
    {
        leftWidth = 0;
        rightWidth = 0;
        if (left is null && right is null) return;
        if (left is not null && right is null)
        {
            leftWidth = ComputeWidth(totalColumns, left.Ratio, left.Zoomed);
            return;
        }
        if (left is null && right is not null)
        {
            rightWidth = ComputeWidth(totalColumns, right.Ratio, right.Zoomed);
            return;
        }

        // Both panels requested.
        if (totalColumns < MinDualTotalColumns)
        {
            // Keep whichever panel is focused (preferring left) when terminal is temporarily narrow.
            if (right!.Focused && !left!.Focused)
                rightWidth = ComputeWidth(totalColumns, right.Ratio, right.Zoomed);
            else
                leftWidth = ComputeWidth(totalColumns, left!.Ratio, left.Zoomed);
            return;
        }

        var availableForPanels = totalColumns - MinChatColumns - DividerColumns * 2;
        if (availableForPanels < MinPanelColumns * 2)
        {
            leftWidth = ComputeWidth(totalColumns, left!.Ratio, left.Zoomed);
            return;
        }

        var leftRatio = left!.Zoomed ? ZoomRatio : Math.Clamp(left.Ratio, MinRatio, MaxRatio);
        var rightRatio = right!.Zoomed ? ZoomRatio : Math.Clamp(right.Ratio, MinRatio, MaxRatio);
        var desiredLeft = Math.Max(MinPanelColumns, (int)Math.Round(totalColumns * leftRatio));
        var desiredRight = Math.Max(MinPanelColumns, (int)Math.Round(totalColumns * rightRatio));

        if (desiredLeft + desiredRight > availableForPanels)
        {
            var scale = availableForPanels / (double)(desiredLeft + desiredRight);
            desiredLeft = Math.Max(MinPanelColumns, (int)Math.Floor(desiredLeft * scale));
            desiredRight = Math.Max(MinPanelColumns, availableForPanels - desiredLeft);
            if (desiredLeft + desiredRight > availableForPanels)
                desiredLeft = Math.Max(MinPanelColumns, availableForPanels - desiredRight);
        }

        leftWidth = desiredLeft;
        rightWidth = desiredRight;
    }

    internal static ScreenRow[] Paint(FuiSidePanelView panel, int width, int height,
        out MouseZone[] tabZones, out int maxScroll)
    {
        var result = PaintDetailed(panel, width, height);
        tabZones = result.TabZones;
        maxScroll = result.MaxScroll;
        return result.Rows;
    }

    internal static SidePanelPaintResult PaintDetailed(FuiSidePanelView panel, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        var showTimeline = panel.TimelineExpanded && width >= 18;
        var timelineCols = showTimeline ? TimelineColumns : 0;
        var contentWidth = Math.Max(1, width - timelineCols);
        var isRight = panel.Side == FuiSidePanelSide.Right;
        var contentOffsetX = isRight ? timelineCols : 0;
        var timelineStartX = isRight ? 0 : contentWidth;

        var accent = panel.Focused ? Ink.BorderActive : Ink.CodeFence;
        var tabRow = PaintTabBar(panel, contentWidth, showTimeline, isRight, contentOffsetX,
            out var tabZones, out var collapsedToggleZone);
        var activeTab = panel.Tabs.FirstOrDefault(t => t.Id.Equals(panel.ActiveId, StringComparison.OrdinalIgnoreCase))
                        ?? (panel.Tabs.Count > 0 ? panel.Tabs[0] : new("info", "ⓘ", "信息", "信"));

        var ticks = panel.TimelineTicks;
        var pageSize = Math.Clamp(panel.TimelinePageSize, 6, 40);
        var totalTicks = ticks?.Count ?? 0;
        var totalPages = Math.Max(1, (totalTicks + pageSize - 1) / pageSize);
        var activeTickIdx = -1;
        if (ticks is { Count: > 0 })
        {
            for (var i = 0; i < ticks.Count; i++)
                if (ticks[i].Active) { activeTickIdx = i; break; }
            if (activeTickIdx < 0) activeTickIdx = ticks.Count - 1;
        }
        var defaultPage = activeTickIdx >= 0 ? activeTickIdx / pageSize : 0;
        var page = panel.TimelinePage < 0
            ? Math.Clamp(defaultPage, 0, totalPages - 1)
            : Math.Clamp(panel.TimelinePage, 0, totalPages - 1);
        var pageStart = page * pageSize;
        var pageCount = Math.Min(pageSize, Math.Max(0, totalTicks - pageStart));
        var previewOpen = panel.TimelinePreviewOpen && showTimeline;

        // Compose row 0 (Tab bar + timeline toggle pin at inner edge).
        MouseZone? toggleZone = collapsedToggleZone;
        if (showTimeline)
        {
            toggleZone = new MouseZone(timelineStartX, timelineStartX + timelineCols,
                isRight ? "timeline-r" : "timeline-l");
            var pinSpans = isRight
                ? new StyledSpan[] { new("◧ ", Ink.Header), new(" ", Ink.Plain) }
                : new StyledSpan[] { new(" ", Ink.Plain), new(" ◨", Ink.Header) };
            rows[0] = CombineInnerColumn(tabRow, contentWidth, pinSpans, isRight, width);
        }
        else
        {
            rows[0] = tabRow;
        }
        if (height == 1)
            return new(rows, tabZones, 0, toggleZone, showTimeline ? timelineStartX : -1,
                showTimeline ? timelineStartX + timelineCols : -1, null,
                TimelinePageCount: totalPages, TimelinePage: page, TimelinePreviewOpen: previewOpen);

        // Row 1: active panel title (or timeline preview header) embedded in the divider rule, with clickable `×`.
        var titlePill = previewOpen
            ? (totalPages > 1 ? $" ☰ 会话预览 {page + 1}/{totalPages} " : $" ☰ 会话预览 ({totalTicks}) ")
            : $" {activeTab.Icon} {activeTab.Title}{(activeTab.Badge is { Length: > 0 } b ? $" ({b})" : "")} ";
        var showClose = contentWidth >= 10;
        const string closePill = " × ";
        var closeWidth = showClose ? TerminalText.Width(closePill) : 0;
        var titleBudget = Math.Max(1, contentWidth - 2 - (showClose ? closeWidth + 1 : 0));
        var titleClip = TerminalText.Clip(titlePill, titleBudget);
        var titleW = TerminalText.Width(titleClip);
        var ruleRight = Math.Max(0, contentWidth - 1 - titleW - (showClose ? closeWidth + 1 : 0));
        var ruleSpans = new List<StyledSpan>(5)
        {
            new("─", accent),
            new(titleClip, panel.Focused || previewOpen ? Ink.Header : Ink.Info),
            new(new string('─', ruleRight), accent)
        };
        MouseZone? closeZone = null;
        if (showClose)
        {
            var closeStart = 1 + titleW + ruleRight;
            closeZone = new MouseZone(contentOffsetX + closeStart, contentOffsetX + closeStart + closeWidth,
                isRight ? "close-r" : "close-l");
            ruleSpans.Add(new(closePill, panel.Focused ? Ink.Header : Ink.Info));
            ruleSpans.Add(new("─", accent));
        }
        var row1Content = new ScreenRow(ConcatSpans(ruleSpans), accent,
            Spans: StyledSpanList.From(ruleSpans));
        if (showTimeline)
        {
            var tickRule = new StyledSpan[] { new("───", accent) };
            rows[1] = CombineInnerColumn(row1Content, contentWidth, tickRule, isRight, width);
        }
        else
        {
            rows[1] = row1Content;
        }
        if (height == 2)
            return new(rows, tabZones, 0, toggleZone, showTimeline ? timelineStartX : -1,
                showTimeline ? timelineStartX + timelineCols : -1, null, closeZone,
                TimelinePageCount: totalPages, TimelinePage: page, TimelinePreviewOpen: previewOpen);

        var footerRows = height >= 5 ? 2 : height == 4 ? 1 : 0;
        var bodyRows = Math.Max(0, height - 2 - footerRows);

        Dictionary<int, TimelineRowTarget>? timelineRowTargets = null;
        Dictionary<int, FuiSidePanelTimelineTick>? tickByRow = null;
        Dictionary<int, string>? bodyRowActions = null;
        int maxScroll;
        int scroll;

        if (previewOpen)
        {
            maxScroll = Math.Max(0, pageCount - bodyRows);
            scroll = Math.Clamp(panel.Scroll, 0, maxScroll);
            if (pageCount > 0 && bodyRows > 0)
            {
                timelineRowTargets = new Dictionary<int, TimelineRowTarget>(Math.Min(pageCount, bodyRows));
                tickByRow = new Dictionary<int, FuiSidePanelTimelineTick>(Math.Min(pageCount, bodyRows));
                for (var i = 0; i < bodyRows; i++)
                {
                    var idx = scroll + i;
                    if (idx >= pageCount) break;
                    var screenRow = 2 + i;
                    var tick = ticks![pageStart + idx];
                    tickByRow[screenRow] = tick;
                    timelineRowTargets[screenRow] = new(tick.TurnIndex, tick.ScrollOffset, tick.Preview);
                }
            }
        }
        else
        {
            var wrapped = WrapContent(panel.Lines, panel.LineActions, Math.Max(1, contentWidth - 2));
            maxScroll = Math.Max(0, wrapped.Count - bodyRows);
            scroll = Math.Clamp(panel.Scroll, 0, maxScroll);
            if (showTimeline && pageCount > 0 && bodyRows > 0)
            {
                var stripOffset = 0;
                if (pageCount > bodyRows)
                {
                    var activeInPage = activeTickIdx >= pageStart && activeTickIdx < pageStart + pageCount
                        ? activeTickIdx - pageStart
                        : 0;
                    stripOffset = Math.Clamp(activeInPage - bodyRows / 2, 0, pageCount - bodyRows);
                }
                var visibleTicks = Math.Min(bodyRows, pageCount - stripOffset);
                timelineRowTargets = new Dictionary<int, TimelineRowTarget>(visibleTicks);
                tickByRow = new Dictionary<int, FuiSidePanelTimelineTick>(visibleTicks);
                for (var i = 0; i < visibleTicks; i++)
                {
                    var screenRow = 2 + i;
                    var tick = ticks![pageStart + stripOffset + i];
                    tickByRow[screenRow] = tick;
                    timelineRowTargets[screenRow] = new(tick.TurnIndex, tick.ScrollOffset, tick.Preview);
                }
            }
            for (var i = 0; i < bodyRows; i++)
            {
                var idx = scroll + i;
                var screenRow = 2 + i;
                ScreenRow bodyRow;
                if (idx < wrapped.Count)
                {
                    bodyRow = new ScreenRow(" " + TerminalText.Clip(wrapped[idx].Row.Text, Math.Max(1, contentWidth - 2)), wrapped[idx].Row.Ink);
                    if (wrapped[idx].Action is { Length: > 0 } act)
                    {
                        bodyRowActions ??= [];
                        bodyRowActions[screenRow] = act;
                    }
                }
                else
                {
                    bodyRow = new ScreenRow("");
                }
                rows[screenRow] = AttachTick(bodyRow, screenRow);
            }
        }

        if (previewOpen)
        {
            var labelBudget = Math.Max(1, contentWidth - 1);
            for (var i = 0; i < bodyRows; i++)
            {
                var screenRow = 2 + i;
                ScreenRow bodyRow;
                if (tickByRow is not null && tickByRow.TryGetValue(screenRow, out var tick))
                {
                    var isSelected = tick.TurnIndex == panel.TimelinePreviewTurn;
                    var marker = isSelected ? "▸" : (tick.Active ? "●" : " ");
                    var snippet = string.IsNullOrWhiteSpace(tick.Preview) ? $"第 {tick.TurnIndex + 1} 轮" : tick.Preview;
                    var text = TerminalText.Clip($"{marker}#{tick.TurnIndex + 1} {snippet}", labelBudget);
                    var rowInk = isSelected ? Ink.Selection : (tick.Active ? Ink.Header : Ink.Plain);
                    bodyRow = new ScreenRow(text, rowInk);
                }
                else if (totalTicks == 0 && i == 0)
                {
                    bodyRow = new ScreenRow(" 暂无会话刻度", Ink.Quiet);
                }
                else
                {
                    bodyRow = new ScreenRow("");
                }
                rows[screenRow] = AttachTick(bodyRow, screenRow);
            }
        }

        ScreenRow AttachTick(ScreenRow contentRow, int screenRow, string? stripGlyph = null, Ink stripInk = Ink.Quiet,
            bool continuousRule = false)
        {
            if (!showTimeline) return contentRow;
            StyledSpan[] tickSpans;
            if (stripGlyph is not null)
            {
                tickSpans = isRight
                    ? [new(stripGlyph, stripInk), new(" ", Ink.Plain)]
                    : [new(" ", Ink.Plain), new(stripGlyph, stripInk)];
            }
            else if (continuousRule)
            {
                tickSpans = [new("───", accent)];
            }
            else if (tickByRow is not null && tickByRow.TryGetValue(screenRow, out var tick))
            {
                var highlighted = previewOpen
                    ? (tick.TurnIndex == panel.TimelinePreviewTurn || (panel.TimelinePreviewTurn < 0 && tick.Active))
                    : tick.Active;
                var glyph = highlighted
                    ? "━━"
                    : tick.Weight >= 2 ? "──" : (isRight ? "─ " : " ─");
                var tickInk = highlighted ? Ink.Header : Ink.Info;
                tickSpans = isRight
                    ? [new(glyph, tickInk), new(" ", Ink.Plain)]
                    : [new(" ", Ink.Plain), new(glyph, tickInk)];
            }
            else
            {
                tickSpans = [new("   ", Ink.Plain)];
            }
            return CombineInnerColumn(contentRow, contentWidth, tickSpans, isRight, width);
        }

        MouseZone? prevPageZone = null;
        MouseZone? nextPageZone = null;
        var pageButtonRow = -1;
        var stripPrevRow = -1;
        var stripNextRow = -1;
        var hasPaging = showTimeline && totalPages > 1;

        ScreenRow BuildFooterHintRow(int screenRow)
        {
            if (previewOpen && totalPages > 1)
            {
                pageButtonRow = screenRow;
                return PaintTimelinePaginationBar(contentWidth, contentOffsetX, page, totalPages, isRight,
                    out prevPageZone, out nextPageZone);
            }
            var rawHint = previewOpen
                ? "再点跳转 · Esc返回"
                : TerminalText.SingleLine(panel.FooterHint);
            var hintText = FitSegmentedHint(rawHint, Math.Max(1, contentWidth - 2));
            return new ScreenRow(" " + hintText,
                panel.Focused || previewOpen ? Ink.Status : Ink.Quiet);
        }

        if (footerRows == 2)
        {
            var divRow = new ScreenRow(new string('─', contentWidth), accent);
            if (hasPaging)
            {
                if (page > 0) stripPrevRow = height - 2;
                rows[height - 2] = AttachTick(divRow, height - 2,
                    isRight ? "▲ " : " ▲", page > 0 ? Ink.Header : Ink.Quiet);
            }
            else
            {
                rows[height - 2] = AttachTick(divRow, height - 2, continuousRule: true);
            }
            var hintRow = BuildFooterHintRow(height - 1);
            if (hasPaging)
            {
                if (page < totalPages - 1) stripNextRow = height - 1;
                rows[height - 1] = AttachTick(hintRow, height - 1,
                    isRight ? "▼ " : " ▼", page < totalPages - 1 ? Ink.Header : Ink.Quiet);
            }
            else
            {
                rows[height - 1] = AttachTick(hintRow, height - 1);
            }
        }
        else if (footerRows == 1)
        {
            var hintRow = BuildFooterHintRow(height - 1);
            if (hasPaging)
            {
                if (page < totalPages - 1) stripNextRow = height - 1;
                rows[height - 1] = AttachTick(hintRow, height - 1,
                    isRight ? "▼ " : " ▼", page < totalPages - 1 ? Ink.Header : Ink.Quiet);
            }
            else
            {
                rows[height - 1] = AttachTick(hintRow, height - 1);
            }
        }

        return new(rows, tabZones, maxScroll, toggleZone,
            showTimeline ? timelineStartX : -1,
            showTimeline ? timelineStartX + timelineCols : -1,
            timelineRowTargets is { Count: > 0 } ? timelineRowTargets : null,
            closeZone, totalPages, page, prevPageZone, nextPageZone, pageButtonRow,
            stripPrevRow, stripNextRow, previewOpen,
            bodyRowActions is { Count: > 0 } ? bodyRowActions : null);
    }

    private static ScreenRow PaintTimelinePaginationBar(int width, int columnOffset, int page, int totalPages,
        bool isRight, out MouseZone? prevZone, out MouseZone? nextZone)
    {
        MouseZone? prev = null;
        MouseZone? next = null;
        var spans = new List<StyledSpan>(5);
        var col = 0;

        void Add(string text, Ink ink, bool isPrev = false, bool isNext = false)
        {
            if (col >= width || text.Length == 0) return;
            var clipped = TerminalText.Clip(text, width - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (isPrev) prev = new MouseZone(columnOffset + col, columnOffset + col + w, isRight ? "r" : "l");
            if (isNext) next = new MouseZone(columnOffset + col, columnOffset + col + w, isRight ? "r" : "l");
            spans.Add(new(clipped, ink));
            col += w;
        }

        Add(" ", Ink.Plain);
        var compact = width < 22;
        var prevLabel = compact ? "‹上" : "‹上页";
        var nextLabel = compact ? "下›" : "下页›";
        Add(prevLabel, page > 0 ? Ink.Header : Ink.Quiet, isPrev: page > 0);
        Add($" {page + 1}/{totalPages} ", Ink.Info);
        Add(nextLabel, page < totalPages - 1 ? Ink.Header : Ink.Quiet, isNext: page < totalPages - 1);
        if (width - col >= 9)
            Add(" 再点跳转", Ink.Quiet);

        prevZone = prev;
        nextZone = next;
        var spanList = StyledSpanList.From(spans);
        return new(TerminalText.Clip(spanList.Text, width), Ink.Status, Spans: spanList);
    }

    private static string FitSegmentedHint(string text, int maxWidth)
    {
        if (maxWidth <= 0 || text.Length == 0) return "";
        if (TerminalText.Width(text) <= maxWidth) return text;
        var parts = text.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length <= 1) return TerminalText.Clip(text, maxWidth);
        var fitted = parts[0];
        if (TerminalText.Width(fitted) > maxWidth) return TerminalText.Clip(fitted, maxWidth);
        for (var i = 1; i < parts.Length; i++)
        {
            var candidate = fitted + " · " + parts[i];
            if (TerminalText.Width(candidate) > maxWidth) break;
            fitted = candidate;
        }
        return fitted;
    }

    private static string ConcatSpans(List<StyledSpan> spans)
    {
        var total = 0;
        for (var i = 0; i < spans.Count; i++) total += spans[i].Text.Length;
        return string.Create(total, spans, static (dest, list) =>
        {
            var pos = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var t = list[i].Text;
                t.AsSpan().CopyTo(dest[pos..]);
                pos += t.Length;
            }
        });
    }

    private static ScreenRow CombineInnerColumn(ScreenRow content, int contentWidth, StyledSpan[] innerSpans,
        bool innerOnLeft, int totalWidth)
    {
        var spans = new List<StyledSpan>(6);
        if (innerOnLeft)
        {
            spans.AddRange(innerSpans);
            AppendRowSpans(spans, content, contentWidth, padToWidth: true);
        }
        else
        {
            AppendRowSpans(spans, content, contentWidth, padToWidth: true);
            spans.AddRange(innerSpans);
        }
        var spanList = StyledSpanList.From(spans);
        return new(TerminalText.Clip(spanList.Text, totalWidth), content.Ink, Spans: spanList);
    }

    // Static-order, high-contrast tab bar: tabs NEVER jump positions when clicked, and inactive
    // tabs remain crisp and legible instead of fading into dim gray.
    private static ScreenRow PaintTabBar(FuiSidePanelView panel, int width, bool timelineExpanded, bool isRight,
        int columnOffset, out MouseZone[] zones, out MouseZone? collapsedToggleZone)
    {
        MouseZone? localToggle = null;
        var list = new List<MouseZone>();
        var spans = new List<StyledSpan>();
        var col = 0;

        void Add(string text, Ink ink, string? action = null, bool isToggle = false)
        {
            if (col >= width || text.Length == 0) return;
            var clipped = TerminalText.Clip(text, width - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null)
            {
                var zone = new MouseZone(columnOffset + col, columnOffset + col + w, action);
                if (isToggle) localToggle = zone;
                else list.Add(zone);
            }
            spans.Add(new(clipped, ink));
            col += w;
        }

        // When timeline is collapsed, keep a clickable 2-col expand button on the inner edge of row 0.
        var reserveCollapseToggle = !timelineExpanded && width >= 16;
        var tabsBudget = reserveCollapseToggle ? width - 2 : width;

        if (reserveCollapseToggle && isRight)
        {
            Add("◧ ", Ink.Header, "timeline-r", isToggle: true);
        }

        // Decide fixed-width label mode across ALL tabs uniformly so positions never shift on click.
        var fullMode = tabsBudget >= 29;
        for (var i = 0; i < panel.Tabs.Count; i++)
        {
            var tab = panel.Tabs[i];
            var isActive = tab.Id.Equals(panel.ActiveId, StringComparison.OrdinalIgnoreCase);
            var rawLabel = fullMode
                ? (tab.Title.Length <= 2 ? tab.Title : tab.Title[..2])
                : (string.IsNullOrEmpty(tab.ShortTitle) ? tab.Title[..1] : tab.ShortTitle);

            var sepWidth = i == 0 ? 0 : 1;
            var labelWidth = TerminalText.Width(rawLabel);
            var endLimit = reserveCollapseToggle && !isRight ? width - 2 : width;
            if (col + sepWidth + labelWidth > endLimit) break;

            if (sepWidth > 0) Add(" ", Ink.Plain);
            var ink = isActive
                ? (panel.Focused ? Ink.Selection : Ink.Header)
                : (tab.Badge is { Length: > 0 } ? Ink.Info : Ink.Plain);
            Add(rawLabel, ink, tab.Id);
        }

        if (reserveCollapseToggle && !isRight)
        {
            var pad = width - col - 2;
            if (pad > 0) Add(new string(' ', pad), Ink.Plain);
            Add(" ◨", Ink.Header, "timeline-l", isToggle: true);
        }
        else if (col < width)
        {
            Add(new string(' ', width - col), Ink.Plain);
        }

        zones = list.ToArray();
        collapsedToggleZone = localToggle;
        var spanList = StyledSpanList.From(spans);
        return new(TerminalText.Clip(spanList.Text, width), panel.Focused ? Ink.PanelTitle : Ink.Header,
            Spans: spanList);
    }

    private static List<(ScreenRow Row, string? Action)> WrapContent(IReadOnlyList<ScreenRow> lines,
        IReadOnlyList<string?>? lineActions, int width)
    {
        var result = new List<(ScreenRow, string?)>(lines.Count);
        var slices = new List<TerminalText.Slice>();
        var wrappedStrings = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var action = lineActions is not null && i < lineActions.Count ? lineActions[i] : null;
            var clean = TerminalText.Clean(line.Text);
            if (clean.Length == 0)
            {
                result.Add((new("", line.Ink), action));
                continue;
            }
            if (line.Spans is { Count: > 0 } && string.Equals(line.Spans.Text, line.Text, StringComparison.Ordinal))
            {
                var spanWrapped = StyledText.Wrap(line.Spans, width);
                foreach (var w in spanWrapped)
                    result.Add((new(w.Text, line.Ink, Spans: w.Spans), action));
                continue;
            }
            slices.Clear();
            TerminalText.Wrap(clean, width, 0, slices);
            wrappedStrings.Clear();
            foreach (var slice in slices) wrappedStrings.Add(slice.Text);
            FixClosingPunctuationOrphans(wrappedStrings, width);
            foreach (var rowText in wrappedStrings)
                result.Add((new(rowText, line.Ink), action));
        }
        return result;
    }

    private static void FixClosingPunctuationOrphans(List<string> lines, int width)
    {
        if (lines.Count < 2 || width < 6) return;
        for (var i = 1; i < lines.Count; i++)
        {
            var cur = lines[i];
            if (cur.Length == 0 || !StartsWithClosingPunctuation(cur)) continue;
            var prev = lines[i - 1];
            if (prev.Length < 2) continue;
            var lastStart = LastGraphemeStart(prev);
            if (lastStart <= 0) continue;
            var moved = prev[lastStart..];
            var candidateCur = moved + cur;
            if (TerminalText.Width(candidateCur) > width) continue;
            lines[i - 1] = prev[..lastStart];
            lines[i] = candidateCur;
        }
    }

    private static bool StartsWithClosingPunctuation(string text)
    {
        var ch = text[0];
        return ch is ')' or '）' or ']' or '】' or '}' or '。' or '，' or '；' or '：' or '、' or '！' or '？' or '.' or ',' or ';';
    }

    private static int LastGraphemeStart(string text)
    {
        var prev = 0;
        var pos = 0;
        var span = text.AsSpan();
        while (pos < text.Length)
        {
            var len = TerminalText.NextGlyph(span[pos..], out _);
            if (pos + len >= text.Length) break;
            pos += len;
            prev = pos;
        }
        return prev;
    }

    internal static ScreenRow[] ComposeLeftSidebar(ScreenRow[] sidebarRows, ScreenRow[] chatRows,
        int sidebarWidth, int totalColumns, bool sidebarFocused) =>
        ComposeSidebars(sidebarRows, sidebarWidth, sidebarFocused, false,
            chatRows, null, 0, false, false, totalColumns);

    internal static ScreenRow[] ComposeSidebars(
        ScreenRow[]? leftRows, int leftWidth, bool leftFocused, bool leftDragging,
        ScreenRow[] chatRows,
        ScreenRow[]? rightRows, int rightWidth, bool rightFocused, bool rightDragging,
        int totalColumns)
    {
        var height = chatRows.Length;
        if (leftRows is not null) height = Math.Min(height, leftRows.Length);
        if (rightRows is not null) height = Math.Min(height, rightRows.Length);
        var composed = new ScreenRow[height];
        var leftDivInk = leftDragging ? Ink.Selection : leftFocused ? Ink.BorderActive : Ink.CodeFence;
        var rightDivInk = rightDragging ? Ink.Selection : rightFocused ? Ink.BorderActive : Ink.CodeFence;
        var leftGlyph = leftDragging ? "┃" : "│";
        var rightGlyph = rightDragging ? "┃" : "│";
        var chatOffset = leftWidth > 0 ? leftWidth + DividerColumns : 0;
        var rightTotal = rightWidth > 0 ? rightWidth + DividerColumns : 0;
        var chatWidth = Math.Max(0, totalColumns - chatOffset - rightTotal);

        var spans = new List<StyledSpan>(16);
        for (var r = 0; r < height; r++)
        {
            spans.Clear();
            if (leftRows is not null && leftWidth > 0)
            {
                AppendRowSpans(spans, leftRows[r], leftWidth, padToWidth: true);
                spans.Add(new(leftGlyph, leftDivInk));
                spans.Add(new(" ", Ink.Plain));
            }
            var center = chatRows[r];
            AppendRowSpans(spans, center, chatWidth, padToWidth: rightWidth > 0);
            if (rightRows is not null && rightWidth > 0)
            {
                spans.Add(new(" ", Ink.Plain));
                spans.Add(new(rightGlyph, rightDivInk));
                AppendRowSpans(spans, rightRows[r], rightWidth, padToWidth: false);
            }

            var spanList = StyledSpanList.From(spans);
            composed[r] = new(
                TerminalText.Clip(spanList.Text, totalColumns),
                center.Ink,
                center.Images,
                center.ImageIndent + chatOffset,
                spanList);
        }
        return composed;
    }

    private static void AppendRowSpans(List<StyledSpan> target, ScreenRow row, int width, bool padToWidth = true)
    {
        if (width <= 0) return;
        var used = 0;
        if (row.Spans is { Count: > 0 } spans && string.Equals(spans.Text, row.Text, StringComparison.Ordinal))
        {
            foreach (var span in spans)
            {
                if (used >= width) break;
                var part = TerminalText.Clip(span.Text, width - used);
                if (part.Length == 0) continue;
                target.Add(span with { Text = part });
                used += TerminalText.Width(part);
            }
        }
        else if (row.Text.Length > 0)
        {
            var part = TerminalText.Clip(row.Text, width);
            if (part.Length > 0)
            {
                target.Add(new(part, row.Ink));
                used += TerminalText.Width(part);
            }
        }
        if (padToWidth && used < width)
            target.Add(new(new string(' ', width - used), Ink.Plain));
    }
}
