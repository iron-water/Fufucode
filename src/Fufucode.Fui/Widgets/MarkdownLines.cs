namespace Fufucode.Fui;

// Terminal Markdown is a bounded presentation layer: it formats tables, link hints and simple block
// prefixes while keeping the original transcript text untouched. Link metadata is separate from text;
// only TerminalSurface may turn validated HTTP(S) spans into OSC 8.
internal sealed class MarkdownLines
{
    internal readonly record struct Fence(char Marker, int Count, string Language = "");
    internal readonly record struct SourceLine(string Text, bool Complete);
    internal readonly record struct Row(string Text, Ink Ink, StyledSpanList? Spans = null);
    private readonly List<Row> _rows = [];
    private readonly List<TerminalText.Slice> _wrapScratch = [];
    private readonly List<SourceLine> _lineScratch = [];
    private readonly List<int> _lineEndScratch = [];
    private string? _rawSource;
    private string _source = "";
    private int _width = -1;
    private int _safePrefixChars;
    private int _safeRowCount;
    private Fence _safeFence;

    internal int Count => _rows.Count;
    internal Row this[int index] => _rows[index];

    internal void Project(string source, int width)
    {
        width = Math.Max(1, width);
        if (ReferenceEquals(source, _rawSource) && width == _width) return;
        var clean = TerminalText.Clean(source);
        if (clean == _source && width == _width)
        {
            _rawSource = source;
            return;
        }

        // Incremental prefix reuse for streaming append at unchanged width:
        // rows emitted strictly before _safePrefixChars are provably immutable under arbitrary appends.
        var incremental = width == _width &&
                          _safePrefixChars > 0 &&
                          clean.Length >= _safePrefixChars &&
                          clean.AsSpan(0, _safePrefixChars).SequenceEqual(_source.AsSpan(0, _safePrefixChars));
        int parseOffset;
        Fence fence;
        if (incremental)
        {
            _rows.RemoveRange(_safeRowCount, _rows.Count - _safeRowCount);
            parseOffset = _safePrefixChars;
            fence = _safeFence;
        }
        else
        {
            _rows.Clear();
            _safePrefixChars = 0;
            _safeRowCount = 0;
            _safeFence = default;
            parseOffset = 0;
            fence = default;
        }

        _rawSource = source;
        _source = clean;
        _width = width;

        _lineScratch.Clear();
        _lineEndScratch.Clear();
        SplitLinesFrom(clean, parseOffset, _lineScratch, _lineEndScratch);
        var lines = _lineScratch;
        for (var i = 0; i < lines.Count;)
        {
            var startI = i;
            var line = lines[i].Text;
            var before = fence;
            var ink = Classify(line, ref fence);
            if (before.Count == 0 && TryMermaidShorthand(lines, i, out var mermaidSource, out var mermaidNext))
            {
                RenderMermaidSource(mermaidSource, width);
                fence = default;
                i = mermaidNext;
            }
            else if (before.Count == 0 && TrySetext(lines, i, out var setext, out var depth))
            {
                var heading = MarkdownInline.Format(setext, Ink.Heading);
                if (heading.Spans is null) AddWrapped(heading.Text, Ink.Heading, width);
                else AddStyledWrapped(heading.Spans, Ink.Heading, width);
                i += 2;
            }
            else if (before.Count == 0 && ink == Ink.CodeFence &&
                SyntaxHighlighter.NormalizeLanguage(fence.Language) == "mermaid" &&
                TryClosingFence(lines, i + 1, fence, out var close))
            {
                RenderMermaid(lines, i, close, fence, width);
                fence = default;
                i = close + 1;
            }
            else if (before.Count == 0 && ink == Ink.Plain && MarkdownTable.TryFormat(lines, i, width, _rows, out var next))
            {
                fence = before;
                i = next;
            }
            else
            {
                RenderLine(line, ink, before, width);
                i++;
            }

            // Advance immutable checkpoint only when lines[0..i-1] cannot be affected by future appends.
            if (i > startI && i < lines.Count && lines[i - 1].Complete)
            {
                var inMermaidFence = fence.Count > 0 &&
                    SyntaxHighlighter.NormalizeLanguage(fence.Language) == "mermaid";
                if (!inMermaidFence && (fence.Count > 0 || i < lines.Count - 1))
                {
                    _safePrefixChars = _lineEndScratch[i - 1];
                    _safeRowCount = _rows.Count;
                    _safeFence = fence;
                }
            }
        }
    }

    internal static List<SourceLine> SplitLines(string source)
    {
        var lines = new List<SourceLine>();
        SplitLinesFrom(source, 0, lines, null);
        return lines;
    }

    internal static void SplitLinesFrom(string source, int startOffset, List<SourceLine> lines, List<int>? lineEnds)
    {
        for (var start = startOffset;;)
        {
            var end = source.IndexOf('\n', start);
            if (end < 0)
            {
                lines.Add(new(source[start..], false));
                lineEnds?.Add(source.Length);
                return;
            }
            lines.Add(new(source[start..end], true));
            start = end + 1;
            lineEnds?.Add(start);
            if (start == source.Length)
            {
                lines.Add(new("", false));
                lineEnds?.Add(source.Length);
                return;
            }
        }
    }

    private void RenderLine(string line, Ink ink, Fence fence, int width)
    {
        if (ink == Ink.Code)
        {
            if (fence.Count != 0 && fence.Language.Length != 0)
                AddStyledWrapped(SyntaxHighlighter.Highlight(line, fence.Language), Ink.Code, width);
            else AddWrapped(line, Ink.Code, width);
            return;
        }
        if (ink == Ink.CodeFence)
        {
            AddWrapped(line, Ink.CodeFence, width);
            return;
        }
        if (IsRule(line))
        {
            _rows.Add(new(new string('─', width), Ink.Quiet));
            return;
        }
        if (ink == Ink.Heading) line = StripHeadingMarker(line);
        if (TryQuote(line, out var quote)) AddQuote(quote, width);
        else if (TryList(line, out var list)) AddInline(list, Ink.Plain, width);
        else AddInline(line, ink, width);
    }

    private void AddQuote(string quote, int width)
    {
        var formatted = MarkdownInline.Format(quote, Ink.Quote);
        IReadOnlyList<StyledSpan> inputSpans = formatted.Spans is { Count: > 0 } existing
            ? existing
            : [new StyledSpan(formatted.Text, Ink.Quote)];
        var spans = HighlightQuoteRails(inputSpans);
        AddStyledWrapped(spans, Ink.Quote, width);
    }

    internal static IReadOnlyList<StyledSpan> HighlightQuoteRails(IReadOnlyList<StyledSpan> spans)
    {
        if (spans.Count == 0) return spans;
        var result = new List<StyledSpan>(spans.Count + 2);
        var inLeadingRails = true;
        foreach (var span in spans)
        {
            if (!inLeadingRails)
            {
                result.Add(span);
                continue;
            }
            var text = span.Text;
            var pos = 0;
            while (pos < text.Length && (text[pos] == ' ' || text[pos] == '│')) pos++;
            if (pos > 0)
            {
                result.Add(new StyledSpan(text[..pos], Ink.QuoteBar));
                if (pos < text.Length)
                {
                    result.Add(span with { Text = text[pos..] });
                    inLeadingRails = false;
                }
            }
            else
            {
                result.Add(span);
                inLeadingRails = false;
            }
        }
        return result;
    }

    private void AddWrapped(string text, Ink ink, int width)
    {
        _wrapScratch.Clear();
        TerminalText.Wrap(text, width, 0, _wrapScratch);
        for (var i = 0; i < _wrapScratch.Count; i++) _rows.Add(new(_wrapScratch[i].Text, ink));
    }

    private void AddInline(string text, Ink ink, int width)
    {
        var formatted = MarkdownInline.Format(text, ink);
        if (formatted.Spans is null) AddWrapped(formatted.Text, ink, width);
        else AddStyledWrapped(formatted.Spans, ink, width);
    }

    private void AddStyledWrapped(IReadOnlyList<StyledSpan> spans, Ink baseInk, int width)
    {
        foreach (var row in StyledText.Wrap(spans, width))
            _rows.Add(new(row.Text, baseInk, row.Spans));
    }

    internal static bool TryQuote(string line, out string quote)
    {
        quote = "";
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        if (indent >= line.Length || line[indent] != '>') return false;
        var result = new System.Text.StringBuilder(line.Length + 2).Append(line, 0, indent);
        var pos = indent;
        while (pos < line.Length)
        {
            var spaces = 0;
            while (pos + spaces < line.Length && spaces < 3 && line[pos + spaces] == ' ') spaces++;
            if (pos + spaces >= line.Length || line[pos + spaces] != '>')
            {
                pos += spaces;
                break;
            }
            pos += spaces + 1;
            result.Append("│ ");
            if (pos < line.Length && line[pos] == ' ') pos++;
        }
        result.Append(line, pos, line.Length - pos);
        quote = result.ToString();
        return true;
    }

    internal static bool TryList(string line, out string list)
    {
        list = "";
        var indent = 0;
        while (indent < line.Length && line[indent] == ' ') indent++;
        if (indent >= 4 || indent >= line.Length) return false;
        var marker = line[indent];
        if (marker is '-' or '+' or '*' && indent + 1 < line.Length && line[indent + 1] == ' ')
        {
            var taskBody = line[(indent + 2)..];
            if (taskBody.Length >= 3 && taskBody[0] == '[' && taskBody[2] == ']' &&
                taskBody[1] is ' ' or 'x' or 'X')
                taskBody = (taskBody[1] is 'x' or 'X' ? "☑ " : "☐ ") + taskBody[3..].TrimStart();
            list = line[..indent] + "• " + taskBody;
            return true;
        }
        var digits = indent;
        while (digits < line.Length && digits - indent < 9 && char.IsAsciiDigit(line[digits])) digits++;
        if (digits == indent || digits + 1 >= line.Length || line[digits] is not ('.' or ')') ||
            line[digits + 1] != ' ') return false;
        var body = line[(digits + 1)..].TrimStart(' ');
        list = line[..indent] + line[indent..digits] + ". " + body;
        return true;
    }

    internal static bool IsRule(string line)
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

    internal static bool TrySetext(IReadOnlyList<SourceLine> lines, int start, out string text, out int depth)
    {
        text = "";
        depth = 0;
        if (start + 1 >= lines.Count || !lines[start].Complete || string.IsNullOrWhiteSpace(lines[start].Text)) return false;
        var first = lines[start].Text.TrimStart();
        if (first[0] is '>' or '#' or '|' || first.StartsWith("```", StringComparison.Ordinal) ||
            first.StartsWith("~~~", StringComparison.Ordinal) ||
            first.Length > 1 && first[0] is ('-' or '+' or '*') && first[1] == ' ') return false;
        var underline = lines[start + 1].Text.Trim();
        if (underline.Length < 3 || underline[0] is not ('=' or '-')) return false;
        var mark = underline[0];
        for (var k = 1; k < underline.Length; k++)
            if (underline[k] != mark) return false;
        text = lines[start].Text.Trim();
        depth = underline[0] == '=' ? 1 : 2;
        return true;
    }

    private static string StripHeadingMarker(string line)
    {
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        var depth = indent;
        while (depth < line.Length && depth - indent < 6 && line[depth] == '#') depth++;
        return depth > indent ? line[..indent] + line[depth..].TrimStart() : line;
    }

    internal static Ink Classify(ReadOnlySpan<char> line, ref Fence fence)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        var body = line[indent..];
        if (indent <= 3 && !body.IsEmpty && body[0] is '`' or '~')
        {
            var ch = body[0];
            var size = 1;
            while (size < body.Length && body[size] == ch) size++;
            if (fence.Count == 0 && size >= 3 && (ch != '`' || !body[size..].Contains('`')))
            {
                var info = body[size..].Trim();
                var split = info.IndexOfAny(' ', '\t');
                var language = (split < 0 ? info : info[..split]).ToString().Trim('{', '}');
                fence = new(ch, size, language);
                return Ink.CodeFence;
            }
            if (fence.Marker == ch && size >= fence.Count && body[size..].Trim().IsEmpty)
            { fence = default; return Ink.CodeFence; }
        }
        if (fence.Count > 0 || indent >= 4) return Ink.Code;
        if (body.Length > 0 && body[0] == '#')
        {
            var depth = 1;
            while (depth < body.Length && depth <= 6 && body[depth] == '#') depth++;
            if (depth <= 6 && (depth == body.Length || body[depth] == ' ')) return Ink.Heading;
        }
        return Ink.Plain;
    }

    internal static bool TryClosingFence(IReadOnlyList<SourceLine> lines, int start, Fence fence, out int close)
    {
        close = -1;
        for (var i = start; i < lines.Count; i++)
        {
            var body = lines[i].Text.TrimStart();
            var size = 0;
            while (size < body.Length && body[size] == fence.Marker) size++;
            if (size >= fence.Count && body[size..].Trim().Length == 0)
            {
                close = i;
                return true;
            }
        }
        return false;
    }

    private void RenderMermaid(IReadOnlyList<SourceLine> lines, int open, int close, Fence fence, int width)
    {
        var source = string.Join('\n', lines.Skip(open + 1).Take(close - open - 1).Select(line => line.Text));
        RenderMermaidSource(source, width, lines[open].Text, lines[close].Text);
    }

    private void RenderMermaidSource(string source, int width, string? openFence = null, string? closeFence = null)
    {
        if (MermaidDiagram.TryRender(source, width, out var diagram, out var reason))
        {
            foreach (var line in diagram)
            {
                var trimmed = line.TrimStart();
                var ink = trimmed.StartsWith("flowchart", StringComparison.Ordinal) ||
                    trimmed.StartsWith("graph", StringComparison.Ordinal) ? Ink.Heading : Ink.Assistant;
                _rows.Add(new(TerminalText.Clip(line, width), ink));
            }
            return;
        }

        _rows.Add(new(TerminalText.Clip("此 Mermaid 子集不支持 · " + reason, width), Ink.Error));
        if (openFence is not null) AddWrapped(openFence, Ink.CodeFence, width);
        foreach (var line in source.Split('\n')) AddWrapped(line, Ink.Code, width);
        if (closeFence is not null) AddWrapped(closeFence, Ink.CodeFence, width);
    }

    internal static bool TryMermaidShorthand(IReadOnlyList<SourceLine> lines, int start,
        out string source, out int next)
    {
        source = "";
        next = start;
        var text = lines[start].Text.Trim();
        if (!text.Equals("mermaid:", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("mermaid:", StringComparison.OrdinalIgnoreCase)) return false;
        var first = text[8..].Trim();
        var body = new List<string>();
        if (first.Length != 0) body.Add(first);
        var i = start + 1;
        for (; i < lines.Count && !string.IsNullOrWhiteSpace(lines[i].Text); i++)
            body.Add(lines[i].Text);
        if (body.Count == 0) return false;
        source = string.Join('\n', body);
        next = i;
        return true;
    }
}
