using System.Text;
using System.Text.RegularExpressions;

namespace FuFuCode.Fui;

// GFM + extended table renderer modeled on oh-my-pi (packages/tui/src/text/markdown/table.ts):
// word-aware column sizing (MAX_WORD=30), multi-line cell wrapping (never truncating cells
// to one line), per-span borders & inline link styling, inter-row separators, plus
// multi-header rows, colspan (`||`), and rowspan (`^^`).
internal static partial class MarkdownTable
{
    private const string Gap = " │ ";
    private const int MaxColumns = 32;
    private const int MaxHeaderRows = 4;
    private const int MaxWord = 30;
    private enum Alignment { Left, Center, Right }

    private readonly record struct CellSpec(string RawText, int ColSpan);
    private readonly record struct GridCell(
        string Text,
        IReadOnlyList<IReadOnlyList<StyledSpan>> LogicalLines,
        int StartCol,
        int ColSpan,
        bool IsRowSpanContinuation);

    private sealed class GridRow
    {
        internal required GridCell[] Cells { get; init; }
        internal required int[] SlotOwner { get; init; } // maps col -> index in Cells
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrTagRegex();

    internal static bool TryFormat(IReadOnlyList<MarkdownLines.SourceLine> lines, int start, int width,
        List<MarkdownLines.Row> rows, out int next, MarkdownDocumentContext? context = null,
        bool allowMath = true, FormulaRenderOptions? mathOptions = null, Ink bodyInk = Ink.Plain)
    {
        next = start;
        if (start + 1 >= lines.Count || !lines[start].Complete || !HasUnescapedPipe(lines[start].Text)) return false;
        if (StartsBlock(lines[start].Text)) return false;

        // Locate alignment delimiter row (supports 1..MaxHeaderRows header rows).
        var delimIdx = -1;
        Alignment[] alignment = [];
        var maxDelim = Math.Min(start + MaxHeaderRows, lines.Count - 1);
        for (var cand = start + 1; cand <= maxDelim; cand++)
        {
            var delimCells = SplitRawCells(lines[cand].Text);
            if (delimCells.Count is > 0 and <= MaxColumns && TryAlignment(delimCells, out var parsedAlign))
            {
                delimIdx = cand;
                alignment = parsedAlign;
                break;
            }
            // Any intermediate header candidate must itself be a complete table-like row.
            if (!lines[cand].Complete || string.IsNullOrWhiteSpace(lines[cand].Text) ||
                StartsBlock(lines[cand].Text) || !HasUnescapedPipe(lines[cand].Text))
            {
                return false;
            }
        }
        if (delimIdx < 0) return false;

        var count = alignment.Length;
        var headerSpecs = new List<List<CellSpec>>(delimIdx - start);
        for (var h = start; h < delimIdx; h++)
        {
            var specs = SplitCellsWithSpans(lines[h].Text);
            var spanTotal = TotalSpan(specs);
            if (specs.Count == 0 || spanTotal == 0) return false;
            // For a single header row with no colspan markers, require exact column count match as in GFM.
            if (delimIdx == start + 1 && specs.All(s => s.ColSpan == 1) && spanTotal != count) return false;
            if (spanTotal > count)
            {
                // When raw cell count still fits within the delimiter column count, an author or LLM
                // wrote `||` that over-counted colspan (e.g. `| 区域 || 指标 | Q1 | Q2 |` over 4 columns).
                // Clamp excess ColSpan values so every column renders instead of rejecting the table.
                if (specs.Count > count) return false;
                ClampColSpans(specs, count);
            }
            headerSpecs.Add(specs);
        }

        var boxedOverhead = 3 * count + 1;
        var boxed = width >= 24 && width - boxedOverhead >= count;

        var headerRows = new List<GridRow>(headerSpecs.Count);
        for (var h = 0; h < headerSpecs.Count; h++)
        {
            var prev = h > 0 ? headerRows[h - 1] : null;
            headerRows.Add(BuildGridRow(headerSpecs[h], count, prev, context, Ink.Heading, allowMath, mathOptions));
        }

        var bodyRows = new List<GridRow>();
        string? partial = null;
        var end = delimIdx + 1;
        while (end < lines.Count)
        {
            var line = lines[end];
            if (string.IsNullOrWhiteSpace(line.Text) || StartsBlock(line.Text)) break;
            if (!line.Complete && !EndsWithUnescapedPipe(line.Text))
            {
                // Keep a streaming partial tail row outside fixed column geometry so existing
                // rows do not jitter while tokens arrive.
                partial = TerminalText.Clean(line.Text);
                end++;
                break;
            }
            var specs = SplitCellsWithSpans(line.Text);
            if (TotalSpan(specs) > count && specs.Count <= count)
                ClampColSpans(specs, count);
            var prev = bodyRows.Count > 0 ? bodyRows[^1] : null;
            bodyRows.Add(BuildGridRow(specs, count, prev, context, bodyInk, allowMath, mathOptions));
            end++;
        }

        var overhead = boxed ? boxedOverhead : Gap.Length * (count - 1);
        var available = width - overhead;
        if (available < count) return false;

        var widths = ComputeColumnWidths(headerRows, bodyRows, count, available);
        if (boxed)
        {
            rows.Add(new(BoxRule(null, headerRows[0], widths), Ink.ToolBorder));
            for (var h = 0; h < headerRows.Count; h++)
            {
                EmitWrappedRow(rows, headerRows[h], widths, alignment, Ink.Heading, boxed: true);
                if (h < headerRows.Count - 1)
                    rows.Add(new(BoxRule(headerRows[h], headerRows[h + 1], widths), Ink.ToolBorder));
            }
            var firstBody = bodyRows.Count > 0 ? bodyRows[0] : null;
            rows.Add(new(BoxRule(headerRows[^1], firstBody, widths), Ink.ToolBorder));
            for (var r = 0; r < bodyRows.Count; r++)
            {
                EmitWrappedRow(rows, bodyRows[r], widths, alignment, bodyInk, boxed: true);
                if (r < bodyRows.Count - 1)
                    rows.Add(new(BoxRule(bodyRows[r], bodyRows[r + 1], widths), Ink.ToolBorder));
            }
            if (bodyRows.Count > 0)
                rows.Add(new(BoxRule(bodyRows[^1], null, widths), Ink.ToolBorder));
        }
        else
        {
            for (var h = 0; h < headerRows.Count; h++)
                EmitWrappedRow(rows, headerRows[h], widths, alignment, Ink.Heading, boxed: false);
            rows.Add(new(string.Join("─┼─", widths.Select(value => new string('─', value))), Ink.Quiet));
            foreach (var row in bodyRows)
                EmitWrappedRow(rows, row, widths, alignment, bodyInk, boxed: false);
        }

        if (partial is not null)
        {
            var prefix = width >= 3 ? "  " : "";
            rows.Add(new(prefix + TerminalText.Clip(partial, Math.Max(1, width - prefix.Length)), Ink.Quiet));
        }
        next = end;
        return true;
    }

    internal static string FormatInline(string text) => MarkdownInline.Plain(text);

    private static GridRow BuildGridRow(List<CellSpec> specs, int count, GridRow? above, MarkdownDocumentContext? context,
        Ink cellInk, bool allowMath, FormulaRenderOptions? mathOptions)
    {
        var cells = new List<GridCell>(count);
        var slotOwner = new int[count];
        Array.Fill(slotOwner, -1);
        var col = 0;
        foreach (var spec in specs)
        {
            if (col >= count) break;
            var span = Math.Min(Math.Max(1, spec.ColSpan), count - col);
            var rawTrimmed = spec.RawText.Trim();
            var isRowSpanCont = above is not null &&
                string.Equals(rawTrimmed, "^^", StringComparison.Ordinal) &&
                MatchesAboveSpan(above, col, span);
            string formatted;
            IReadOnlyList<IReadOnlyList<StyledSpan>> logicalLines;
            if (isRowSpanCont)
            {
                formatted = "";
                logicalLines = [];
            }
            else
            {
                formatted = FormatCell(spec.RawText, cellInk, context, allowMath, mathOptions, out logicalLines);
            }
            var idx = cells.Count;
            cells.Add(new(formatted, logicalLines, col, span, isRowSpanCont));
            for (var k = 0; k < span; k++) slotOwner[col + k] = idx;
            col += span;
        }
        while (col < count)
        {
            var idx = cells.Count;
            cells.Add(new("", [], col, 1, false));
            slotOwner[col] = idx;
            col++;
        }
        return new GridRow { Cells = [.. cells], SlotOwner = slotOwner };
    }

    private static bool MatchesAboveSpan(GridRow above, int startCol, int colSpan)
    {
        if (startCol < 0 || startCol >= above.SlotOwner.Length) return false;
        var ownerIdx = above.SlotOwner[startCol];
        if (ownerIdx < 0) return false;
        var aboveCell = above.Cells[ownerIdx];
        return aboveCell.StartCol == startCol && aboveCell.ColSpan == colSpan;
    }

    private static bool HasVerticalDivider(GridRow? row, int boundary, int colCount)
    {
        if (row is null) return false;
        if (boundary == 0 || boundary == colCount) return true;
        return row.SlotOwner[boundary - 1] != row.SlotOwner[boundary];
    }

    private static bool HasHorizontalSegment(GridRow? below, int col) =>
        below is null || !below.Cells[below.SlotOwner[col]].IsRowSpanContinuation;

    private static string BoxRule(GridRow? above, GridRow? below, int[] widths)
    {
        var count = widths.Length;
        var sb = new StringBuilder();
        for (var b = 0; b <= count; b++)
        {
            var up = HasVerticalDivider(above, b, count);
            var down = HasVerticalDivider(below, b, count);
            var left = b > 0 && HasHorizontalSegment(below, b - 1);
            var right = b < count && HasHorizontalSegment(below, b);
            sb.Append(BoxJunction(up, down, left, right));
            if (b < count)
                sb.Append(right ? '─' : ' ', widths[b] + 2);
        }
        return sb.ToString();
    }

    private static char BoxJunction(bool up, bool down, bool left, bool right) => (up, down, left, right) switch
    {
        (false, true, false, true) => '┌',
        (false, true, true, false) => '┐',
        (true, false, false, true) => '└',
        (true, false, true, false) => '┘',
        (true, true, false, true) => '├',
        (true, true, true, false) => '┤',
        (false, true, true, true) => '┬',
        (true, false, true, true) => '┴',
        (true, true, true, true) => '┼',
        (true, true, false, false) => '│',
        (false, false, true, true) => '─',
        (true, false, false, false) => '╵',
        (false, true, false, false) => '╷',
        (false, false, true, false) => '╴',
        (false, false, false, true) => '╶',
        _ => ' '
    };

    private static int[] ComputeColumnWidths(List<GridRow> headers, List<GridRow> body, int count, int available)
    {
        var natural = new int[count];
        var words = new int[count];
        Array.Fill(natural, 1);
        Array.Fill(words, 1);

        var spanned = new List<GridCell>();

        void ScanRow(GridRow row)
        {
            foreach (var cell in row.Cells)
            {
                if (cell.IsRowSpanContinuation) continue;
                if (cell.ColSpan == 1)
                {
                    var c = cell.StartCol;
                    natural[c] = Math.Max(natural[c], MaxLineWidth(cell.Text));
                    words[c] = Math.Max(words[c], LongestWord(cell.Text));
                }
                else
                {
                    spanned.Add(cell);
                }
            }
        }

        foreach (var h in headers) ScanRow(h);
        foreach (var r in body) ScanRow(r);

        // Expand columns cleanly when a col-spanned cell is naturally wider than its constituent columns + gaps.
        foreach (var cell in spanned)
        {
            var needed = MaxLineWidth(cell.Text);
            var existing = (cell.ColSpan - 1) * Gap.Length;
            for (var k = 0; k < cell.ColSpan; k++) existing += natural[cell.StartCol + k];
            if (needed > existing)
            {
                var deficit = needed - existing;
                var each = deficit / cell.ColSpan;
                var rem = deficit % cell.ColSpan;
                for (var k = 0; k < cell.ColSpan; k++)
                    natural[cell.StartCol + k] += each + (k < rem ? 1 : 0);
            }
        }

        var naturalTotal = 0;
        for (var c = 0; c < count; c++) naturalTotal += natural[c];
        if (naturalTotal <= available)
        {
            var fit = new int[count];
            for (var c = 0; c < count; c++) fit[c] = Math.Max(natural[c], words[c]);
            return fit;
        }

        return FitColumns(natural, words, available);
    }

    // Mirrors oh-my-pi fitColumns: reserve longest unbroken word per column (shrinking proportionally
    // if minimum words exceed available), then distribute remaining room by growth potential.
    private static int[] FitColumns(int[] natural, int[] words, int available)
    {
        var count = natural.Length;
        var min = new int[count];
        var minTotal = 0;
        for (var i = 0; i < count; i++)
        {
            min[i] = Math.Max(1, words[i]);
            minTotal += min[i];
        }

        if (minTotal > available)
        {
            Array.Fill(min, 1);
            var spare = available - count;
            if (spare > 0)
            {
                var weight = 0;
                for (var i = 0; i < count; i++) weight += Math.Max(0, words[i] - 1);
                var given = 0;
                for (var i = 0; i < count; i++)
                {
                    var grow = weight > 0 ? (int)Math.Floor((double)Math.Max(0, words[i] - 1) / weight * spare) : 0;
                    min[i] += grow;
                    given += grow;
                }
                for (var i = 0; given < spare && i < count; i++, given++) min[i]++;
            }
            minTotal = 0;
            for (var i = 0; i < count; i++) minTotal += min[i];
        }

        var potential = 0;
        for (var i = 0; i < count; i++) potential += Math.Max(0, natural[i] - min[i]);
        var extra = Math.Max(0, available - minTotal);

        var widths = new int[count];
        var sum = 0;
        for (var i = 0; i < count; i++)
        {
            widths[i] = potential > 0
                ? min[i] + (int)Math.Floor((double)Math.Max(0, natural[i] - min[i]) / potential * extra)
                : min[i];
            sum += widths[i];
        }

        var remaining = available - sum;
        while (remaining > 0)
        {
            var grew = false;
            for (var i = 0; i < count && remaining > 0; i++)
            {
                if (widths[i] < natural[i])
                {
                    widths[i]++;
                    remaining--;
                    grew = true;
                }
            }
            if (!grew) break;
        }
        return widths;
    }

    private static int MaxLineWidth(string text)
    {
        if (text.Length == 0) return 0;
        var best = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] == '\n')
            {
                var w = TerminalText.Width(text.AsSpan(start, i - start));
                if (w > best) best = w;
                start = i + 1;
            }
        }
        return best;
    }

    // Widest unbroken token in cells, capped at MaxWord (30). CJK characters break cleanly at char
    // boundaries (width 2), while ASCII identifiers (e.g. read_file) stay intact so code names don't split.
    private static int LongestWord(string text)
    {
        var longest = 0;
        var run = 0;
        Span<char> buf = stackalloc char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (run > longest) longest = run;
                run = 0;
                continue;
            }
            var len = rune.EncodeToUtf16(buf);
            var w = TerminalText.GlyphWidth(buf[..len]);
            if (w >= 2)
            {
                if (run > longest) longest = run;
                if (w > longest) longest = w;
                run = 0;
            }
            else
            {
                run += w;
            }
        }
        if (run > longest) longest = run;
        return Math.Min(longest, MaxWord);
    }

    private static List<StyledLine> WrapCell(GridCell cell, int colWidth)
    {
        colWidth = Math.Max(1, colWidth);
        var wrapped = new List<StyledLine>();
        foreach (var logical in cell.LogicalLines)
        {
            var trimmed = TrimOuterSpaceSpans(logical);
            if (trimmed.Count == 0)
            {
                wrapped.Add(new("", StyledSpanList.From([])));
                continue;
            }
            var lines = StyledText.Wrap(trimmed, colWidth);
            if (lines.Count == 0) wrapped.Add(new("", StyledSpanList.From([])));
            else wrapped.AddRange(lines);
        }
        while (wrapped.Count > 1 && wrapped[^1].Text.Length == 0)
            wrapped.RemoveAt(wrapped.Count - 1);
        if (wrapped.Count == 0)
            wrapped.Add(new("", StyledSpanList.From([])));
        return wrapped;
    }

    private static List<StyledSpan> TrimOuterSpaceSpans(IReadOnlyList<StyledSpan> spans)
    {
        if (spans.Count == 0) return [];
        var list = new List<StyledSpan>(spans);
        while (list.Count > 0)
        {
            var trimmed = list[0].Text.TrimStart(' ');
            if (trimmed.Length == 0) { list.RemoveAt(0); continue; }
            if (trimmed.Length != list[0].Text.Length) list[0] = list[0] with { Text = trimmed };
            break;
        }
        while (list.Count > 0)
        {
            var last = list.Count - 1;
            var trimmed = list[last].Text.TrimEnd(' ');
            if (trimmed.Length == 0) { list.RemoveAt(last); continue; }
            if (trimmed.Length != list[last].Text.Length) list[last] = list[last] with { Text = trimmed };
            break;
        }
        return list;
    }

    private static int SpanWidth(int[] widths, int startCol, int colSpan)
    {
        var total = (colSpan - 1) * Gap.Length;
        for (var k = 0; k < colSpan; k++) total += widths[startCol + k];
        return total;
    }

    private static void EmitWrappedRow(List<MarkdownLines.Row> rows, GridRow gridRow, int[] widths,
        Alignment[] alignment, Ink cellInk, bool boxed)
    {
        var wrapped = new List<StyledLine>[gridRow.Cells.Length];
        var cellWidths = new int[gridRow.Cells.Length];
        var height = 1;
        for (var i = 0; i < gridRow.Cells.Length; i++)
        {
            var cell = gridRow.Cells[i];
            cellWidths[i] = SpanWidth(widths, cell.StartCol, cell.ColSpan);
            wrapped[i] = cell.IsRowSpanContinuation ? [new("", StyledSpanList.From([]))] : WrapCell(cell, cellWidths[i]);
            if (wrapped[i].Count > height) height = wrapped[i].Count;
        }

        var borderInk = boxed ? Ink.ToolBorder : Ink.Quiet;
        for (var lineIdx = 0; lineIdx < height; lineIdx++)
        {
            var spans = new List<StyledSpan>(gridRow.Cells.Length * 4 + 2);
            var raw = new StringBuilder();
            if (boxed)
            {
                AppendSpan(spans, raw, new("│ ", borderInk));
            }
            for (var i = 0; i < gridRow.Cells.Length; i++)
            {
                var cell = gridRow.Cells[i];
                if (i > 0)
                    AppendSpan(spans, raw, new(Gap, borderInk));

                var w = cellWidths[i];
                var cellLine = lineIdx < wrapped[i].Count ? wrapped[i][lineIdx] : new("", StyledSpanList.From([]));
                var shownSpans = TerminalText.Width(cellLine.Text) > w
                    ? ClipSpans(cellLine.Spans, w, out var shownWidth)
                    : MeasureSpans(cellLine.Spans, out shownWidth);
                var padding = Math.Max(0, w - shownWidth);
                var align = cell.ColSpan > 1 ? Alignment.Center : alignment[cell.StartCol];
                var leftPad = align switch
                {
                    Alignment.Right => padding,
                    Alignment.Center => padding / 2,
                    _ => 0
                };
                var rightPad = padding - leftPad;
                if (leftPad > 0)
                    AppendSpan(spans, raw, new(new string(' ', leftPad), cellInk));
                foreach (var s in shownSpans)
                    AppendSpan(spans, raw, s);
                if (rightPad > 0)
                    AppendSpan(spans, raw, new(new string(' ', rightPad), cellInk));
            }
            if (boxed)
                AppendSpan(spans, raw, new(" │", borderInk));
            rows.Add(new(raw.ToString(), cellInk, StyledSpanList.From(spans)));
        }
    }

    private static IReadOnlyList<StyledSpan> MeasureSpans(IReadOnlyList<StyledSpan> spans, out int totalWidth)
    {
        totalWidth = 0;
        foreach (var s in spans)
            totalWidth += TerminalText.Width(s.Text);
        return spans;
    }

    private static IReadOnlyList<StyledSpan> ClipSpans(IReadOnlyList<StyledSpan> spans, int maxWidth, out int usedWidth)
    {
        usedWidth = 0;
        if (maxWidth <= 0 || spans.Count == 0) return [];
        var clipped = new List<StyledSpan>(spans.Count);
        foreach (var span in spans)
        {
            if (usedWidth >= maxWidth) break;
            if (span.Text.Length == 0) continue;
            var w = TerminalText.Width(span.Text);
            if (usedWidth + w <= maxWidth)
            {
                clipped.Add(span);
                usedWidth += w;
            }
            else
            {
                var part = TerminalText.Clip(span.Text, maxWidth - usedWidth);
                if (part.Length > 0)
                {
                    clipped.Add(span with { Text = part });
                    usedWidth += TerminalText.Width(part);
                }
                break;
            }
        }
        return clipped;
    }

    private static void AppendSpan(List<StyledSpan> spans, StringBuilder raw, StyledSpan next)
    {
        if (next.Text.Length == 0) return;
        raw.Append(next.Text);
        if (spans.Count > 0 &&
            spans[^1].Ink == next.Ink &&
            spans[^1].Link == next.Link &&
            spans[^1].FgRgb == next.FgRgb &&
            spans[^1].BgRgb == next.BgRgb)
        {
            spans[^1] = spans[^1] with { Text = spans[^1].Text + next.Text };
        }
        else
        {
            spans.Add(next);
        }
    }

    private static string FormatCell(string text, Ink cellInk, MarkdownDocumentContext? context,
        bool allowMath, FormulaRenderOptions? mathOptions, out IReadOnlyList<IReadOnlyList<StyledSpan>> logicalLines)
    {
        var normalized = BrTagRegex().Replace(text, "\n");
        var parts = normalized.Split('\n');
        var lines = new List<IReadOnlyList<StyledSpan>>(parts.Length);
        var full = new StringBuilder();
        var isDark = mathOptions?.IsDark ?? true;
        var isTypstSyntax = string.Equals(mathOptions?.MathSyntax, "typst", StringComparison.OrdinalIgnoreCase);

        for (var i = 0; i < parts.Length; i++)
        {
            var clean = TerminalText.Clean(parts[i]).Replace('\n', ' ').Trim();
            var unescaped = clean.Replace("\\|", "|", StringComparison.Ordinal);
            var lineSpans = FormatCellLineSpans(unescaped, cellInk, context, allowMath, isDark, isTypstSyntax);
            lines.Add(lineSpans);
            if (i > 0) full.Append('\n');
            foreach (var s in lineSpans) full.Append(s.Text);
        }
        logicalLines = lines;
        return full.ToString();
    }

    private static IReadOnlyList<StyledSpan> FormatCellLineSpans(string line, Ink cellInk,
        MarkdownDocumentContext? context, bool allowMath, bool isDark, bool isTypstSyntax)
    {
        if (line.Length == 0) return [];
        if (!allowMath || (!line.Contains('$') && !line.Contains(@"\(", StringComparison.Ordinal)) ||
            !MarkdownInline.HasMathOutsideCode(line))
        {
            return MarkdownInline.FormatSpans(line, cellInk, context, stripHardBreaks: true);
        }

        var result = new List<StyledSpan>(8);
        var literal = 0;
        var code = 0;

        void AppendProse(int from, int to)
        {
            if (to <= from) return;
            foreach (var s in MarkdownInline.FormatSpans(line[from..to], cellInk, context, stripHardBreaks: true))
                MergeSpan(result, s);
        }

        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '`')
            {
                var size = 1;
                while (i + size < line.Length && line[i + size] == '`') size++;
                if (code == 0) code = size;
                else if (size == code) code = 0;
                i += size - 1;
                continue;
            }
            if (code != 0 || line[i] is not ('$' or '\\') || IsEscaped(line, i)) continue;

            var dollar = line[i] == '$';
            if (dollar)
            {
                if ((i > 0 && line[i - 1] == '$') || i + 1 >= line.Length || line[i + 1] == '$') continue;
                if (!isTypstSyntax && char.IsWhiteSpace(line[i + 1])) continue;
                if (isTypstSyntax && char.IsAsciiDigit(line[i + 1]) && line.IndexOf('$', i + 1) <= i + 1) continue;
            }
            else if (i + 1 >= line.Length || line[i + 1] != '(')
            {
                continue;
            }

            var offset = i + (dollar ? 1 : 2);
            var close = dollar ? "$" : @"\)";
            var limit = Math.Min(line.Length - offset, FormulaRaster.MaxSourceLength + close.Length);
            var pos = line.AsSpan(offset, limit).IndexOf(close.AsSpan(), StringComparison.Ordinal);
            if (pos < 1) continue;
            var end = offset + pos;
            if (IsEscaped(line, end)) continue;
            if (dollar)
            {
                if (!isTypstSyntax && char.IsWhiteSpace(line[end - 1])) continue;
                if (end + 1 < line.Length && (char.IsDigit(line[end + 1]) || line[end + 1] == '$')) continue;
            }

            var expr = line[offset..end].Trim();
            if (expr.Length == 0) continue;

            AppendProse(literal, i);
            if (dollar && isTypstSyntax)
            {
                var typst = UnicodeMath.FormatTypstFallback(expr);
                var shown = string.IsNullOrEmpty(typst) ? line[i..(end + close.Length)] : typst;
                MergeSpan(result, new(shown, cellInk));
            }
            else
            {
                var expanded = LatexPreprocessor.ExpandMacros(expr);
                var uniSpans = UnicodeMath.FormatSpans(expanded, cellInk, isDark);
                if (uniSpans.Count > 0 && !HasUnconvertedCommand(uniSpans))
                {
                    foreach (var s in uniSpans) MergeSpan(result, s);
                }
                else
                {
                    // Protect unrendered $...$ / \(...\) from MarkdownInline superscripts (^...^).
                    MergeSpan(result, new(line[i..(end + close.Length)], cellInk));
                }
            }
            literal = end + close.Length;
            i = literal - 1;
        }

        AppendProse(literal, line.Length);
        return result;
    }

    private static bool HasUnconvertedCommand(IReadOnlyList<StyledSpan> spans)
    {
        foreach (var s in spans)
        {
            var t = s.Text;
            for (var i = 0; i < t.Length - 1; i++)
            {
                if (t[i] == '\\' && char.IsAsciiLetter(t[i + 1])) return true;
            }
        }
        return false;
    }

    private static void MergeSpan(List<StyledSpan> list, StyledSpan next)
    {
        if (next.Text.Length == 0) return;
        if (list.Count > 0 &&
            list[^1].Ink == next.Ink &&
            list[^1].Link == next.Link &&
            list[^1].FgRgb == next.FgRgb &&
            list[^1].BgRgb == next.BgRgb)
        {
            list[^1] = list[^1] with { Text = list[^1].Text + next.Text };
        }
        else
        {
            list.Add(next);
        }
    }

    private static bool TryAlignment(List<string> cells, out Alignment[] alignment)
    {
        alignment = new Alignment[cells.Count];
        for (var i = 0; i < cells.Count; i++)
        {
            var value = cells[i].Trim();
            var left = value.StartsWith(':');
            var right = value.EndsWith(':');
            var dashes = value.Length - (left ? 1 : 0) - (right ? 1 : 0);
            if (dashes < 1 || value.Trim(':').Any(ch => ch != '-')) return false;
            alignment[i] = left && right ? Alignment.Center : right ? Alignment.Right : Alignment.Left;
        }
        return true;
    }

    private static int TotalSpan(List<CellSpec> specs)
    {
        var total = 0;
        foreach (var s in specs) total += s.ColSpan;
        return total;
    }

    private static void ClampColSpans(List<CellSpec> specs, int count)
    {
        var excess = TotalSpan(specs) - count;
        if (excess <= 0) return;
        for (var i = specs.Count - 1; i >= 0 && excess > 0; i--)
        {
            if (specs[i].ColSpan <= 1) continue;
            var drop = Math.Min(excess, specs[i].ColSpan - 1);
            specs[i] = specs[i] with { ColSpan = specs[i].ColSpan - drop };
            excess -= drop;
        }
    }

    private static List<string> SplitRawCells(string line)
    {
        var cells = new List<string>();
        var start = 0;
        var pipe = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '|' || IsEscaped(line, i)) continue;
            pipe = true;
            cells.Add(line[start..i]);
            start = i + 1;
        }
        if (!pipe) return cells;
        cells.Add(line[start..]);
        if (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[0]) && StartsWithPipe(line)) cells.RemoveAt(0);
        if (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[^1]) && EndsWithUnescapedPipe(line)) cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    // Splits a table row into cells while collapsing adjacent `||` (zero characters between pipes)
    // into ColSpan++ on the preceding cell. Space-separated empty cells like `| |` stay normal cells.
    private static List<CellSpec> SplitCellsWithSpans(string line)
    {
        var segments = new List<string>();
        var start = 0;
        var pipe = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '|' || IsEscaped(line, i)) continue;
            pipe = true;
            segments.Add(line[start..i]);
            start = i + 1;
        }
        if (!pipe) return [];
        segments.Add(line[start..]);
        if (segments.Count > 0 && string.IsNullOrWhiteSpace(segments[0]) && StartsWithPipe(line))
            segments.RemoveAt(0);
        if (segments.Count > 0 && string.IsNullOrWhiteSpace(segments[^1]) && EndsWithUnescapedPipe(line))
            segments.RemoveAt(segments.Count - 1);

        var result = new List<CellSpec>(segments.Count);
        foreach (var seg in segments)
        {
            if (seg.Length == 0 && result.Count > 0)
            {
                result[^1] = result[^1] with { ColSpan = result[^1].ColSpan + 1 };
            }
            else
            {
                result.Add(new(seg, 1));
            }
        }
        return result;
    }

    private static bool StartsWithPipe(string line)
    {
        foreach (var ch in line)
        {
            if (char.IsWhiteSpace(ch)) continue;
            return ch == '|';
        }
        return false;
    }

    private static bool HasUnescapedPipe(string line)
    {
        for (var i = 0; i < line.Length; i++)
            if (line[i] == '|' && !IsEscaped(line, i)) return true;
        return false;
    }

    private static bool EndsWithUnescapedPipe(string line)
    {
        var end = line.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(line[end])) end--;
        return end >= 0 && line[end] == '|' && !IsEscaped(line, end);
    }

    private static bool IsEscaped(string text, int index)
    {
        var slashes = 0;
        while (index > 0 && text[--index] == '\\') slashes++;
        return (slashes & 1) != 0;
    }

    private static bool StartsBlock(string line)
    {
        var value = line.TrimStart();
        if (value.Length == 0) return false;
        if (value.StartsWith("```", StringComparison.Ordinal) || value.StartsWith("~~~", StringComparison.Ordinal)) return true;
        if (value[0] == '#')
        {
            var depth = 0;
            while (depth < value.Length && depth < 6 && value[depth] == '#') depth++;
            if (depth > 0 && (depth == value.Length || value[depth] == ' ')) return true;
        }
        if (value[0] == '>') return true;
        if (value.Length > 1 && value[0] is '-' or '+' or '*' && value[1] == ' ') return true;
        var digits = 0;
        while (digits < value.Length && digits < 9 && char.IsAsciiDigit(value[digits])) digits++;
        if (digits > 0 && digits + 1 < value.Length && value[digits] is '.' or ')' && value[digits + 1] == ' ') return true;
        return MarkdownLines.IsRule(value);
    }
}
