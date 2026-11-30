using System.Buffers;
using System.Text;

namespace Fufucode.Fui;

internal readonly record struct MarkdownInlineResult(string Text, StyledSpanList? Spans);

/// <summary>
/// Small, model-friendly inline Markdown renderer. It intentionally owns the
/// visible text and its spans together so markers such as ** or ` never leak
/// into the terminal while links retain their exact destination.
/// </summary>
internal static class MarkdownInline
{
    private static readonly SearchValues<char> InlineMarkers = SearchValues.Create("\\`*_~[<&");

    internal static MarkdownInlineResult Format(string source, Ink ink)
    {
        source = TerminalText.Clean(source);
        if (source.Length == 0) return new("", null);
        // Zero-allocation fast path for ordinary prose lines without inline Markdown markers or bare URLs.
        if (source.AsSpan().IndexOfAny(InlineMarkers) < 0 && !MarkdownLinks.MayContainUrl(source))
            return new(source, null);
        var text = new StringBuilder(source.Length);
        var spans = new List<StyledSpan>();
        Parse(source, 0, source.Length, ink, null, text, spans);
        var visible = text.ToString();
        var linkSpans = MarkdownLinks.Annotate(visible, ink);
        if (linkSpans is null)
        {
            if (spans.Count == 0 || (spans.Count == 1 && spans[0].Ink == ink && spans[0].Link is null))
                return new(visible, null);
            return new(visible, StyledSpanList.From(spans));
        }
        if (spans.Count == 0)
            return new(visible, StyledSpanList.From(linkSpans));

        var styles = new Ink[visible.Length];
        var targets = new string?[visible.Length];
        Fill(spans, styles, targets);
        FillLinks(linkSpans, styles, targets);
        return new(visible, StyledSpanList.From(Merge(visible, styles, targets)));
    }

    internal static string Plain(string source, Ink ink = Ink.Plain) => Format(source, ink).Text;

    private static void Parse(string source, int start, int end, Ink ink, string? link,
        StringBuilder output, List<StyledSpan> spans)
    {
        var literal = start;
        void Flush(int until)
        {
            if (until > literal) Add(source[literal..until], ink, link);
            literal = until;
        }
        void Add(string value, Ink style, string? target)
        {
            value = DecodeEntities(value);
            if (value.Length == 0) return;
            if (spans.Count != 0 && spans[^1].Ink == style && spans[^1].Link == target)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + value };
            else spans.Add(new(value, style, target));
            output.Append(value);
        }

        for (var i = start; i < end; i++)
        {
            if (source[i] == '\\' && i + 1 < end && IsMarkdownEscape(source[i + 1]))
            {
                Flush(i);
                Add(source[i + 1].ToString(), ink, link);
                i++;
                literal = i + 1;
                continue;
            }

            if (source[i] == '`')
            {
                var marker = i;
                var size = 1;
                while (i + size < end && source[i + size] == '`') size++;
                var close = FindRun(source, i + size, end, size);
                if (close >= 0)
                {
                    Flush(marker);
                    Add(source[(i + size)..close], Ink.Code, link);
                    literal = close + size;
                    i = literal - 1;
                }
                continue;
            }

            if (TryDelimiter(source, i, end, out var markerText, out var style))
            {
                var contentStart = i + markerText.Length;
                var close = FindDelimiter(source, contentStart, end, markerText);
                if (close >= contentStart && !source.AsSpan(contentStart, close - contentStart).IsWhiteSpace())
                {
                    Flush(i);
                    Parse(source, contentStart, close, style, link, output, spans);
                    literal = close + markerText.Length;
                    i = literal - 1;
                    continue;
                }
            }

            if (source[i] == '[' && TryLink(source, i, end, out var labelEnd, out var linkEnd, out var target))
            {
                Flush(i);
                var safe = TuiHyperlinkPolicy.IsSafeUrl(target) ? target : null;
                Parse(source, i + 1, labelEnd, Ink.Link, safe, output, spans);
                Add(" (" + target.Trim('<', '>') + ")", ink, safe);
                literal = linkEnd + 1;
                i = literal - 1;
                continue;
            }

            if (source[i] == '<')
            {
                if (source.AsSpan(i).StartsWith("<br>", StringComparison.OrdinalIgnoreCase) ||
                    source.AsSpan(i).StartsWith("<br/>", StringComparison.OrdinalIgnoreCase) ||
                    source.AsSpan(i).StartsWith("<br />", StringComparison.OrdinalIgnoreCase))
                {
                    Flush(i);
                    Add("\n", ink, link);
                    literal = i + (source.AsSpan(i).StartsWith("<br />", StringComparison.OrdinalIgnoreCase) ? 6 : 4);
                    i = literal - 1;
                    continue;
                }
                if (TryFormattingTag(source, i, out var tagEnd))
                {
                    Flush(i);
                    literal = tagEnd;
                    i = tagEnd - 1;
                    continue;
                }
            }
        }
        Flush(end);
    }

    private static bool TryDelimiter(string source, int at, int end, out string marker, out Ink ink)
    {
        marker = "";
        ink = Ink.Plain;
        if (at + 1 < end && source.AsSpan(at).StartsWith("**", StringComparison.Ordinal) ||
            at + 1 < end && source.AsSpan(at).StartsWith("__", StringComparison.Ordinal))
        {
            marker = source.Substring(at, 2);
            ink = Ink.MarkdownStrong;
            return true;
        }
        if (at + 1 < end && source.AsSpan(at).StartsWith("~~", StringComparison.Ordinal))
        {
            marker = "~~";
            ink = Ink.MarkdownStrike;
            return true;
        }
        if (source[at] is '*' or '_')
        {
            marker = source[at].ToString();
            ink = Ink.MarkdownEmphasis;
            return true;
        }
        return false;
    }

    private static int FindDelimiter(string source, int start, int end, string marker)
    {
        for (var i = start; i + marker.Length <= end; i++)
        {
            if (source.AsSpan(i).StartsWith(marker, StringComparison.Ordinal) &&
                !IsEscaped(source, i) &&
                (marker.Length > 1 || i > start && !char.IsWhiteSpace(source[i - 1]))) return i;
        }
        return -1;
    }

    private static bool TryLink(string source, int start, int end, out int labelEnd, out int linkEnd, out string target)
    {
        labelEnd = -1;
        linkEnd = -1;
        target = "";
        var close = FindClosing(source, start + 1, end, '[', ']');
        if (close < 0 || close + 1 >= end || source[close + 1] != '(') return false;
        var destinationStart = close + 2;
        while (destinationStart < end && char.IsWhiteSpace(source[destinationStart])) destinationStart++;
        if (destinationStart >= end) return false;
        var depth = 1;
        var destinationEnd = -1;
        for (var i = destinationStart; i < end; i++)
        {
            if (source[i] == '\\') { i++; continue; }
            if (source[i] == '(') depth++;
            else if (source[i] == ')' && --depth == 0) { destinationEnd = i; break; }
        }
        if (destinationEnd < 0 || destinationEnd >= end) return false;
        target = source[destinationStart..destinationEnd].Trim();
        if (target.Length == 0) return false;
        labelEnd = close;
        linkEnd = destinationEnd;
        return true;
    }

    private static int FindClosing(string source, int start, int end, char open, char close)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (source[i] == '\\') { i++; continue; }
            if (source[i] == open) depth++;
            else if (source[i] == close && depth-- == 0) return i;
        }
        return -1;
    }

    private static int FindRun(string source, int start, int end, int size)
    {
        for (var i = start; i + size <= end; i++)
        {
            if (source[i] != '`') continue;
            var run = 1;
            while (i + run < end && source[i + run] == '`') run++;
            if (run == size) return i;
            i += run - 1;
        }
        return -1;
    }

    private static bool TryFormattingTag(string source, int start, out int end)
    {
        end = -1;
        var close = source.IndexOf('>', start + 1);
        if (close < 0) return false;
        var body = source[(start + 1)..close].Trim().TrimStart('/').ToLowerInvariant();
        if (body is "span" or "text" or "p" or "strong" or "b" or "em" or "i" or "code" or "del" or "s")
        {
            end = close + 1;
            return true;
        }
        return false;
    }

    private static bool IsEscaped(string text, int index)
    {
        var count = 0;
        while (index > 0 && text[--index] == '\\') count++;
        return (count & 1) != 0;
    }

    private static bool IsMarkdownEscape(char value) =>
        value is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or
            '#' or '+' or '-' or '.' or '!' or '|' or '>' or '<' or '~';

    private static string DecodeEntities(string text)
    {
        if (!text.Contains('&')) return text;
        return text
            .Replace("&amp;", "&", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&#39;", "'", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal);
    }

    private static void Fill(IReadOnlyList<StyledSpan> spans, Ink[] styles, string?[] targets)
    {
        var offset = 0;
        foreach (var span in spans)
        {
            for (var i = 0; i < span.Text.Length && offset + i < styles.Length; i++)
            {
                styles[offset + i] = span.Ink;
                if (span.Link is not null) targets[offset + i] = span.Link;
            }
            offset += span.Text.Length;
        }
    }

    private static void FillLinks(IReadOnlyList<StyledSpan> spans, Ink[] styles, string?[] targets)
    {
        var offset = 0;
        foreach (var span in spans)
        {
            for (var i = 0; i < span.Text.Length && offset + i < styles.Length; i++)
                if (styles[offset + i] != Ink.Code && span.Link is not null)
                    targets[offset + i] = span.Link;
            offset += span.Text.Length;
        }
    }

    private static List<StyledSpan> Merge(string visible, Ink[] styles, string?[] targets)
    {
        var result = new List<StyledSpan>();
        for (var i = 0; i < visible.Length;)
        {
            var start = i;
            var style = styles[i];
            var target = targets[i];
            while (i < visible.Length && styles[i] == style && targets[i] == target) i++;
            result.Add(new(visible[start..i], style, target));
        }
        return result;
    }

    internal static bool HasMathOutsideCode(string source)
    {
        var code = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '`')
            {
                var size = 1;
                while (i + size < source.Length && source[i + size] == '`') size++;
                if (code == 0) code = size;
                else if (size == code) code = 0;
                i += size - 1;
                continue;
            }
            if (code != 0 || IsEscaped(source, i)) continue;
            if (source[i] == '$' || source.AsSpan(i).StartsWith(@"\(", StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
