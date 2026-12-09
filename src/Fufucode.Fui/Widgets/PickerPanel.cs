namespace Fufucode.Fui;

internal sealed record PickerPaintResult(
    int Visible,
    PickerControlHit[] ControlHits,
    int ScrollbarCol = -1,
    int ScrollbarTop = -1,
    int ScrollbarBottom = -1,
    int DetailMaxScroll = 0,
    int DetailPaneStartCol = -1,
    int DetailPaneEndCol = -1,
    int DetailScrollbarCol = -1,
    int DetailScrollbarTop = -1,
    int DetailScrollbarBottom = -1);

internal static class PickerPanel
{
    internal static int SplitLeftWidth(FuiOverlay overlay, int columns) =>
        overlay.Kind == FuiOverlayKind.Slash
            ? Math.Clamp(columns * 36 / 100, 24, 38)
            : Math.Clamp(columns / 2, 30, 56);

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
        if (selected.Efforts is not null &&
            (selected.Detail?.Contains("EFFORT", StringComparison.Ordinal) == true ||
             string.Equals(overlay.Title, "切换模型", StringComparison.Ordinal)))
        {
            var effortCount = FuiThinkingLevels.OrderWithOff(selected.Efforts).Count;
            var effortPanelRows = 2 + footer + Math.Clamp(3 + effortCount, 6, 10);
            desired = Math.Max(desired, effortPanelRows);
        }
        if (overlay.Kind == FuiOverlayKind.Slash)
            return Math.Max(desired, 14);
        return overlay.Kind != FuiOverlayKind.Picker ? Math.Max(desired, 9) : desired;
    }

    internal static int Paint(FuiOverlay overlay, Span<ScreenRow> rows, int columns, FuiSettings? settings = null) =>
        PaintDetailed(overlay, rows, 0, columns, settings).Visible;

    internal static PickerPaintResult PaintDetailed(FuiOverlay overlay, Span<ScreenRow> rows, int startRow,
        int columns, FuiSettings? settings = null)
    {
        if (rows.Length == 0) return new(0, []);
        if (overlay.Kind == FuiOverlayKind.Help)
            return FuiHelpOverlay.PaintDetailed(overlay, rows, startRow, columns, settings ?? FuiSettings.Default);
        var count = overlay.Items.Count;
        var selected = Math.Clamp(overlay.Selected, 0, Math.Max(0, count - 1));
        var footerRows = !string.IsNullOrWhiteSpace(overlay.Footer) && rows.Length >= 5 ? 1 : 0;
        if (rows.Length < 4 || columns < 12)
            return new(PaintCompact(overlay, rows, columns, selected), []);
        var bodyRows = rows.Length - 2 - footerRows;
        if (columns >= 80 && count > 0 &&
            (bodyRows >= 4 || overlay.Kind != FuiOverlayKind.Picker && bodyRows >= 2))
            return PaintSplit(overlay, rows, startRow, columns, selected, footerRows);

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
            return new(0, []);
        }

        var detail = jobView
            ? TerminalText.SingleLine(overlay.Items[selected].Detail ?? "")
            : TerminalText.SingleLine(overlay.Message ?? overlay.Items[selected].Detail ?? "");
        var hasDetail = detail.Length > 0 && bodyRows >= 2;
        var visible = Math.Max(1, Math.Min(count, bodyRows - (hasDetail ? 1 : 0)));
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        var showScrollbar = count > visible && visible >= 2 && columns >= 16;
        var thumbIdx = showScrollbar
            ? (int)Math.Round((selected / (double)Math.Max(1, count - 1)) * (visible - 1))
            : -1;
        var controlHits = new List<PickerControlHit>();
        var innerWidth = Math.Max(1, columns - 4);
        var rightAlignSlash = overlay.Kind == FuiOverlayKind.Slash;
        for (var i = 0; i < visible; i++)
        {
            var index = start + i;
            var active = index == selected;
            var choice = overlay.Items[index];
            var isGroup = FuiChoiceGroups.IsGroup(choice);
            var baseInk = isGroup ? Ink.GroupHeader : active ? Ink.Selection : jobView ? FuiAgentActivityRoster.InkFor(choice) : Ink.Plain;
            var rowSpans = BuildItemSpans(choice, index, startRow + i + 1, 2, innerWidth, active && !isGroup, baseInk, controlHits,
                rightAlignSplitLabel: rightAlignSlash && !isGroup);
            rows[i + 1] = FramedSpans(rowSpans, columns, baseInk, showScrollbar, i == thumbIdx);
        }
        if (hasDetail) rows[visible + 1] = Framed("  " + detail, columns, Ink.Quiet);
        if (footerRows != 0) rows[1 + bodyRows] = Framed("  " + TerminalText.SingleLine(overlay.Footer!), columns, Ink.Quiet);
        return new(visible, controlHits.ToArray(),
            showScrollbar ? columns - 2 : -1,
            showScrollbar ? startRow + 1 : -1,
            showScrollbar ? startRow + visible : -1);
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
        var rightAlignSlash = overlay.Kind == FuiOverlayKind.Slash;
        for (var i = 0; i < visible; i++)
        {
            var index = start + i;
            var item = overlay.Items[index];
            var isGroup = FuiChoiceGroups.IsGroup(item);
            var prefix = index == selected && !isGroup ? "▸ " : "  ";
            var contentW = Math.Max(1, columns - 2);
            var body = rightAlignSlash && !isGroup
                ? FormatRightAlignedSplitLabel(Label(item, contentW), contentW, rightMargin: 0)
                : Label(item, columns);
            rows[i + 1] = new(TerminalText.Clip(prefix + body, columns),
                isGroup ? Ink.GroupHeader : index == selected ? Ink.Selection : Ink.Plain);
        }
        return visible;
    }

    private static PickerPaintResult PaintSplit(FuiOverlay overlay, Span<ScreenRow> rows, int startRow,
        int columns, int selected, int footerRows)
    {
        var count = overlay.Items.Count;
        var leftWidth = SplitLeftWidth(overlay, columns);
        var rightWidth = columns - leftWidth - 7;
        if (rightWidth < 18) return new(PaintCompact(overlay, rows, columns, selected), []);

        var title = TerminalText.SingleLine(overlay.Title);
        var query = TerminalText.SingleLine(overlay.Query);
        var agentHub = FuiAgentActivityRoster.IsJobViewTitle(overlay.Title);
        var jobsView = FuiJobsWorkbench.IsTitle(overlay.Title);
        var isSlashDocs = overlay.Kind == FuiOverlayKind.Slash;
        var progress = agentHub ? AgentProgress(overlay, selected) : $"{selected + 1}/{count}";
        var detailHead = overlay.Kind switch
        {
            FuiOverlayKind.Slash => "命令说明",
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

        var detail = new List<TerminalText.Slice>();
        var selectedChoice = overlay.Items[selected];
        var rawDetailBody = overlay.Message ?? selectedChoice.Detail ?? "";
        var hasEffortModel = selectedChoice.Efforts is not null &&
            (rawDetailBody.Contains("EFFORT", StringComparison.Ordinal) ||
             string.Equals(overlay.Title, "切换模型", StringComparison.Ordinal));
        if (hasEffortModel && !rawDetailBody.Contains("EFFORT", StringComparison.Ordinal))
        {
            var levels = FuiThinkingLevels.OrderWithOff(selectedChoice.Efforts);
            var activeLvl = overlay.DetailSelectedOption ?? selectedChoice.CurrentEffort ?? levels[0];
            var effortBlock = "EFFORT\n" + string.Join('\n', levels.Select(lvl =>
                (string.Equals(lvl, activeLvl, StringComparison.OrdinalIgnoreCase) ? "● " : "○ ") +
                FuiThinkingLevels.Format(lvl)));
            rawDetailBody = rawDetailBody.Length == 0 ? effortBlock : effortBlock + "\n\n" + rawDetailBody;
        }
        var detailText = agentHub
            ? TerminalText.Clean(overlay.Message ?? selectedChoice.Detail ?? "尚无事件")
            : isSlashDocs
                ? TerminalText.Clean(Label(selectedChoice, rightWidth) +
                    (rawDetailBody.Length > 0 ? "\n\n" + rawDetailBody : ""))
                : TerminalText.Clean(string.Join('\n', new[]
        {
            Label(selectedChoice, leftWidth),
            selectedChoice.Value == Label(selectedChoice, leftWidth) ? "" : selectedChoice.Value,
            rawDetailBody,
            selectedChoice.TreePosition is { } position ? $"层级 {position.Depth}" : ""
        }.Where(value => value.Length != 0)));
        TerminalText.Wrap(detailText, rightWidth, 0, detail);

        var bodyRows = rows.Length - 2 - footerRows;
        var maxDetailScroll = Math.Max(0, detail.Count - bodyRows);
        var detailScroll = Math.Clamp(overlay.DetailScroll, 0, maxDetailScroll);
        var showDetailScrollbar = maxDetailScroll > 0 && bodyRows >= 2;
        var detailThumbIdx = showDetailScrollbar
            ? (int)Math.Round((detailScroll / (double)Math.Max(1, maxDetailScroll)) * (bodyRows - 1))
            : -1;
        var scrollSuffix = showDetailScrollbar
            ? $" {detailScroll + 1}-{Math.Min(detail.Count, detailScroll + bodyRows)}/{detail.Count}"
            : "";
        var rightTitle = progress + "  " +
            (jobsView ? "作业 · 详情" : agentHub ? "作业 · 最近事件" : detailHead) + scrollSuffix;
        rows[0] = TopBorder(title, query, rightTitle, leftWidth, columns);

        var visible = Math.Max(1, Math.Min(count, bodyRows));
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        var showScrollbar = count > visible && visible >= 2;
        var thumbIdx = showScrollbar
            ? (int)Math.Round((selected / (double)Math.Max(1, count - 1)) * (visible - 1))
            : -1;
        var controlHits = new List<PickerControlHit>();
        var rightStartCol = leftWidth + 5;
        var inEffortSection = false;
        var activeEffort = overlay.DetailSelectedOption ?? selectedChoice.CurrentEffort;
        for (var i = 0; i < bodyRows; i++)
        {
            var hasItem = i < visible;
            var index = start + i;
            var active = hasItem && index == selected;
            var choice = hasItem ? overlay.Items[index] : null;
            var detailIdx = detailScroll + i;
            var right = detailIdx < detail.Count ? detail[detailIdx].Text : "";
            List<StyledSpan>? rightSpans = null;
            if (!agentHub && hasEffortModel && detailIdx < detail.Count)
            {
                var trimmedRight = right.Trim();
                if (string.Equals(trimmedRight, "EFFORT", StringComparison.Ordinal))
                {
                    inEffortSection = true;
                    rightSpans = BuildEffortHeaderSpans(rightWidth);
                }
                else if (inEffortSection && TryParseEffortDetailLine(trimmedRight, out var level))
                {
                    var isCurrent = !string.IsNullOrWhiteSpace(activeEffort) &&
                        string.Equals(level, FuiThinkingLevels.Normalize(activeEffort), StringComparison.OrdinalIgnoreCase);
                    var isPreviewed = !string.IsNullOrWhiteSpace(overlay.DetailSelectedOption) && isCurrent;
                    rightSpans = BuildEffortOptionSpans(level, isCurrent, isPreviewed, rightWidth);
                    controlHits.Add(new(PickerControlHitKind.DetailOption, startRow + i + 1,
                        rightStartCol, rightStartCol + rightWidth, selected, "effort:" + level));
                }
                else if (inEffortSection)
                {
                    inEffortSection = false;
                }
            }
            else if (isSlashDocs && detailIdx < detail.Count)
            {
                rightSpans = BuildSlashDocSpans(right, detailIdx, rightWidth);
            }
            var isGroup = choice is not null && FuiChoiceGroups.IsGroup(choice);
            var ink = isGroup ? Ink.GroupHeader
                : active ? Ink.Selection
                : choice is not null && agentHub
                    ? FuiAgentActivityRoster.InkFor(choice)
                    : Ink.Plain;
            var leftSpans = choice is null
                ? [new StyledSpan(new string(' ', leftWidth), Ink.Plain)]
                : BuildItemSpans(choice, index, startRow + i + 1, 2, leftWidth, active && !isGroup, ink, controlHits,
                    rightAlignSplitLabel: isSlashDocs && !isGroup);
            rows[i + 1] = SplitRowSpans(leftSpans, right, columns, leftWidth, ink, showScrollbar && hasItem, i == thumbIdx,
                rightSpans, showDetailScrollbar, i == detailThumbIdx);
        }
        if (footerRows != 0)
            rows[1 + bodyRows] = SplitRow("", "  " + TerminalText.SingleLine(overlay.Footer!), columns, leftWidth,
                Ink.Quiet);
        rows[^1] = BottomBorder(columns, leftWidth);
        return new(visible, controlHits.ToArray(),
            showScrollbar ? leftWidth + 2 : -1,
            showScrollbar ? startRow + 1 : -1,
            showScrollbar ? startRow + visible : -1,
            DetailMaxScroll: maxDetailScroll,
            DetailPaneStartCol: leftWidth + 4,
            DetailPaneEndCol: Math.Max(leftWidth + 4, columns - 1),
            DetailScrollbarCol: showDetailScrollbar ? columns - 2 : -1,
            DetailScrollbarTop: showDetailScrollbar ? startRow + 1 : -1,
            DetailScrollbarBottom: showDetailScrollbar ? startRow + bodyRows : -1);
    }

    private static List<StyledSpan> BuildItemSpans(
        FuiChoice choice,
        int itemIndex,
        int screenRow,
        int startCol,
        int width,
        bool active,
        Ink baseInk,
        List<PickerControlHit> hits,
        bool rightAlignSplitLabel = false)
    {
        var prefix = active ? "▸ " : "  ";
        var ctrl = choice.Control;
        var settingKey = ctrl?.SettingKey ?? choice.Value;
        var contentWidth = Math.Max(1, width - 2);

        if (ctrl is null)
        {
            if (rightAlignSplitLabel)
            {
                var rightMargin = width >= 12 ? 1 : 0;
                var aligned = FormatRightAlignedSplitLabel(Label(choice, contentWidth), contentWidth, rightMargin);
                var rowText = Pad(TerminalText.Clip(prefix + aligned, width), width);
                return [new(rowText, baseInk)];
            }
            var text = Pad(TerminalText.Clip(prefix + Label(choice, contentWidth), width), width);
            return [new(text, baseInk)];
        }

        var spans = new List<StyledSpan>(10);
        var col = startCol;
        void Emit(string text, Ink ink)
        {
            if (text.Length == 0) return;
            spans.Add(new(text, ink));
            col += TerminalText.Width(text);
        }

        // Extract clean human label (before the double-space value separator used in SettingsChoices).
        var rawLabel = Label(choice, contentWidth);
        var sep = rawLabel.IndexOf("  ", StringComparison.Ordinal);
        var displayName = sep > 0 ? rawLabel[..sep] : rawLabel;

        switch (ctrl.Kind)
        {
            case FuiChoiceControlKind.Toggle when contentWidth >= 14:
            {
                var pill = ctrl.BoolValue ? "[● 开]" : "[○ 关]";
                var pillW = TerminalText.Width(pill);
                var nameW = Math.Max(1, contentWidth - pillW - 1);
                Emit(prefix, active ? Ink.Header : Ink.Plain);
                Emit(Pad(TerminalText.Clip(displayName, nameW), nameW) + " ", active ? Ink.Selection : Ink.Plain);
                var pillStart = col;
                var pillInk = active ? Ink.Selection : (ctrl.BoolValue ? Ink.ToolSuccess : Ink.Quiet);
                Emit(pill, pillInk);
                hits.Add(new(PickerControlHitKind.Toggle, screenRow, pillStart, pillStart + pillW, itemIndex, settingKey));
                break;
            }
            case FuiChoiceControlKind.Slider when contentWidth >= 24:
            {
                var valText = TerminalText.Clip(ctrl.ValueLabel, 8);
                var valW = TerminalText.Width(valText);
                const int minusW = 3; // "[-]"
                const int plusW = 3;  // "[+]"
                var trackW = Math.Clamp(contentWidth - 18 - valW, 5, 10);
                var widgetW = minusW + 1 + trackW + 1 + plusW + (valW > 0 ? 1 + valW : 0);
                var nameW = Math.Max(1, contentWidth - widgetW - 1);
                Emit(prefix, active ? Ink.Header : Ink.Plain);
                Emit(Pad(TerminalText.Clip(displayName, nameW), nameW) + " ", active ? Ink.Selection : Ink.Plain);

                var minusStart = col;
                Emit("[-]", active ? Ink.Header : Ink.Info);
                hits.Add(new(PickerControlHitKind.SliderMinus, screenRow, minusStart, minusStart + minusW, itemIndex, settingKey));
                Emit(" ", Ink.Plain);

                var trackStart = col;
                var ratio = ctrl.Max <= ctrl.Min ? 0.0 : Math.Clamp((ctrl.NumericValue - ctrl.Min) / (ctrl.Max - ctrl.Min), 0.0, 1.0);
                var thumb = Math.Clamp((int)Math.Round(ratio * (trackW - 1)), 0, trackW - 1);
                if (thumb > 0) Emit(new string('━', thumb), active ? Ink.Header : Ink.Info);
                Emit("●", active ? Ink.AnimPeak : Ink.Header);
                var rest = trackW - thumb - 1;
                if (rest > 0) Emit(new string('─', rest), Ink.ToolBorder);
                hits.Add(new(PickerControlHitKind.SliderTrack, screenRow, trackStart, trackStart + trackW, itemIndex, settingKey));
                Emit(" ", Ink.Plain);

                var plusStart = col;
                Emit("[+]", active ? Ink.Header : Ink.Info);
                hits.Add(new(PickerControlHitKind.SliderPlus, screenRow, plusStart, plusStart + plusW, itemIndex, settingKey));
                if (valW > 0) Emit(" " + valText, active ? Ink.Assistant : Ink.Info);
                break;
            }
            case FuiChoiceControlKind.Choice when contentWidth >= 18:
            {
                var valText = TerminalText.Clip(ctrl.ValueLabel, Math.Max(4, contentWidth / 2));
                var valW = TerminalText.Width(valText);
                var widgetW = 2 + valW + 2; // "‹ " + val + " ›"
                var nameW = Math.Max(1, contentWidth - widgetW - 1);
                Emit(prefix, active ? Ink.Header : Ink.Plain);
                Emit(Pad(TerminalText.Clip(displayName, nameW), nameW) + " ", active ? Ink.Selection : Ink.Plain);

                var prevStart = col;
                Emit("‹ ", active ? Ink.Header : Ink.Info);
                hits.Add(new(PickerControlHitKind.ChoicePrev, screenRow, prevStart, prevStart + 2, itemIndex, settingKey));
                Emit(valText, active ? Ink.Selection : Ink.Assistant);
                var nextStart = col;
                Emit(" ›", active ? Ink.Header : Ink.Info);
                hits.Add(new(PickerControlHitKind.ChoiceNext, screenRow, nextStart, nextStart + 2, itemIndex, settingKey));
                break;
            }
            case FuiChoiceControlKind.Checkbox when contentWidth >= 8:
            {
                Emit(prefix, active ? Ink.Header : Ink.Plain);
                var boxStart = col;
                var box = ctrl.BoolValue ? "[✓]" : "[ ]";
                Emit(box, active ? Ink.Selection : (ctrl.BoolValue ? Ink.ToolSuccess : Ink.Quiet));
                hits.Add(new(PickerControlHitKind.Checkbox, screenRow, boxStart, boxStart + 3, itemIndex, settingKey));
                var labelPart = TerminalText.Clip(" " + ctrl.ValueLabel, Math.Max(1, contentWidth - 3));
                Emit(labelPart, active ? Ink.Selection : Ink.Plain);
                break;
            }
            default:
            {
                var text = Pad(TerminalText.Clip(prefix + rawLabel, width), width);
                return [new(text, baseInk)];
            }
        }

        // Pad trailing space to exact width so borders stay aligned.
        var used = col - startCol;
        if (used < width)
            spans.Add(new(new string(' ', width - used), active ? Ink.Selection : Ink.Plain));
        return spans;
    }

    private static ScreenRow TopBorder(string title, string query, string progress, int? splitWidth, int columns)
    {
        title = TerminalText.SingleLine(title);
        query = TerminalText.SingleLine(query);
        progress = TerminalText.SingleLine(progress);
        var queryLabel = query.Length == 0 ? "⌕ 输入搜索" : "⌕ " + query;
        var leftText = " " + title + "  " + queryLabel + " ";
        if (splitWidth is not { } leftWidth)
        {
            var rightText = " " + progress + " ";
            var available = Math.Max(0, columns - 4 - TerminalText.Width(rightText));
            var clippedLeft = TerminalText.Clip(leftText, available);
            var fill = Math.Max(0, columns - 4 - TerminalText.Width(clippedLeft) - TerminalText.Width(rightText));
            var spans = StyledSpanList.From([
                new("╭─", Ink.CodeFence),
                new(clippedLeft, Ink.PanelTitle),
                new(new string('─', fill), Ink.CodeFence),
                new(rightText, Ink.Info),
                new("─╮", Ink.CodeFence)
            ]);
            return new(TerminalText.Clip(spans.Text, columns), Ink.PanelTitle, Spans: spans);
        }

        var leftLength = Math.Max(0, leftWidth + 2);
        var rightLength = Math.Max(0, columns - leftWidth - 5);
        var clippedTitle = TerminalText.Clip(leftText, Math.Max(0, leftLength - 1));
        var leftFill = Math.Max(0, leftLength - 1 - TerminalText.Width(clippedTitle));
        var rightLabel = TerminalText.Clip(" " + progress + " ", rightLength);
        var rightFill = Math.Max(0, rightLength - TerminalText.Width(rightLabel));
        var splitSpans = StyledSpanList.From([
            new("╭─", Ink.CodeFence),
            new(clippedTitle, Ink.PanelTitle),
            new(new string('─', leftFill) + "┬" + new string('─', rightFill), Ink.CodeFence),
            new(rightLabel, Ink.Info),
            new("╮", Ink.CodeFence)
        ]);
        return new(TerminalText.Clip(splitSpans.Text, columns), Ink.PanelTitle, Spans: splitSpans);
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

    private static ScreenRow FramedSpans(List<StyledSpan> innerSpans, int columns, Ink fallbackInk,
        bool showScrollbar, bool isThumb)
    {
        var spans = new List<StyledSpan>(innerSpans.Count + 4) { new("│ ", Ink.CodeFence) };
        spans.AddRange(innerSpans);
        if (showScrollbar)
        {
            spans.Add(new(isThumb ? "┃" : "│", isThumb ? Ink.BorderActive : Ink.ToolBorder));
            spans.Add(new("│", Ink.CodeFence));
        }
        else
        {
            spans.Add(new(" │", Ink.CodeFence));
        }
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), fallbackInk, Spans: list);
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

    private static bool TryParseEffortDetailLine(string trimmed, out string level)
    {
        level = "";
        if (trimmed.Length < 3 || (trimmed[0] != '○' && trimmed[0] != '●') || trimmed[1] != ' ')
            return false;
        var body = trimmed[2..].TrimStart();
        if (body.Length == 0) return false;
        var end = 0;
        while (end < body.Length && !char.IsWhiteSpace(body[end]) && body[end] != '(') end++;
        if (end == 0) return false;
        var normalized = FuiThinkingLevels.Normalize(body[..end]);
        if (normalized.Length == 0) return false;
        level = normalized;
        return true;
    }

    private static List<StyledSpan> BuildEffortHeaderSpans(int width)
    {
        const string head = "EFFORT";
        const string hint = "  单击选中 · 双击确认";
        var spans = new List<StyledSpan>(3);
        var used = 0;
        var h = TerminalText.Clip(head, width);
        spans.Add(new(h, Ink.Heading));
        used += TerminalText.Width(h);
        if (used + 4 < width)
        {
            var clippedHint = TerminalText.Clip(hint, width - used);
            if (clippedHint.Length > 0)
            {
                spans.Add(new(clippedHint, Ink.Quiet));
                used += TerminalText.Width(clippedHint);
            }
        }
        if (used < width) spans.Add(new(new string(' ', width - used), Ink.Plain));
        return spans;
    }

    private static List<StyledSpan> BuildEffortOptionSpans(string level, bool isCurrent, bool isPreviewed, int width)
    {
        var label = (isPreviewed ? "▸ ● " : isCurrent ? "● " : "○ ") + FuiThinkingLevels.Format(level);
        var suffix = isPreviewed && width >= TerminalText.Width(label) + 8 ? "  双击确认" : "";
        var ink = isPreviewed ? Ink.Selection : isCurrent ? Ink.Header : Ink.Info;
        var full = Pad(TerminalText.Clip(label + suffix, width), width);
        return [new(full, ink)];
    }

    private static List<StyledSpan> BuildSlashDocSpans(string line, int lineIndex, int width)
    {
        if (line.Length == 0)
            return [new(new string(' ', width), Ink.Plain)];
        if (lineIndex == 0)
            return [new(Pad(TerminalText.Clip(line, width), width), Ink.Header)];
        var trimmed = line.Trim();
        if (trimmed is "简介" or "用法" or "详细说明" or "示例" or "信息与提示")
            return [new(Pad(TerminalText.Clip(line, width), width), Ink.GroupHeader)];
        if (trimmed.StartsWith('/'))
            return [new(Pad(TerminalText.Clip(line, width), width), Ink.Info)];
        if (line.StartsWith("· ", StringComparison.Ordinal))
        {
            var body = TerminalText.Clip(line[2..], Math.Max(0, width - 2));
            var used = 2 + TerminalText.Width(body);
            var list = new List<StyledSpan>(3)
            {
                new("· ", Ink.ToolBorder),
                new(body, Ink.Plain)
            };
            if (used < width) list.Add(new(new string(' ', width - used), Ink.Plain));
            return list;
        }
        if (line.StartsWith("分类：", StringComparison.Ordinal) ||
            line.StartsWith("快捷键：", StringComparison.Ordinal) ||
            line.StartsWith("提示：", StringComparison.Ordinal))
        {
            var colon = line.IndexOf('：');
            var head = line[..(colon + 1)];
            var rest = line[(colon + 1)..];
            var clippedHead = TerminalText.Clip(head, width);
            var headW = TerminalText.Width(clippedHead);
            var clippedRest = TerminalText.Clip(rest, Math.Max(0, width - headW));
            var used = headW + TerminalText.Width(clippedRest);
            var list = new List<StyledSpan>(3)
            {
                new(clippedHead, Ink.Info),
                new(clippedRest, Ink.Quiet)
            };
            if (used < width) list.Add(new(new string(' ', width - used), Ink.Plain));
            return list;
        }
        return [new(Pad(TerminalText.Clip(line, width), width), Ink.Plain)];
    }

    private static ScreenRow SplitRowSpans(List<StyledSpan> leftSpans, string right, int columns, int leftWidth,
        Ink fallbackInk, bool showScrollbar, bool isThumb, List<StyledSpan>? rightSpans = null,
        bool showDetailScrollbar = false, bool isDetailThumb = false)
    {
        var rightWidth = columns - leftWidth - 7;
        var spans = new List<StyledSpan>(leftSpans.Count + (rightSpans?.Count ?? 1) + 8)
        {
            new("│ ", Ink.CodeFence)
        };
        spans.AddRange(leftSpans);
        if (showScrollbar)
        {
            spans.Add(new(isThumb ? "┃" : "│", isThumb ? Ink.BorderActive : Ink.ToolBorder));
            spans.Add(new("│ ", Ink.CodeFence));
        }
        else
        {
            spans.Add(new(" │ ", Ink.CodeFence));
        }
        if (rightSpans is { Count: > 0 })
        {
            spans.AddRange(rightSpans);
        }
        else
        {
            var shownRight = Pad(TerminalText.Clip(right, rightWidth), rightWidth);
            spans.Add(new(shownRight, Ink.Plain));
        }
        if (showDetailScrollbar)
        {
            spans.Add(new(isDetailThumb ? "┃" : "│", isDetailThumb ? Ink.BorderActive : Ink.ToolBorder));
            spans.Add(new("│", Ink.CodeFence));
        }
        else
        {
            spans.Add(new(" │", Ink.CodeFence));
        }
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), fallbackInk, Spans: list);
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

    private static string FormatRightAlignedSplitLabel(string rawLabel, int contentWidth, int rightMargin)
    {
        var sep = rawLabel.IndexOf("  ", StringComparison.Ordinal);
        if (sep <= 0) return TerminalText.Clip(rawLabel, contentWidth);
        var leftPart = rawLabel[..sep];
        var rightPart = rawLabel[(sep + 2)..].TrimStart();
        if (rightPart.Length == 0) return TerminalText.Clip(leftPart, contentWidth);

        var avail = Math.Max(1, contentWidth - rightMargin);
        var leftClipped = TerminalText.Clip(leftPart, avail);
        var leftW = TerminalText.Width(leftClipped);
        var rawRightW = TerminalText.Width(rightPart);
        var minGap = leftW + 1 + rawRightW == avail ? 1 : (avail - leftW >= 4 ? 2 : 1);
        var maxRightW = avail - leftW - minGap;
        if (maxRightW <= 0)
            return leftClipped + new string(' ', Math.Max(0, contentWidth - leftW));

        var rightClipped = TerminalText.Clip(rightPart, maxRightW);
        var rightW = TerminalText.Width(rightClipped);
        var gap = Math.Max(minGap, avail - leftW - rightW);
        var used = leftW + gap + rightW;
        var trailing = Math.Max(0, contentWidth - used);
        return leftClipped + new string(' ', gap) + rightClipped + new string(' ', trailing);
    }

    private static string Pad(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
