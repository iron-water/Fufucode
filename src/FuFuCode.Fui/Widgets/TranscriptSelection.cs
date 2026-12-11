using System.Globalization;
using System.Text;

namespace FuFuCode.Fui;

// Transcript mouse drag & double-click selection highlighting and clean text extraction.
internal static class TranscriptSelectionHelper
{
    internal static (int StartRow, int StartCol, int EndRow, int EndCol) Normalize(FuiTranscriptSelection sel)
    {
        if (sel.AnchorRow < sel.HeadRow || (sel.AnchorRow == sel.HeadRow && sel.AnchorCol <= sel.HeadCol))
            return (sel.AnchorRow, sel.AnchorCol, sel.HeadRow, sel.HeadCol);
        return (sel.HeadRow, sel.HeadCol, sel.AnchorRow, sel.AnchorCol);
    }

    internal static bool IsEmpty(FuiTranscriptSelection sel) =>
        sel.AnchorRow == sel.HeadRow && sel.AnchorCol == sel.HeadCol;

    internal static void ApplyHighlight(ScreenRow[] chatRows, FuiTranscriptSelection? selection,
        int topRow, int bottomRow, int chatColumns)
    {
        if (selection is not { } sel || IsEmpty(sel) || chatColumns <= 0) return;
        var (startRow, startCol, endRow, endCol) = Normalize(sel);
        var fromRow = Math.Max(topRow, startRow);
        var toRow = Math.Min(bottomRow, Math.Min(chatRows.Length - 1, endRow));
        for (var r = fromRow; r <= toRow; r++)
        {
            var colStart = r == startRow ? Math.Clamp(startCol, 0, chatColumns) : 0;
            var colEnd = r == endRow ? Math.Clamp(endCol, 0, chatColumns) : chatColumns;
            if (colEnd <= colStart) continue;
            chatRows[r] = HighlightRowRange(chatRows[r], colStart, colEnd);
        }
    }

    private static ScreenRow HighlightRowRange(ScreenRow row, int startCol, int endCol)
    {
        var sourceSpans = row.Spans is { Count: > 0 } existing &&
                          string.Equals(existing.Text, row.Text, StringComparison.Ordinal)
            ? existing
            : StyledSpanList.From([new StyledSpan(row.Text, row.Ink)]);
        if (sourceSpans is null || sourceSpans.Count == 0) return row;

        var result = new List<StyledSpan>(sourceSpans.Count + 2);
        var col = 0;
        foreach (var span in sourceSpans)
        {
            if (span.Text.Length == 0) continue;
            var spanWidth = TerminalText.Width(span.Text);
            var spanEnd = col + spanWidth;
            if (spanEnd <= startCol || col >= endCol)
            {
                result.Add(span);
                col = spanEnd;
                continue;
            }

            var enumerator = StringInfo.GetTextElementEnumerator(span.Text);
            var seg = new StringBuilder();
            var segSelected = false;
            var hasSeg = false;
            while (enumerator.MoveNext())
            {
                var element = enumerator.GetTextElement();
                var w = Math.Max(0, TerminalText.Width(element));
                var inside = col < endCol && col + Math.Max(1, w) > startCol;
                if (hasSeg && inside != segSelected)
                {
                    result.Add(span with { Text = seg.ToString(), Ink = segSelected ? Ink.Selection : span.Ink });
                    seg.Clear();
                }
                seg.Append(element);
                segSelected = inside;
                hasSeg = true;
                col += w;
            }
            if (hasSeg && seg.Length > 0)
                result.Add(span with { Text = seg.ToString(), Ink = segSelected ? Ink.Selection : span.Ink });
        }
        return row with { Spans = StyledSpanList.From(result) };
    }

    internal static (int StartCol, int EndCol) WordBoundsAt(string rowText, int targetCol)
    {
        if (string.IsNullOrEmpty(rowText)) return (targetCol, targetCol);
        var elements = new List<(string Text, int StartCol, int EndCol, int Kind)>();
        var col = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(rowText);
        while (enumerator.MoveNext())
        {
            var el = enumerator.GetTextElement();
            var w = Math.Max(0, TerminalText.Width(el));
            var kind = ClassifyElement(el);
            elements.Add((el, col, col + Math.Max(1, w), kind));
            col += w;
        }
        if (elements.Count == 0) return (targetCol, targetCol);
        var idx = elements.FindIndex(e => targetCol >= e.StartCol && targetCol < e.EndCol);
        if (idx < 0) idx = elements.Count - 1;
        var baseKind = elements[idx].Kind;
        var left = idx;
        var right = idx;
        while (left > 0 && elements[left - 1].Kind == baseKind) left--;
        while (right + 1 < elements.Count && elements[right + 1].Kind == baseKind) right++;
        return (elements[left].StartCol, elements[right].EndCol);
    }

    internal static string ExtractText(TerminalFrame? frame, FuiTranscriptSelection sel)
    {
        if (frame is null || IsEmpty(sel)) return "";
        var chatOffsetX = frame.Mouse?.ChatOffsetX ?? 0;
        var chatWidth = frame.Mouse?.ChatWidth ?? frame.Width;
        if (chatWidth <= 0) chatWidth = Math.Max(0, frame.Width - chatOffsetX);
        var (startRow, startCol, endRow, endCol) = Normalize(sel);
        var fromRow = Math.Clamp(startRow, 0, Math.Max(0, frame.Rows.Length - 1));
        var toRow = Math.Clamp(endRow, 0, Math.Max(0, frame.Rows.Length - 1));
        var multiLine = toRow > fromRow;
        var lines = new List<string>(toRow - fromRow + 1);
        for (var r = fromRow; r <= toRow; r++)
        {
            var rawRow = frame.Rows[r].Text;
            var rowStart = chatOffsetX + (r == startRow ? Math.Max(0, startCol) : 0);
            var rowEnd = chatOffsetX + (r == endRow ? Math.Min(chatWidth, endCol) : chatWidth);
            if (rowEnd <= rowStart)
            {
                lines.Add("");
                continue;
            }
            var slice = SliceByDisplayColumns(rawRow, rowStart, rowEnd);
            if (multiLine) slice = StripDecorativeRail(slice);
            lines.Add(slice.TrimEnd());
        }
        return string.Join('\n', lines).Trim('\n');
    }

    internal static string SliceByDisplayColumns(string text, int startCol, int endCol)
    {
        if (string.IsNullOrEmpty(text) || endCol <= startCol) return "";
        var sb = new StringBuilder();
        var col = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var el = enumerator.GetTextElement();
            var w = Math.Max(0, TerminalText.Width(el));
            var elEnd = col + Math.Max(1, w);
            if (col >= endCol) break;
            if (elEnd > startCol) sb.Append(el);
            col += w;
        }
        return sb.ToString();
    }

    internal static string Osc52CopySequence(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > 74_000) return ""; // keep below common terminal OSC 52 payload limits
        return "\x1b]52;c;" + Convert.ToBase64String(bytes) + "\x07";
    }

    private static string StripDecorativeRail(string line)
    {
        if (line.Length >= 2 && line[0] is '│' or '▌' or '▎' or '▍' or '┃' && line[1] == ' ')
            return line[2..];
        if (line.Length >= 3 && line[0] == ' ' && line[1] is '│' or '▌' or '▎' && line[2] == ' ')
            return line[3..];
        return line;
    }

    private static int ClassifyElement(string element)
    {
        if (string.IsNullOrWhiteSpace(element)) return 0;
        var ch = element[0];
        if (ch is '│' or '─' or '┌' or '┐' or '└' or '┘' or '├' or '┤' or '┬' or '┴' or '┼'
            or '╭' or '╮' or '╰' or '╯' or '▌' or '▎' or '▍' or '┃' or '━')
            return 1;
        if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '/' or '\\' or ':' or '@')
            return 2;
        if (ch >= 0x4E00 && ch <= 0x9FFF)
            return 3;
        return 4;
    }
}
