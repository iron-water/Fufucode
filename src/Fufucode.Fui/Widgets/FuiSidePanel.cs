namespace Fufucode.Fui;

internal enum FuiSidePanelSide
{
    Left,
    Right
}

internal sealed record FuiSidePanelDescriptor(string Id, string Icon, string Title, string ShortTitle,
    string FullscreenCommand, params string[] Aliases);

internal sealed record FuiSidePanelTab(string Id, string Icon, string Title, string ShortTitle = "", string? Badge = null);

internal readonly record struct FuiSidePanelTimelineTick(int TurnIndex, int ScrollOffset, double Position, bool Active, int Weight = 1);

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
    IReadOnlyList<FuiSidePanelTimelineTick>? TimelineTicks = null);

internal sealed record SidePanelPaintResult(
    ScreenRow[] Rows,
    MouseZone[] TabZones,
    int MaxScroll,
    MouseZone? TimelineToggleZone,
    int TimelineStartCol,
    int TimelineEndCol,
    IReadOnlyDictionary<int, int>? TimelineRowScrolls,
    MouseZone? CloseZone = null);

internal static class FuiSidePanelCatalog
{
    internal const int MinTotalColumns = 76;
    internal const int MinDualTotalColumns = 98;
    internal const int MinPanelColumns = 22;
    internal const int MinChatColumns = 44;
    internal const int DividerColumns = 1;
    internal const int TimelineColumns = 3;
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

        var accent = panel.Focused ? Ink.Header : Ink.CodeFence;
        var tabRow = PaintTabBar(panel, contentWidth, showTimeline, isRight, contentOffsetX,
            out var tabZones, out var collapsedToggleZone);
        var activeTab = panel.Tabs.FirstOrDefault(t => t.Id.Equals(panel.ActiveId, StringComparison.OrdinalIgnoreCase))
                        ?? (panel.Tabs.Count > 0 ? panel.Tabs[0] : new("info", "ⓘ", "信息", "信"));

        // Map conversation ticks onto body rows [2 .. height - 1].
        Dictionary<int, int>? timelineRowScrolls = null;
        Dictionary<int, FuiSidePanelTimelineTick>? tickByRow = null;
        var tickTopRow = 2;
        var tickBottomRow = Math.Max(tickTopRow, height - 1);
        var tickSpan = Math.Max(1, tickBottomRow - tickTopRow + 1);
        if (showTimeline && panel.TimelineTicks is { Count: > 0 } ticks && height > 2)
        {
            timelineRowScrolls = new Dictionary<int, int>(Math.Min(ticks.Count, tickSpan));
            tickByRow = new Dictionary<int, FuiSidePanelTimelineTick>(Math.Min(ticks.Count, tickSpan));
            for (var i = 0; i < ticks.Count; i++)
            {
                var tick = ticks[i];
                var targetRow = ticks.Count == 1
                    ? tickTopRow
                    : tickTopRow + (int)Math.Round(Math.Clamp(tick.Position, 0, 1) * (tickSpan - 1));
                targetRow = Math.Clamp(targetRow, tickTopRow, tickBottomRow);
                if (!tickByRow.TryGetValue(targetRow, out var existing) || tick.Active || !existing.Active)
                {
                    tickByRow[targetRow] = tick;
                    timelineRowScrolls[targetRow] = tick.ScrollOffset;
                }
            }
        }

        // Compose row 0 (Tab bar + timeline toggle pin at inner edge).
        MouseZone? toggleZone = collapsedToggleZone;
        if (showTimeline)
        {
            toggleZone = new MouseZone(timelineStartX, timelineStartX + timelineCols,
                isRight ? "timeline-r" : "timeline-l");
            var pinSpans = isRight
                ? new StyledSpan[] { new("◧ ", Ink.Header), new("│", accent) }
                : new StyledSpan[] { new("│", accent), new(" ◨", Ink.Header) };
            rows[0] = CombineInnerColumn(tabRow, contentWidth, pinSpans, isRight, width);
        }
        else
        {
            rows[0] = tabRow;
        }
        if (height == 1)
            return new(rows, tabZones, 0, toggleZone, showTimeline ? timelineStartX : -1,
                showTimeline ? timelineStartX + timelineCols : -1,
                timelineRowScrolls is { Count: > 0 } ? timelineRowScrolls : null);

        // Row 1: active panel title embedded cleanly in the divider rule, with clickable close button `×`.
        var titleBadge = activeTab.Badge is { Length: > 0 } b ? $" ({b})" : "";
        var titlePill = $" {activeTab.Icon} {activeTab.Title}{titleBadge} ";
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
            new(titleClip, panel.Focused ? Ink.Header : Ink.Info),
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
            var tickRule = isRight
                ? new StyledSpan[] { new("──", accent), new("┼", accent) }
                : new StyledSpan[] { new("┼", accent), new("──", accent) };
            rows[1] = CombineInnerColumn(row1Content, contentWidth, tickRule, isRight, width);
        }
        else
        {
            rows[1] = row1Content;
        }
        if (height == 2)
            return new(rows, tabZones, 0, toggleZone, showTimeline ? timelineStartX : -1,
                showTimeline ? timelineStartX + timelineCols : -1,
                timelineRowScrolls is { Count: > 0 } ? timelineRowScrolls : null, closeZone);

        var footerRows = height >= 5 ? 2 : height == 4 ? 1 : 0;
        var bodyRows = Math.Max(0, height - 2 - footerRows);
        var wrapped = WrapContent(panel.Lines, Math.Max(1, contentWidth - 2));
        var maxScroll = Math.Max(0, wrapped.Count - bodyRows);
        var scroll = Math.Clamp(panel.Scroll, 0, maxScroll);

        ScreenRow AttachTick(ScreenRow contentRow, int screenRow)
        {
            if (!showTimeline) return contentRow;
            StyledSpan[] tickSpans;
            if (tickByRow is not null && tickByRow.TryGetValue(screenRow, out var tick))
            {
                var glyph = tick.Active
                    ? "━━"
                    : tick.Weight >= 2 ? "──" : (isRight ? " ─" : "─ ");
                var tickInk = tick.Active ? Ink.Header : Ink.Info;
                tickSpans = isRight
                    ? [new(glyph, tickInk), new("│", accent)]
                    : [new("│", accent), new(glyph, tickInk)];
            }
            else
            {
                tickSpans = isRight
                    ? [new("  ", Ink.Quiet), new("│", accent)]
                    : [new("│", accent), new("  ", Ink.Quiet)];
            }
            return CombineInnerColumn(contentRow, contentWidth, tickSpans, isRight, width);
        }

        for (var i = 0; i < bodyRows; i++)
        {
            var idx = scroll + i;
            var screenRow = 2 + i;
            var bodyRow = idx < wrapped.Count
                ? new ScreenRow(" " + TerminalText.Clip(wrapped[idx].Text, Math.Max(1, contentWidth - 2)), wrapped[idx].Ink)
                : new ScreenRow("");
            rows[screenRow] = AttachTick(bodyRow, screenRow);
        }

        if (footerRows == 2)
        {
            var divRow = new ScreenRow(new string('─', contentWidth), accent);
            rows[height - 2] = AttachTick(divRow, height - 2);
            var hintRow = new ScreenRow(" " + TerminalText.Clip(TerminalText.SingleLine(panel.FooterHint), Math.Max(1, contentWidth - 2)),
                panel.Focused ? Ink.Status : Ink.Quiet);
            rows[height - 1] = AttachTick(hintRow, height - 1);
        }
        else if (footerRows == 1)
        {
            var hintRow = new ScreenRow(" " + TerminalText.Clip(TerminalText.SingleLine(panel.FooterHint), Math.Max(1, contentWidth - 2)),
                Ink.Quiet);
            rows[height - 1] = AttachTick(hintRow, height - 1);
        }

        return new(rows, tabZones, maxScroll, toggleZone,
            showTimeline ? timelineStartX : -1,
            showTimeline ? timelineStartX + timelineCols : -1,
            timelineRowScrolls is { Count: > 0 } ? timelineRowScrolls : null, closeZone);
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

    private static List<ScreenRow> WrapContent(IReadOnlyList<ScreenRow> lines, int width)
    {
        var result = new List<ScreenRow>(lines.Count);
        var slices = new List<TerminalText.Slice>();
        foreach (var line in lines)
        {
            var clean = TerminalText.Clean(line.Text);
            if (clean.Length == 0)
            {
                result.Add(new("", line.Ink));
                continue;
            }
            slices.Clear();
            TerminalText.Wrap(clean, width, 0, slices);
            foreach (var slice in slices)
                result.Add(new(slice.Text, line.Ink));
        }
        return result;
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
        var leftDivInk = leftDragging ? Ink.Selection : leftFocused ? Ink.Header : Ink.CodeFence;
        var rightDivInk = rightDragging ? Ink.Selection : rightFocused ? Ink.Header : Ink.CodeFence;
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
            }
            var center = chatRows[r];
            AppendRowSpans(spans, center, chatWidth, padToWidth: rightWidth > 0);
            if (rightRows is not null && rightWidth > 0)
            {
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
