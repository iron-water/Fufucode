namespace Fufucode.Fui;

internal static class PickerPanel
{
    internal static int DesiredRows(FuiOverlay overlay)
    {
        if (overlay.Kind == FuiOverlayKind.Help)
            return FuiHelpOverlay.DesiredRows(overlay);
        var count = overlay.Items.Count;
        if (FuiAgentActivityRoster.IsJobViewTitle(overlay.Title))
            return 2 + Math.Min(count, 7) + 5;
        var footer = string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1;
        if (count == 0) return 3 + footer;
        var selected = overlay.Items[Math.Clamp(overlay.Selected, 0, count - 1)];
        var rowLimit = overlay.Kind == FuiOverlayKind.Picker ? 9 : 12;
        var desired = 1 + Math.Min(count, rowLimit) +
            (string.IsNullOrWhiteSpace(overlay.Message ?? selected.Detail) ? 0 : 1) + footer + 1;
        return overlay.Kind != FuiOverlayKind.Picker ? Math.Max(desired, 9) : desired;
    }

    internal static int Paint(FuiOverlay overlay, Span<ScreenRow> rows, int columns, FuiSettings? settings = null)
    {
        if (rows.Length == 0) return 0;
        if (overlay.Kind == FuiOverlayKind.Help)
            return FuiHelpOverlay.Paint(overlay, rows, columns, settings ?? FuiSettings.Default);
        var count = overlay.Items.Count;
        var selected = Math.Clamp(overlay.Selected, 0, Math.Max(0, count - 1));
        var footerRows = !string.IsNullOrWhiteSpace(overlay.Footer) && rows.Length >= 5 ? 1 : 0;
        if (rows.Length < 4 || columns < 12)
            return PaintCompact(overlay, rows, columns, selected);
        var bodyRows = rows.Length - 2 - footerRows;
        if (columns >= 80 && count > 0 &&
            (bodyRows >= 4 || overlay.Kind != FuiOverlayKind.Picker && bodyRows >= 2))
            return PaintSplit(overlay, rows, columns, selected, footerRows);

        var title = TerminalText.SingleLine(overlay.Title);
        var query = TerminalText.SingleLine(overlay.Query);
        var jobView = FuiAgentActivityRoster.IsJobViewTitle(overlay.Title);
        var progress = jobView && count != 0
            ? AgentProgress(overlay, selected)
            : $"{(count == 0 ? 0 : selected + 1)}/{count}";
        rows[0] = TopBorder(title, query, progress, null, columns);
        for (var i = 0; i < bodyRows; i++) rows[i + 1] = Framed("", columns, Ink.Plain);
        rows[^1] = BottomBorder(columns, null);
        if (count == 0)
        {
            if (bodyRows > 0)
                rows[1] = Framed(TerminalText.SingleLine(overlay.Message ?? "没有匹配项"), columns, Ink.Quiet);
            return 0;
        }

        var detail = jobView
            ? TerminalText.SingleLine(overlay.Items[selected].Detail ?? "")
            : TerminalText.SingleLine(overlay.Message ?? overlay.Items[selected].Detail ?? "");
        var hasDetail = detail.Length > 0 && bodyRows >= 2;
        var visible = Math.Max(1, Math.Min(count, bodyRows - (hasDetail ? 1 : 0)));
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        for (var i = 0; i < visible; i++)
        {
            var index = start + i;
            var active = index == selected;
            rows[i + 1] = Framed((active ? "▸ " : "  ") + Label(overlay.Items[index], columns - 4), columns,
                active ? Ink.Selection : jobView ? FuiAgentActivityRoster.InkFor(overlay.Items[index]) : Ink.Plain,
                active);
        }
        if (hasDetail) rows[visible + 1] = Framed("  " + detail, columns, Ink.Quiet);
        if (footerRows != 0) rows[1 + bodyRows] = Framed("  " + TerminalText.SingleLine(overlay.Footer!), columns, Ink.Quiet);
        return visible;
    }

    private static int PaintCompact(FuiOverlay overlay, Span<ScreenRow> rows, int columns, int selected)
    {
        var count = overlay.Items.Count;
        var title = TerminalText.SingleLine(overlay.Title);
        var progress = $"{(count == 0 ? 0 : selected + 1)}/{count}";
        if (rows.Length == 1)
        {
            var label = count == 0 ? overlay.Message ?? "没有匹配项" : Label(overlay.Items[selected], columns);
            rows[0] = new(TerminalText.Clip("▸ " + label, columns), Ink.Selection);
            return count == 0 ? 0 : 1;
        }
        var left = TerminalText.Clip(title + "  ⌕ " + (overlay.Query.Length == 0 ? "输入搜索" : overlay.Query) +
                                     "  " + progress, columns);
        rows[0] = new(left, Ink.PanelTitle);
        if (count == 0)
        {
            if (rows.Length > 1) rows[1] = new(TerminalText.Clip(overlay.Message ?? "没有匹配项", columns), Ink.Quiet);
            return 0;
        }
        var visible = Math.Min(count, rows.Length - 1);
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        for (var i = 0; i < visible; i++)
        {
            var index = start + i;
            rows[i + 1] = new(TerminalText.Clip((index == selected ? "▸ " : "  ") + Label(overlay.Items[index], columns),
                columns), index == selected ? Ink.Selection : Ink.Plain);
        }
        return visible;
    }

    private static int PaintSplit(FuiOverlay overlay, Span<ScreenRow> rows, int columns, int selected, int footerRows)
    {
        var count = overlay.Items.Count;
        var leftWidth = Math.Clamp(columns / 2, 30, 56);
        var rightWidth = columns - leftWidth - 7;
        if (rightWidth < 18) return PaintCompact(overlay, rows, columns, selected);

        var title = TerminalText.SingleLine(overlay.Title);
        var query = TerminalText.SingleLine(overlay.Query);
        var agentHub = FuiAgentActivityRoster.IsJobViewTitle(overlay.Title);
        var jobsView = FuiJobsWorkbench.IsTitle(overlay.Title);
        var progress = agentHub ? AgentProgress(overlay, selected) : $"{selected + 1}/{count}";
        var detailHead = overlay.Kind switch
        {
            FuiOverlayKind.Transcript => "对话 · 正文",
            FuiOverlayKind.Outline => "大纲 · 正文",
            FuiOverlayKind.Copy => "正文",
            FuiOverlayKind.Context => "上下文 · 详情",
            FuiOverlayKind.Capabilities => "能力 · 详情",
            FuiOverlayKind.Extensions => "扩展 · 详情",
            FuiOverlayKind.Mcp => "MCP · 详情",
            FuiOverlayKind.Jobs => "作业 · 详情",
            _ => "详情"
        };
        var rightTitle = progress + "  " +
            (jobsView ? "作业 · 详情" : agentHub ? "作业 · 最近事件" : detailHead);
        rows[0] = TopBorder(title, query, rightTitle, leftWidth, columns);

        var detail = new List<TerminalText.Slice>();
        var selectedChoice = overlay.Items[selected];
        var detailText = agentHub
            ? TerminalText.Clean(overlay.Message ?? selectedChoice.Detail ?? "尚无事件")
            : TerminalText.Clean(string.Join('\n', new[]
        {
            Label(selectedChoice, leftWidth),
            selectedChoice.Value == Label(selectedChoice, leftWidth) ? "" : selectedChoice.Value,
            overlay.Message ?? selectedChoice.Detail ?? "",
            selectedChoice.TreePosition is { } position ? $"层级 {position.Depth}" : ""
        }.Where(value => value.Length != 0)));
        TerminalText.Wrap(detailText, rightWidth, 0, detail);

        var bodyRows = rows.Length - 2 - footerRows;
        var visible = Math.Max(1, Math.Min(count, bodyRows));
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        for (var i = 0; i < bodyRows; i++)
        {
            var hasItem = i < visible;
            var index = start + i;
            var active = hasItem && index == selected;
            var choice = hasItem ? overlay.Items[index] : null;
            var left = choice is null ? "" : (active ? "▸ " : "  ") + Label(choice, leftWidth);
            var right = i < detail.Count ? detail[i].Text : "";
            rows[i + 1] = SplitRow(left, right, columns, leftWidth,
                active ? Ink.Selection : choice is not null && agentHub
                    ? FuiAgentActivityRoster.InkFor(choice)
                    : Ink.Plain,
                active);
        }
        if (footerRows != 0)
            rows[1 + bodyRows] = SplitRow("", "  " + TerminalText.SingleLine(overlay.Footer!), columns, leftWidth,
                Ink.Quiet);
        rows[^1] = BottomBorder(columns, leftWidth);
        return visible;
    }

    private static ScreenRow TopBorder(string title, string query, string progress, int? splitWidth, int columns)
    {
        title = TerminalText.SingleLine(title);
        query = TerminalText.SingleLine(query);
        progress = TerminalText.SingleLine(progress);
        var queryLabel = query.Length == 0 ? "⌕ 输入搜索" : "⌕ " + query;
        var leftLabel = "─ " + title + "  " + queryLabel + " ";
        if (splitWidth is not { } leftWidth)
        {
            var right = " " + progress + " ─";
            var available = Math.Max(0, columns - 2 - TerminalText.Width(right));
            leftLabel = TerminalText.Clip(leftLabel, available);
            var fill = Math.Max(0, columns - 2 - TerminalText.Width(leftLabel) - TerminalText.Width(right));
            return new(TerminalText.Clip("╭" + leftLabel + new string('─', fill) + right + "╮", columns),
                Ink.PanelTitle);
        }

        var leftLength = Math.Max(0, leftWidth + 2);
        var rightLength = Math.Max(0, columns - leftWidth - 5);
        var left = TerminalText.Clip(leftLabel, leftLength);
        left += new string('─', Math.Max(0, leftLength - TerminalText.Width(left)));
        var rightLabel = " " + progress + " ";
        rightLabel = TerminalText.Clip(rightLabel, rightLength);
        rightLabel = new string('─', Math.Max(0, rightLength - TerminalText.Width(rightLabel))) + rightLabel;
        return new(TerminalText.Clip("╭" + left + "┬" + rightLabel + "╮", columns), Ink.PanelTitle);
    }

    private static ScreenRow Framed(string content, int columns, Ink ink, bool selected = false)
    {
        var inner = Math.Max(1, columns - 4);
        var shown = Pad(TerminalText.Clip(content, inner), inner);
        var spans = new List<StyledSpan>
        {
            new("│ ", Ink.CodeFence)
        };
        if (shown.Length != 0) spans.Add(new(shown, selected ? Ink.Selection : ink));
        spans.Add(new(" │", Ink.CodeFence));
        return new("│ " + shown + " │", ink, Spans: StyledSpanList.From(spans));
    }

    private static ScreenRow SplitRow(string left, string right, int columns, int leftWidth, Ink ink,
        bool selected = false)
    {
        var rightWidth = columns - leftWidth - 7;
        var shownLeft = Pad(TerminalText.Clip(left, leftWidth), leftWidth);
        var shownRight = Pad(TerminalText.Clip(right, rightWidth), rightWidth);
        var spans = new List<StyledSpan>
        {
            new("│ ", Ink.CodeFence),
            new(shownLeft, selected ? Ink.Selection : ink),
            new(" │ ", Ink.CodeFence),
            new(shownRight, Ink.Plain),
            new(" │", Ink.CodeFence)
        };
        return new("│ " + shownLeft + " │ " + shownRight + " │", ink, Spans: StyledSpanList.From(spans));
    }

    private static ScreenRow BottomBorder(int columns, int? splitWidth)
    {
        if (splitWidth is not { } leftWidth)
            return new("╰" + new string('─', Math.Max(0, columns - 2)) + "╯", Ink.CodeFence);
        var leftLength = Math.Max(0, leftWidth + 2);
        var rightLength = Math.Max(0, columns - leftWidth - 5);
        return new("╰" + new string('─', leftLength) + "┴" + new string('─', rightLength) + "╯", Ink.CodeFence);
    }

    private static string AgentProgress(FuiOverlay overlay, int selected)
    {
        var total = 0;
        var current = 0;
        for (var i = 0; i < overlay.Items.Count; i++)
        {
            if (FuiAgentActivityRoster.IsGroupChoice(overlay.Items[i])) continue;
            total++;
            if (i <= selected) current = total;
        }
        return $"{Math.Max(1, current)}/{total}";
    }

    private static string Label(FuiChoice choice, int columns)
    {
        var name = TerminalText.SingleLine(string.IsNullOrWhiteSpace(choice.Label) ? choice.Value : choice.Label);
        if (choice.TreePosition is not { } position || columns < 6) return name;
        var indentBudget = Math.Min(16, (columns - 2) / 3);
        var indent = position.Depth <= indentBudget / 2 ? new string(' ', position.Depth * 2) :
            TerminalText.Clip($"…{position.Depth} ", indentBudget);
        var marker = position.Expanded switch { true => "▾ ", false => "▸ ", null => "· " };
        return indent + marker + name;
    }

    private static string Pad(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
