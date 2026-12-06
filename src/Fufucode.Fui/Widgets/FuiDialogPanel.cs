namespace Fufucode.Fui;

internal sealed record FuiDialogPaintResult(
    int RowsPainted,
    FuiDialogHit[] Hits,
    int MaxScroll,
    int ScrollbarCol = -1,
    int ScrollbarTopRow = -1,
    int ScrollbarBottomRow = -1,
    int CursorRow = -1,
    int CursorCol = -1);

/// <summary>
/// GUI-style modal dialog renderer supporting switches, draggable sliders, segmented chips,
/// radio groups, checkbox lists, text inputs, and clickable button bars.
/// </summary>
internal static class FuiDialogPanel
{
    private sealed record PaintedBodyLine(
        ScreenRow Row,
        List<FuiDialogHit> RelativeHits,
        int FieldIndex = -1,
        bool HasCursor = false,
        int CursorCol = -1);

    internal static int DesiredRows(FuiDialogView dialog, int columns)
    {
        var inner = Math.Max(10, columns - 4);
        var bodyLines = BuildBodyLines(dialog, inner);
        var tabRows = dialog.Tabs is { Count: > 1 } ? 2 : 0;
        var subtitleRows = string.IsNullOrWhiteSpace(dialog.Subtitle) ? 0 : 1;
        // Top border + tabs + subtitle + body + button divider + buttons + bottom border.
        return Math.Clamp(1 + tabRows + subtitleRows + Math.Max(1, bodyLines.Count) + 3, 6, 22);
    }

    internal static FuiDialogPaintResult Paint(FuiDialogView dialog, Span<ScreenRow> rows, int startRow, int columns)
    {
        if (rows.Length == 0 || columns < 8)
            return new(0, [], 0);

        var hits = new List<FuiDialogHit>(24);
        var innerWidth = Math.Max(4, columns - 4);

        // Top border with title & clickable close pill `[ × ]`.
        rows[0] = PaintTopBorder(dialog.Title, columns, startRow, hits);
        if (rows.Length == 1) return new(1, hits.ToArray(), 0);

        var nextRow = 1;
        if (dialog.Tabs is { Count: > 1 } tabs && rows.Length >= 7)
        {
            rows[nextRow] = PaintTabsRow(tabs, dialog.ActiveTabIndex, innerWidth, columns, startRow + nextRow, hits);
            nextRow++;
            rows[nextRow++] = new("├" + new string('─', Math.Max(0, columns - 2)) + "┤", Ink.ToolBorder);
        }
        if (!string.IsNullOrWhiteSpace(dialog.Subtitle) && rows.Length >= 5 + (dialog.Tabs is { Count: > 1 } ? 2 : 0))
        {
            rows[nextRow++] = FrameLine(
                [new(TerminalText.Clip(TerminalText.SingleLine(dialog.Subtitle), innerWidth), Ink.Quiet)],
                innerWidth, columns, Ink.Quiet);
        }

        // Reserve 3 bottom rows when space permits: divider + buttons + bottom border.
        var hasButtonBar = rows.Length - nextRow >= 4;
        var bottomReserved = hasButtonBar ? 3 : 1;
        var bodyCapacity = Math.Max(0, rows.Length - nextRow - bottomReserved);

        var bodyLines = BuildBodyLines(dialog, innerWidth);
        var maxScroll = Math.Max(0, bodyLines.Count - bodyCapacity);
        var scroll = Math.Clamp(dialog.Scroll, 0, maxScroll);
        var showScrollbar = maxScroll > 0 && bodyCapacity >= 2 && columns >= 16;

        // Auto-ensure focused field is visible if scroll was untouched/out of range.
        if (maxScroll > 0 && dialog.FocusedControlIndex >= 0 && dialog.FocusedControlIndex < dialog.Fields.Count)
        {
            var focusedFirst = bodyLines.FindIndex(l => l.FieldIndex == dialog.FocusedControlIndex);
            if (focusedFirst >= 0)
            {
                if (focusedFirst < scroll) scroll = focusedFirst;
                else if (focusedFirst >= scroll + bodyCapacity) scroll = Math.Min(maxScroll, focusedFirst - bodyCapacity + 1);
            }
        }

        var cursorRow = -1;
        var cursorCol = -1;
        var sbTop = showScrollbar ? startRow + nextRow : -1;
        var sbBottom = showScrollbar ? startRow + nextRow + bodyCapacity - 1 : -1;
        var sbCol = showScrollbar ? columns - 2 : -1;
        var thumbRow = showScrollbar && maxScroll > 0
            ? (int)Math.Round((scroll / (double)maxScroll) * Math.Max(0, bodyCapacity - 1))
            : 0;

        for (var i = 0; i < bodyCapacity; i++)
        {
            var screenRow = startRow + nextRow;
            var lineIdx = scroll + i;
            if (lineIdx < bodyLines.Count)
            {
                var line = bodyLines[lineIdx];
                rows[nextRow] = showScrollbar
                    ? OverlayScrollbar(line.Row, columns, i == thumbRow)
                    : line.Row;
                foreach (var relHit in line.RelativeHits)
                    hits.Add(relHit with { Row = screenRow });
                if (line.HasCursor)
                {
                    cursorRow = screenRow;
                    cursorCol = line.CursorCol;
                }
            }
            else
            {
                var empty = FrameLine([], innerWidth, columns, Ink.Plain);
                rows[nextRow] = showScrollbar ? OverlayScrollbar(empty, columns, i == thumbRow) : empty;
            }
            nextRow++;
        }

        if (hasButtonBar)
        {
            rows[nextRow++] = new("├" + new string('─', Math.Max(0, columns - 2)) + "┤", Ink.ToolBorder);
            rows[nextRow] = PaintButtonsRow(dialog, innerWidth, columns, startRow + nextRow, hits);
            nextRow++;
        }

        if (nextRow < rows.Length)
            rows[nextRow] = PaintBottomBorder(dialog.FooterHint, columns);

        return new(rows.Length, hits.ToArray(), maxScroll, sbCol, sbTop, sbBottom, cursorRow, cursorCol);
    }

    private static ScreenRow PaintTopBorder(string title, int columns, int screenRow, List<FuiDialogHit> hits)
    {
        const string closeText = " × ";
        var showClose = columns >= 18;
        var closeW = showClose ? TerminalText.Width(closeText) : 0;
        var titleText = " ◆ " + TerminalText.SingleLine(title) + " ";
        var titleBudget = Math.Max(1, columns - 3 - (showClose ? closeW + 2 : 0));
        var clippedTitle = TerminalText.Clip(titleText, titleBudget);
        var titleW = TerminalText.Width(clippedTitle);
        var fill = Math.Max(0, columns - 2 - titleW - (showClose ? closeW + 1 : 0));

        var spans = new List<StyledSpan>(6)
        {
            new("╭─", Ink.ToolBorder),
            new(clippedTitle, Ink.PanelTitle),
            new(new string('─', fill), Ink.ToolBorder)
        };
        if (showClose)
        {
            var closeStart = 2 + titleW + fill;
            hits.Add(new(FuiDialogHitKind.Close, screenRow, closeStart, closeStart + closeW, Action: "close"));
            spans.Add(new(closeText, Ink.Info));
        }
        spans.Add(new("╮", Ink.ToolBorder));
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.PanelTitle, Spans: list);
    }

    private static ScreenRow PaintBottomBorder(string hint, int columns)
    {
        if (columns <= 2) return new(new string('─', columns), Ink.ToolBorder);
        var clean = TerminalText.SingleLine(hint);
        var shown = clean.Length == 0 ? "" : " " + TerminalText.Clip(clean, Math.Max(0, columns - 6)) + " ";
        var shownW = TerminalText.Width(shown);
        var fill = Math.Max(0, columns - 3 - shownW);
        var spans = new List<StyledSpan>(4)
        {
            new("╰─", Ink.ToolBorder)
        };
        if (shown.Length > 0) spans.Add(new(shown, Ink.Quiet));
        if (fill > 0) spans.Add(new(new string('─', fill), Ink.ToolBorder));
        spans.Add(new("╯", Ink.ToolBorder));
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.ToolBorder, Spans: list);
    }

    private static ScreenRow PaintTabsRow(IReadOnlyList<FuiDialogTab> tabs, int activeIndex, int innerWidth, int columns,
        int screenRow, List<FuiDialogHit> hits)
    {
        var spans = new List<StyledSpan>(tabs.Count * 2 + 2);
        var col = 2;
        var remaining = innerWidth;
        for (var i = 0; i < tabs.Count && remaining > 3; i++)
        {
            if (i > 0)
            {
                spans.Add(new("  ", Ink.Plain));
                col += 2;
                remaining -= 2;
            }
            var tab = tabs[i];
            var active = i == activeIndex;
            var marker = active ? "●" : tab.Completed ? "✓" : "○";
            var pill = TerminalText.Clip($"[{marker} {i + 1} {TerminalText.SingleLine(tab.Label)}]", remaining);
            var w = TerminalText.Width(pill);
            var ink = active ? Ink.Selection : tab.Completed ? Ink.ToolSuccess : Ink.Info;
            spans.Add(new(pill, ink));
            hits.Add(new(FuiDialogHitKind.Tab, screenRow, col, col + w, SubIndex: i, Action: tab.Id));
            col += w;
            remaining -= w;
        }
        return FrameLine(spans, innerWidth, columns, Ink.Info);
    }

    private static ScreenRow PaintButtonsRow(FuiDialogView dialog, int innerWidth, int columns, int screenRow,
        List<FuiDialogHit> hits)
    {
        var spans = new List<StyledSpan>(dialog.Buttons.Count * 2 + 2);
        var col = 2; // "│ " prefix occupies 2 columns
        var remaining = innerWidth;
        for (var i = 0; i < dialog.Buttons.Count && remaining > 2; i++)
        {
            var btn = dialog.Buttons[i];
            if (i > 0)
            {
                spans.Add(new("  ", Ink.Plain));
                col += 2;
                remaining -= 2;
            }
            var focused = dialog.FocusedControlIndex == dialog.Fields.Count + i;
            var icon = btn.Primary ? "✓ " : btn.Destructive ? "✕ " : "";
            var pill = TerminalText.Clip($"[ {icon}{btn.Label} ]", remaining);
            var w = TerminalText.Width(pill);
            var ink = focused
                ? Ink.Selection
                : btn.Destructive ? Ink.ToolError
                : btn.Primary ? Ink.Header
                : Ink.Info;
            spans.Add(new(pill, ink));
            hits.Add(new(FuiDialogHitKind.Button, screenRow, col, col + w, Action: btn.Id));
            col += w;
            remaining -= w;
        }
        return FrameLine(spans, innerWidth, columns, Ink.Plain);
    }

    private static List<PaintedBodyLine> BuildBodyLines(FuiDialogView dialog, int innerWidth)
    {
        var result = new List<PaintedBodyLine>(dialog.Fields.Count * 2);
        for (var f = 0; f < dialog.Fields.Count; f++)
        {
            var field = dialog.Fields[f];
            var focused = dialog.FocusedControlIndex == f;
            switch (field.Kind)
            {
                case FuiDialogControlKind.Note:
                    AppendNoteLines(result, field, innerWidth, f);
                    break;
                case FuiDialogControlKind.Toggle:
                    result.Add(BuildToggleLine(field, innerWidth, f, focused));
                    break;
                case FuiDialogControlKind.Slider:
                    result.Add(BuildSliderLine(field, innerWidth, f, focused));
                    break;
                case FuiDialogControlKind.Segmented:
                    result.Add(BuildSegmentedLine(field, innerWidth, f, focused));
                    break;
                case FuiDialogControlKind.Radio:
                    AppendChoiceListLines(result, field, innerWidth, f, focused, dialog.FocusedSubIndex, isCheckbox: false);
                    break;
                case FuiDialogControlKind.Checkbox:
                    AppendChoiceListLines(result, field, innerWidth, f, focused, dialog.FocusedSubIndex, isCheckbox: true);
                    break;
                case FuiDialogControlKind.TextInput:
                    AppendTextInputLines(result, field, innerWidth, f, focused);
                    break;
                case FuiDialogControlKind.ColorPalette:
                    AppendColorPaletteLines(result, field, innerWidth, f, focused);
                    break;
            }
        }
        return result;
    }

    private static void AppendNoteLines(List<PaintedBodyLine> target, FuiDialogField field, int innerWidth, int fieldIndex)
    {
        var slices = new List<TerminalText.Slice>();
        TerminalText.Wrap(TerminalText.Clean(field.Label), Math.Max(4, innerWidth), 0, slices);
        foreach (var slice in slices)
        {
            var row = FrameLine([new(slice.Text, Ink.Plain)], innerWidth, innerWidth + 4, Ink.Plain);
            target.Add(new(row, [], fieldIndex));
        }
    }

    private static PaintedBodyLine BuildToggleLine(FuiDialogField field, int innerWidth, int fieldIndex, bool focused)
    {
        var hits = new List<FuiDialogHit>(1);
        var spans = new List<StyledSpan>(6);
        var col = 2; // after "│ "
        var prefix = focused ? "▸ " : "  ";
        spans.Add(new(prefix, focused ? Ink.Header : Ink.Quiet));
        col += 2;

        var labelW = Math.Clamp(innerWidth / 3, 10, 22);
        var label = PadWidth(TerminalText.Clip(field.Label, labelW), labelW);
        spans.Add(new(label, focused ? Ink.Header : Ink.Plain));
        col += TerminalText.Width(label);

        spans.Add(new("  ", Ink.Plain));
        col += 2;

        var pillStart = col;
        var pillText = field.BoolValue ? "[● 开]" : "[○ 关]";
        var pillInk = focused
            ? Ink.Selection
            : field.BoolValue ? Ink.ToolSuccess : Ink.Quiet;
        spans.Add(new(pillText, pillInk));
        var pillW = TerminalText.Width(pillText);
        hits.Add(new(FuiDialogHitKind.Toggle, 0, pillStart, pillStart + pillW, fieldIndex));
        col += pillW;

        if (!string.IsNullOrWhiteSpace(field.Hint))
        {
            var rem = innerWidth + 2 - col;
            if (rem > 4)
            {
                spans.Add(new("  ", Ink.Plain));
                spans.Add(new(TerminalText.Clip(field.Hint, rem - 2), Ink.Quiet));
            }
        }

        return new(FrameLine(spans, innerWidth, innerWidth + 4, Ink.Plain), hits, fieldIndex);
    }

    private static PaintedBodyLine BuildSliderLine(FuiDialogField field, int innerWidth, int fieldIndex, bool focused)
    {
        var hits = new List<FuiDialogHit>(3);
        var spans = new List<StyledSpan>(10);
        var col = 2;
        var prefix = focused ? "▸ " : "  ";
        spans.Add(new(prefix, focused ? Ink.Header : Ink.Quiet));
        col += 2;

        var labelW = Math.Clamp(innerWidth / 3, 10, 20);
        var label = PadWidth(TerminalText.Clip(field.Label, labelW), labelW);
        spans.Add(new(label, focused ? Ink.Header : Ink.Plain));
        col += TerminalText.Width(label);

        spans.Add(new(" ", Ink.Plain));
        col += 1;

        var valText = " " + field.FormattedNumericValue;
        var valW = TerminalText.Width(valText);
        // Layout: [-] <track> [+] <val>
        const string minus = "[-]";
        const string plus = "[+]";
        var overhead = 3 + 1 + 1 + 3 + valW;
        var trackWidth = Math.Clamp(innerWidth + 2 - col - overhead, 5, 24);

        var minusStart = col;
        spans.Add(new(minus, focused ? Ink.Header : Ink.Info));
        hits.Add(new(FuiDialogHitKind.SliderMinus, 0, minusStart, minusStart + 3, fieldIndex));
        col += 3;

        spans.Add(new(" ", Ink.Plain));
        col += 1;

        var trackStart = col;
        var thumbPos = (int)Math.Round(field.NormalizedRatio * Math.Max(0, trackWidth - 1));
        thumbPos = Math.Clamp(thumbPos, 0, trackWidth - 1);
        if (thumbPos > 0)
            spans.Add(new(new string('━', thumbPos), focused ? Ink.Header : Ink.Info));
        spans.Add(new("●", focused ? Ink.AnimPeak : Ink.Header));
        var afterThumb = trackWidth - thumbPos - 1;
        if (afterThumb > 0)
            spans.Add(new(new string('─', afterThumb), Ink.ToolBorder));
        hits.Add(new(FuiDialogHitKind.SliderTrack, 0, trackStart, trackStart + trackWidth, fieldIndex));
        col += trackWidth;

        spans.Add(new(" ", Ink.Plain));
        col += 1;

        var plusStart = col;
        spans.Add(new(plus, focused ? Ink.Header : Ink.Info));
        hits.Add(new(FuiDialogHitKind.SliderPlus, 0, plusStart, plusStart + 3, fieldIndex));
        col += 3;

        spans.Add(new(valText, focused ? Ink.Assistant : Ink.Info));
        return new(FrameLine(spans, innerWidth, innerWidth + 4, Ink.Plain), hits, fieldIndex);
    }

    private static PaintedBodyLine BuildSegmentedLine(FuiDialogField field, int innerWidth, int fieldIndex, bool focused)
    {
        var hits = new List<FuiDialogHit>(field.Options.Count);
        var spans = new List<StyledSpan>(field.Options.Count * 2 + 4);
        var col = 2;
        spans.Add(new(focused ? "▸ " : "  ", focused ? Ink.Header : Ink.Quiet));
        col += 2;

        var labelW = Math.Clamp(innerWidth / 4, 8, 16);
        var label = PadWidth(TerminalText.Clip(field.Label, labelW), labelW);
        spans.Add(new(label, focused ? Ink.Header : Ink.Plain));
        col += TerminalText.Width(label);
        spans.Add(new(" ", Ink.Plain));
        col += 1;

        var maxCol = innerWidth + 2;
        for (var i = 0; i < field.Options.Count && col < maxCol - 2; i++)
        {
            if (i > 0)
            {
                spans.Add(new(" ", Ink.Plain));
                col += 1;
            }
            var selected = i == field.SelectedIndex;
            var chip = selected ? $"[{field.Options[i].Label}]" : $" {field.Options[i].Label} ";
            var clipped = TerminalText.Clip(chip, maxCol - col);
            if (clipped.Length == 0) break;
            var w = TerminalText.Width(clipped);
            var ink = selected
                ? (focused ? Ink.Selection : Ink.Header)
                : Ink.Quiet;
            spans.Add(new(clipped, ink));
            hits.Add(new(FuiDialogHitKind.SegmentedOption, 0, col, col + w, fieldIndex, i, field.Options[i].Value));
            col += w;
        }

        return new(FrameLine(spans, innerWidth, innerWidth + 4, Ink.Plain), hits, fieldIndex);
    }

    private static void AppendChoiceListLines(List<PaintedBodyLine> target, FuiDialogField field, int innerWidth,
        int fieldIndex, bool focused, int focusedSubIndex, bool isCheckbox)
    {
        if (!string.IsNullOrWhiteSpace(field.Label))
        {
            var headerRow = FrameLine(
                [new((focused ? "▸ " : "  ") + TerminalText.Clip(field.Label, Math.Max(4, innerWidth - 2)),
                    focused ? Ink.Header : Ink.Info)],
                innerWidth, innerWidth + 4, Ink.Info);
            target.Add(new(headerRow, [], fieldIndex));
        }

        for (var i = 0; i < field.Options.Count; i++)
        {
            var opt = field.Options[i];
            var isSelected = isCheckbox ? field.CheckedIndices.Contains(i) : i == field.SelectedIndex;
            var isRowFocused = focused && (isCheckbox ? i == focusedSubIndex : i == field.SelectedIndex);
            var glyph = isCheckbox
                ? (isSelected ? "[✓] " : "[ ] ")
                : (isSelected ? "(●) " : "( ) ");
            var glyphInk = isRowFocused ? Ink.Selection : (isSelected ? Ink.ToolSuccess : Ink.Quiet);
            var textInk = isRowFocused ? Ink.Selection : (isSelected ? Ink.Plain : Ink.Info);
            var hintText = string.IsNullOrWhiteSpace(opt.Hint) ? "" : "  " + TerminalText.SingleLine(opt.Hint);
            var recBadge = opt.Recommended ? " ★ 推荐" : "";
            var labelBudget = Math.Max(4, innerWidth - 8 - TerminalText.Width(recBadge));
            var body = TerminalText.Clip(opt.Label + hintText, labelBudget);
            var spans = new List<StyledSpan>(5)
            {
                new(isRowFocused ? "  ▸ " : "    ", isRowFocused ? Ink.Header : Ink.Plain),
                new(glyph, glyphInk),
                new(body, textInk)
            };
            if (opt.Recommended)
                spans.Add(new(recBadge, isRowFocused ? Ink.Selection : Ink.Heading));
            var hitKind = isCheckbox ? FuiDialogHitKind.CheckboxOption : FuiDialogHitKind.RadioOption;
            var rowHit = new FuiDialogHit(hitKind, 0, 2, innerWidth + 2, fieldIndex, i, opt.Value);
            var row = FrameLine(spans, innerWidth, innerWidth + 4, textInk);
            target.Add(new(row, [rowHit], fieldIndex));

            if (!string.IsNullOrWhiteSpace(opt.Description))
            {
                var descSlices = new List<TerminalText.Slice>();
                TerminalText.Wrap(TerminalText.Clean(opt.Description), Math.Max(6, innerWidth - 8), 0, descSlices);
                for (var s = 0; s < Math.Min(2, descSlices.Count); s++)
                {
                    var descRow = FrameLine(
                        [new("        ", Ink.Plain), new(descSlices[s].Text, Ink.Quiet)],
                        innerWidth, innerWidth + 4, Ink.Quiet);
                    target.Add(new(descRow, [rowHit], fieldIndex));
                }
            }
        }
    }

    private static void AppendTextInputLines(List<PaintedBodyLine> target, FuiDialogField field, int innerWidth,
        int fieldIndex, bool focused)
    {
        var labelRow = FrameLine(
            [new((focused ? "▸ " : "  ") + TerminalText.Clip(field.Label, Math.Max(4, innerWidth - 2)),
                focused ? Ink.Header : Ink.Info)],
            innerWidth, innerWidth + 4, Ink.Info);
        target.Add(new(labelRow, [], fieldIndex));

        var boxWidth = Math.Max(8, innerWidth - 4);
        var shownRaw = field.TextValue.Length == 0
            ? field.Placeholder
            : field.Multiline ? field.TextValue.Replace('\n', '↵') : field.TextValue;
        var isPlaceholder = field.TextValue.Length == 0;
        var shown = TerminalText.Clip(shownRaw, boxWidth - 2);
        var padded = PadWidth(shown, boxWidth - 2);
        var borderInk = focused ? Ink.BorderActive : Ink.ToolBorder;
        var textInk = isPlaceholder ? Ink.Quiet : (focused ? Ink.Composer : Ink.Plain);

        var spans = new List<StyledSpan>(5)
        {
            new("  [ ", borderInk),
            new(padded, textInk),
            new(" ]", borderInk)
        };
        var inputStartCol = 2 + 4; // "│ " + "  [ "
        var caretOffset = isPlaceholder
            ? 0
            : Math.Min(boxWidth - 2, TerminalText.Width(field.TextValue.AsSpan(0, Math.Clamp(field.TextCursor, 0, field.TextValue.Length))));
        var row = FrameLine(spans, innerWidth, innerWidth + 4, textInk);
        target.Add(new(row,
            [new(FuiDialogHitKind.TextInput, 0, inputStartCol, inputStartCol + boxWidth - 2, fieldIndex)],
            fieldIndex,
            HasCursor: focused,
            CursorCol: inputStartCol + caretOffset));
    }

    private static void AppendColorPaletteLines(List<PaintedBodyLine> target, FuiDialogField field, int innerWidth,
        int fieldIndex, bool focused)
    {
        var rgb = field.ColorRgb & 0xFFFFFF;
        var r = (rgb >> 16) & 0xFF;
        var g = (rgb >> 8) & 0xFF;
        var b = rgb & 0xFF;
        var hex = FuiBorderColors.FormatHex(rgb);
        var headerSpans = new List<StyledSpan>(6)
        {
            new(focused ? "▸ " : "  ", focused ? Ink.Header : Ink.Quiet),
            new(field.Label, focused ? Ink.Header : Ink.Info),
            new("  ", Ink.Plain),
            new("████████", Ink.Plain, FgRgb: rgb),
            new($"  {hex}", focused ? Ink.Assistant : Ink.Plain),
            new($"  (R:{r} G:{g} B:{b})", Ink.Quiet)
        };
        target.Add(new(FrameLine(headerSpans, innerWidth, innerWidth + 4, Ink.Plain), [], fieldIndex));

        var swatches = field.SwatchColors;
        var cols = Math.Max(1, field.SwatchCols);
        if (swatches.Length == 0) return;

        var wideCells = innerWidth >= cols * 4 + 2;
        var cellWidth = wideCells ? 4 : 3;
        var gridRows = (swatches.Length + cols - 1) / cols;
        for (var rowIdx = 0; rowIdx < gridRows; rowIdx++)
        {
            var spans = new List<StyledSpan>(cols * 3 + 2);
            var hits = new List<FuiDialogHit>(cols);
            var col = 2; // after "│ "
            spans.Add(new("  ", Ink.Plain));
            col += 2;
            for (var c = 0; c < cols; c++)
            {
                var idx = rowIdx * cols + c;
                if (idx >= swatches.Length) break;
                if (col + cellWidth > innerWidth + 2) break;
                var swatchRgb = swatches[idx];
                var selected = idx == field.SelectedIndex;
                var cellStart = col;
                if (wideCells)
                {
                    if (selected)
                    {
                        var markerInk = focused ? Ink.Header : Ink.Info;
                        spans.Add(new("[", markerInk));
                        spans.Add(new("██", Ink.Plain, FgRgb: swatchRgb));
                        spans.Add(new("]", markerInk));
                    }
                    else
                    {
                        spans.Add(new(" ", Ink.Plain));
                        spans.Add(new("██", Ink.Plain, FgRgb: swatchRgb));
                        spans.Add(new(" ", Ink.Plain));
                    }
                }
                else
                {
                    spans.Add(new(selected ? "▸" : " ", selected ? (focused ? Ink.Header : Ink.Info) : Ink.Plain));
                    spans.Add(new("██", Ink.Plain, FgRgb: swatchRgb));
                }
                hits.Add(new(FuiDialogHitKind.ColorSwatch, 0, cellStart, cellStart + cellWidth, fieldIndex, idx,
                    FuiBorderColors.FormatHex(swatchRgb)));
                col += cellWidth;
            }
            target.Add(new(FrameLine(spans, innerWidth, innerWidth + 4, Ink.Plain), hits, fieldIndex));
        }
    }

    private static ScreenRow FrameLine(List<StyledSpan> innerSpans, int innerWidth, int columns, Ink fallbackInk)
    {
        var spans = new List<StyledSpan>(innerSpans.Count + 4)
        {
            new("│ ", Ink.ToolBorder)
        };
        var used = 0;
        foreach (var sp in innerSpans)
        {
            if (used >= innerWidth) break;
            var clipped = TerminalText.Clip(sp.Text, innerWidth - used);
            if (clipped.Length == 0) continue;
            spans.Add(sp with { Text = clipped });
            used += TerminalText.Width(clipped);
        }
        if (used < innerWidth)
            spans.Add(new(new string(' ', innerWidth - used), Ink.Plain));
        spans.Add(new(" │", Ink.ToolBorder));
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), fallbackInk, Spans: list);
    }

    private static ScreenRow OverlayScrollbar(ScreenRow row, int columns, bool isThumb)
    {
        if (row.Spans is not { Count: > 1 } spans) return row;
        var list = new List<StyledSpan>(spans.Count + 1);
        for (var i = 0; i < spans.Count - 1; i++) list.Add(spans[i]);
        // Replace trailing " │" with scrollbar indicator + border.
        list.Add(new(isThumb ? "┃" : "│", isThumb ? Ink.BorderActive : Ink.ToolBorder));
        list.Add(new("│", Ink.ToolBorder));
        var built = StyledSpanList.From(list);
        return new(TerminalText.Clip(built.Text, columns), row.Ink, Spans: built);
    }

    private static string PadWidth(string text, int width)
    {
        var w = TerminalText.Width(text);
        return w >= width ? text : text + new string(' ', width - w);
    }
}
