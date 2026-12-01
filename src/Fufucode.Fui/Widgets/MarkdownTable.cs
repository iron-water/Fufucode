using System.Text;
using System.Text.RegularExpressions;

namespace Fufucode.Fui;

// GFM table renderer modeled on oh-my-pi (packages/tui/src/text/markdown/table.ts):
// word-aware column sizing (MAX_WORD=30), multi-line cell wrapping (never truncating cells
// to one line), per-span borders & inline link styling, and row separators between body rows.
internal static partial class MarkdownTable
{
    private const string Gap = " │ ";
    private const int MaxColumns = 32;
    private const int MaxWord = 30;
    private enum Alignment { Left, Center, Right }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrTagRegex();

    internal static bool TryFormat(IReadOnlyList<MarkdownLines.SourceLine> lines, int start, int width,
        List<MarkdownLines.Row> rows, out int next)
    {
        next = start;
        if (start + 1 >= lines.Count || !lines[start].Complete || !HasUnescapedPipe(lines[start].Text)) return false;
        if (StartsBlock(lines[start].Text)) return false;
        var header = SplitCells(lines[start].Text).ToArray();
        var delimiters = SplitCells(lines[start + 1].Text);
        if (header.Length == 0 || header.Length != delimiters.Count || header.Length > MaxColumns) return false;
        if (!TryAlignment(delimiters, out var alignment)) return false;

        var count = header.Length;
        var boxedOverhead = 3 * count + 1;
        var boxed = width >= 24 && width - boxedOverhead >= count;

        for (var i = 0; i < count; i++) header[i] = FormatCell(header[i]);
        var rowCells = new List<string[]>();
        string? partial = null;
        var end = start + 2;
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
            rowCells.Add(ParseRow(line.Text, count));
            end++;
        }

        var overhead = boxed ? boxedOverhead : Gap.Length * (count - 1);
        var available = width - overhead;
        if (available < count) return false;

        var widths = ComputeColumnWidths(header, rowCells, available);
        if (boxed)
        {
            var top = Rule('┌', '┬', '┐', widths);
            var sep = Rule('├', '┼', '┤', widths);
            var bottom = Rule('└', '┴', '┘', widths);
            rows.Add(new(top, Ink.ToolBorder));
            EmitWrappedRow(rows, header, widths, alignment, Ink.Heading, boxed: true);
            rows.Add(new(sep, Ink.ToolBorder));
            for (var r = 0; r < rowCells.Count; r++)
            {
                EmitWrappedRow(rows, rowCells[r], widths, alignment, Ink.Plain, boxed: true);
                if (r < rowCells.Count - 1) rows.Add(new(sep, Ink.ToolBorder));
            }
            rows.Add(new(bottom, Ink.ToolBorder));
        }
        else
        {
            EmitWrappedRow(rows, header, widths, alignment, Ink.Heading, boxed: false);
            rows.Add(new(string.Join("─┼─", widths.Select(value => new string('─', value))), Ink.Quiet));
            foreach (var cells in rowCells)
                EmitWrappedRow(rows, cells, widths, alignment, Ink.Plain, boxed: false);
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

    private static string Rule(char left, char join, char right, int[] widths)
    {
        var sb = new StringBuilder();
        sb.Append(left);
        for (var i = 0; i < widths.Length; i++)
        {
            if (i > 0) sb.Append(join);
            sb.Append('─', widths[i] + 2);
        }
        sb.Append(right);
        return sb.ToString();
    }

    private static int[] ComputeColumnWidths(string[] header, List<string[]> data, int available)
    {
        var count = header.Length;
        var natural = new int[count];
        var words = new int[count];
        for (var c = 0; c < count; c++)
        {
            natural[c] = Math.Max(1, MaxLineWidth(header[c]));
            words[c] = Math.Max(1, LongestWord(header[c]));
            foreach (var row in data)
            {
                natural[c] = Math.Max(natural[c], MaxLineWidth(row[c]));
                words[c] = Math.Max(words[c], LongestWord(row[c]));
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

    private static List<string> WrapCell(string text, int colWidth)
    {
        colWidth = Math.Max(1, colWidth);
        var wrapped = new List<string>();
        var slices = new List<TerminalText.Slice>();
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != '\n') continue;
            var segment = text[start..i].Trim();
            start = i + 1;
            if (segment.Length == 0)
            {
                wrapped.Add("");
                continue;
            }
            slices.Clear();
            TerminalText.Wrap(segment, colWidth, 0, slices);
            if (slices.Count == 0) wrapped.Add("");
            else
            {
                foreach (var slice in slices)
                    wrapped.Add(slice.Text);
            }
        }
        while (wrapped.Count > 1 && wrapped[^1].Length == 0) wrapped.RemoveAt(wrapped.Count - 1);
        if (wrapped.Count == 0) wrapped.Add("");
        return wrapped;
    }

    private static void EmitWrappedRow(List<MarkdownLines.Row> rows, string[] cells, int[] widths,
        Alignment[] alignment, Ink cellInk, bool boxed)
    {
        var wrapped = new List<string>[widths.Length];
        var height = 1;
        for (var c = 0; c < widths.Length; c++)
        {
            wrapped[c] = WrapCell(cells[c], widths[c]);
            if (wrapped[c].Count > height) height = wrapped[c].Count;
        }

        var borderInk = boxed ? Ink.ToolBorder : Ink.Quiet;
        for (var lineIdx = 0; lineIdx < height; lineIdx++)
        {
            var spans = new List<StyledSpan>(widths.Length * 3 + 2);
            var raw = new StringBuilder();
            if (boxed)
            {
                spans.Add(new("│ ", borderInk));
                raw.Append("│ ");
            }
            for (var c = 0; c < widths.Length; c++)
            {
                if (c > 0)
                {
                    spans.Add(new(Gap, borderInk));
                    raw.Append(Gap);
                }
                var cellLine = lineIdx < wrapped[c].Count ? wrapped[c][lineIdx] : "";
                var shown = TerminalText.Width(cellLine) > widths[c]
                    ? TerminalText.Clip(cellLine, widths[c])
                    : cellLine;
                var padding = Math.Max(0, widths[c] - TerminalText.Width(shown));
                var leftPad = alignment[c] switch
                {
                    Alignment.Right => padding,
                    Alignment.Center => padding / 2,
                    _ => 0
                };
                var rightPad = padding - leftPad;
                if (leftPad > 0)
                {
                    var pad = new string(' ', leftPad);
                    spans.Add(new(pad, cellInk));
                    raw.Append(pad);
                }
                if (shown.Length > 0)
                {
                    if (MarkdownLinks.Annotate(shown, cellInk) is { } linked)
                    {
                        foreach (var s in linked) spans.Add(s);
                    }
                    else
                    {
                        spans.Add(new(shown, cellInk));
                    }
                    raw.Append(shown);
                }
                if (rightPad > 0)
                {
                    var pad = new string(' ', rightPad);
                    spans.Add(new(pad, cellInk));
                    raw.Append(pad);
                }
            }
            if (boxed)
            {
                spans.Add(new(" │", borderInk));
                raw.Append(" │");
            }
            rows.Add(new(raw.ToString(), cellInk, StyledSpanList.From(spans)));
        }
    }

    private static string[] ParseRow(string line, int count)
    {
        var parsed = SplitCells(line);
        var cells = new string[count];
        for (var i = 0; i < count; i++) cells[i] = i < parsed.Count ? FormatCell(parsed[i]) : "";
        return cells;
    }

    private static string FormatCell(string text)
    {
        var normalized = BrTagRegex().Replace(text, "\n");
        var parts = normalized.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            var clean = TerminalText.Clean(parts[i]).Replace('\n', ' ').Trim();
            parts[i] = FormatInline(clean.Replace("\\|", "|", StringComparison.Ordinal));
        }
        return string.Join('\n', parts);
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

    private static List<string> SplitCells(string line)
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
        return IsRule(value);
    }

    private static bool IsRule(string line)
    {
        var value = line.Trim();
        if (value.Length < 3 || value[0] is not ('-' or '_' or '*')) return false;
        var marker = value[0];
        var count = 0;
        foreach (var ch in value)
        {
            if (ch == marker) count++;
            else if (ch is not (' ' or '\t')) return false;
        }
        return count >= 3;
    }
}
