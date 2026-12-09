using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Fufucode.Fui;

// Terminal Markdown is a bounded presentation layer: it formats tables, link hints, alerts,
// headings, code metadata, definition lists, footnotes, TOC, alignment, semantic HTML subset,
// and YAML front-matter while keeping the original transcript text untouched. Link metadata is
// separate from text; only TerminalSurface may turn validated HTTP(S) spans into OSC 8.
internal sealed partial class MarkdownLines
{
    internal readonly record struct Fence(
        char Marker,
        int Count,
        string Language = "",
        string Title = "",
        string HighlightSpec = "",
        string RawInfo = "");

    internal readonly record struct SourceLine(string Text, bool Complete);
    internal readonly record struct Row(string Text, Ink Ink, StyledSpanList? Spans = null);

    internal enum AlertKind { None, Note, Tip, Important, Warning, Caution }
    private enum ParagraphAlign { None, Left, Center, Right, Justify }

    private sealed record HeadingEntry(int Depth, string Text, string? NumberPrefix);

    private sealed class DocumentScan
    {
        internal MarkdownDocumentContext? Context { get; init; }
        internal HashSet<int>? SuppressedLines { get; init; }
        internal List<HeadingEntry>? Headings { get; init; }
        internal List<(int Number, string Body)>? FootnoteEntries { get; init; }
    }

    private const int MaxRuleWidth = 80;
    private const int MaxDetailsRecursionDepth = 3;
    private const int MaxNestedListIndent = 24;

    private readonly int _recursionDepth;

    internal MarkdownLines() : this(0) { }

    private MarkdownLines(int recursionDepth) => _recursionDepth = recursionDepth;

    [GeneratedRegex(@"^ {0,3}\[([^\^\]]+)\]:\s*(\S+)(?:\s+(?:""[^""]*""|'[^']*'|\([^)]*\)))?\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex RefLinkDefRegex();

    [GeneratedRegex(@"^ {0,3}\*\[([^\]]+)\]:\s*(.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex AbbrDefRegex();

    [GeneratedRegex(@"^ {0,3}\[\^([^\s\]]+)\]:\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex FootnoteDefRegex();

    [GeneratedRegex(@"\[\^([^\s\]]+)\](?!:)", RegexOptions.CultureInvariant)]
    private static partial Regex FootnoteRefRegex();

    [GeneratedRegex(@"<li\b[^>]*>([\s\S]*?)</li>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlLiRegex();

    [GeneratedRegex(@"<summary\b[^>]*>([\s\S]*?)</summary>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlSummaryRegex();

    [GeneratedRegex(@"\bstart\s*=\s*[""']?(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlOlStartRegex();

    [GeneratedRegex(@"^<hr\s*/?>$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlHrRegex();

    [GeneratedRegex(@"\b(?:https?|ftp)://[^\s<>""'`\x00-\x1f\x7f]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeUrlRegex();

    private readonly List<Row> _rows = [];
    private readonly List<TerminalText.Slice> _wrapScratch = [];
    private readonly List<SourceLine> _lineScratch = [];
    private readonly List<int> _lineEndScratch = [];
    private string? _rawSource;
    private string _source = "";
    private int _width = -1;
    private MarkdownRenderOptions _options = MarkdownRenderOptions.Default;
    private int _safePrefixChars;
    private int _safeRowCount;
    private Fence _safeFence;
    private int _safeFenceLine;
    private AlertKind _safeAlert;
    private bool _safeInList;

    internal int Count => _rows.Count;
    internal Row this[int index] => _rows[index];

    internal void Project(string source, int width) =>
        Project(source, width, MarkdownRenderOptions.Default);

    internal void Project(string source, int width, MarkdownRenderOptions? options)
    {
        var opts = options ?? MarkdownRenderOptions.Default;
        width = Math.Max(1, width);
        if (ReferenceEquals(source, _rawSource) && width == _width && opts == _options) return;
        var clean = TerminalText.Clean(source);
        if (clean == _source && width == _width && opts == _options)
        {
            _rawSource = source;
            return;
        }

        var hasDocWide = HasDocumentWideFeatures(clean, opts);
        // Incremental prefix reuse for streaming append at unchanged width/options when no
        // document-wide constructs (front-matter, reference defs, abbreviations, footnotes, TOC,
        // numbered headings, or multi-line HTML blocks) are present.
        var incremental = !hasDocWide &&
                          width == _width &&
                          opts == _options &&
                          _safePrefixChars > 0 &&
                          clean.Length >= _safePrefixChars &&
                          clean.AsSpan(0, _safePrefixChars).SequenceEqual(_source.AsSpan(0, _safePrefixChars));

        int parseOffset;
        Fence fence;
        int fenceLine;
        AlertKind activeAlert;
        bool inList;
        if (incremental)
        {
            _rows.RemoveRange(_safeRowCount, _rows.Count - _safeRowCount);
            parseOffset = _safePrefixChars;
            fence = _safeFence;
            fenceLine = _safeFenceLine;
            activeAlert = _safeAlert;
            inList = _safeInList;
        }
        else
        {
            _rows.Clear();
            _safePrefixChars = 0;
            _safeRowCount = 0;
            _safeFence = default;
            _safeFenceLine = 0;
            _safeAlert = AlertKind.None;
            _safeInList = false;
            parseOffset = 0;
            fence = default;
            fenceLine = 0;
            activeAlert = AlertKind.None;
            inList = false;
        }

        _rawSource = source;
        _source = clean;
        _width = width;
        _options = opts;

        _lineScratch.Clear();
        _lineEndScratch.Clear();
        SplitLinesFrom(clean, parseOffset, _lineScratch, _lineEndScratch);
        var lines = _lineScratch;

        var scan = hasDocWide ? ScanDocument(lines, opts) : null;
        var docContext = scan?.Context ?? (opts == MarkdownRenderOptions.Default
            ? null
            : new MarkdownDocumentContext { Options = opts });
        var headingCounters = opts.NumberedHeadings ? new int[6] : null;
        var orderedCounters = new Dictionary<int, int>();

        for (var i = 0; i < lines.Count;)
        {
            var startI = i;
            if (scan?.SuppressedLines is { } suppressed && suppressed.Contains(i))
            {
                i++;
                continue;
            }

            var line = lines[i].Text;
            var before = fence;

            // B12: YAML Front-Matter at document start.
            if (parseOffset == 0 && i == 0 && before.Count == 0 &&
                TryFrontMatter(lines, out var fmEnd))
            {
                activeAlert = AlertKind.None;
                inList = false;
                orderedCounters.Clear();
                RenderFrontMatter(lines, 1, fmEnd - 1, width);
                i = fmEnd + 1;
                continue;
            }

            var ink = Classify(line, ref fence);

            // Reset blockquote alert when leaving a quote run.
            if (before.Count != 0 || ink != Ink.Plain || !IsQuoteLine(line))
                activeAlert = AlertKind.None;

            if (before.Count == 0 && TryMermaidShorthand(lines, i, out var mermaidSource, out var mermaidNext))
            {
                inList = false;
                orderedCounters.Clear();
                RenderMermaidSource(mermaidSource, width);
                fence = default;
                fenceLine = 0;
                i = mermaidNext;
            }
            else if (before.Count == 0 && ink == Ink.Plain &&
                     line.Trim().Equals("[TOC]", StringComparison.OrdinalIgnoreCase))
            {
                inList = false;
                orderedCounters.Clear();
                RenderToc(scan?.Headings, width);
                i++;
            }
            else if (before.Count == 0 && TrySetext(lines, i, out var setext, out var depth))
            {
                inList = false;
                orderedCounters.Clear();
                RenderHeading(setext, depth, headingCounters, docContext, width);
                i += 2;
            }
            else if (before.Count == 0 && ink == Ink.CodeFence &&
                     SyntaxHighlighter.NormalizeLanguage(fence.Language) == "mermaid" &&
                     TryClosingFence(lines, i + 1, fence, out var close))
            {
                inList = false;
                orderedCounters.Clear();
                RenderMermaid(lines, i, close, fence, width);
                fence = default;
                fenceLine = 0;
                i = close + 1;
            }
            else if (before.Count == 0 && ink == Ink.Plain &&
                     TryHtmlBlock(lines, i, out var htmlNext, docContext, width))
            {
                inList = false;
                orderedCounters.Clear();
                i = htmlNext;
            }
            else if (before.Count == 0 && ink == Ink.Plain &&
                     MarkdownTable.TryFormat(lines, i, width, _rows, out var next, docContext))
            {
                inList = false;
                orderedCounters.Clear();
                fence = before;
                i = next;
            }
            else if (before.Count == 0 && ink == Ink.Plain &&
                     TryDefinitionList(lines, i, scan?.SuppressedLines, docContext, width, out var defNext))
            {
                inList = false;
                orderedCounters.Clear();
                i = defNext;
            }
            else
            {
                if (ink == Ink.CodeFence)
                {
                    inList = false;
                    orderedCounters.Clear();
                    fenceLine = 0;
                    RenderFenceLine(line, before, fence, width);
                }
                else if (before.Count == 0 &&
                         TryParseListItem(line, out var listItem, maxIndent: inList ? MaxNestedListIndent : 3))
                {
                    inList = true;
                    RenderListItem(listItem, orderedCounters, docContext, width);
                }
                else if (ink == Ink.Code)
                {
                    inList = false;
                    orderedCounters.Clear();
                    if (before.Count > 0) fenceLine++;
                    RenderCodeLine(line, before, fenceLine, opts, width);
                }
                else if (TryRule(line, out var ruleChar))
                {
                    inList = false;
                    orderedCounters.Clear();
                    _rows.Add(new(new string(ruleChar, Math.Max(1, Math.Min(width, MaxRuleWidth))), Ink.Quiet));
                }
                else if (ink == Ink.Heading && TryHeading(line, out var hDepth, out var hContent))
                {
                    inList = false;
                    orderedCounters.Clear();
                    RenderHeading(hContent, hDepth, headingCounters, docContext, width);
                }
                else if (TryQuoteParts(line, out var quoteIndent, out var quoteDepth, out var quoteBody))
                {
                    inList = false;
                    orderedCounters.Clear();
                    RenderQuoteLine(quoteIndent, quoteDepth, quoteBody, ref activeAlert, docContext, width);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        orderedCounters.Clear();
                        if (!(inList && line.StartsWith("  ", StringComparison.Ordinal)))
                            inList = false;
                    }
                    if (TryParagraphAlignment(line, out var align, out var alignedBody))
                        RenderAlignedParagraph(alignedBody, align, docContext, width);
                    else
                        AddInline(line, ink, docContext, width);
                }
                i++;
            }

            // Advance immutable checkpoint only when lines[0..i-1] cannot be affected by future appends.
            if (!hasDocWide && orderedCounters.Count == 0 &&
                i > startI && i < lines.Count && lines[i - 1].Complete)
            {
                var inMermaidFence = fence.Count > 0 &&
                    SyntaxHighlighter.NormalizeLanguage(fence.Language) == "mermaid";
                if (!inMermaidFence && (fence.Count > 0 || i < lines.Count - 1))
                {
                    _safePrefixChars = _lineEndScratch[i - 1];
                    _safeRowCount = _rows.Count;
                    _safeFence = fence;
                    _safeFenceLine = fenceLine;
                    _safeAlert = activeAlert;
                    _safeInList = inList;
                }
            }
        }

        // B8: Footnotes block rendered at document bottom under a divider.
        if (scan?.FootnoteEntries is { Count: > 0 } footnotes)
            RenderFootnotes(footnotes, docContext, width);
    }

    private static bool HasDocumentWideFeatures(string clean, MarkdownRenderOptions options)
    {
        if (options.NumberedHeadings) return true;
        if (clean.StartsWith("---\n", StringComparison.Ordinal)) return true;
        if (clean.Contains("]:", StringComparison.Ordinal)) return true;
        if (clean.Contains("[toc]", StringComparison.OrdinalIgnoreCase)) return true;
        if (clean.Contains("<details", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("<ul", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("<ol", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("<blockquote", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("<center", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static DocumentScan ScanDocument(IReadOnlyList<SourceLine> lines, MarkdownRenderOptions options)
    {
        Dictionary<string, string>? linkDefs = null;
        Dictionary<string, string>? abbrs = null;
        Dictionary<string, string>? fnRawDefs = null;
        List<string>? fnDefOrder = null;
        HashSet<int>? suppressed = null;
        List<HeadingEntry>? headings = null;
        var headingCounters = options.NumberedHeadings ? new int[6] : null;
        var refOrder = new List<string>();
        var refSeen = new HashSet<string>(StringComparer.Ordinal);

        var startLine = 0;
        if (TryFrontMatter(lines, out var fmEnd)) startLine = fmEnd + 1;

        var fence = default(Fence);
        var scanInList = false;
        for (var i = startLine; i < lines.Count; i++)
        {
            var text = lines[i].Text;
            var before = fence;
            var ink = Classify(text, ref fence);
            if (before.Count != 0 || ink == Ink.CodeFence)
            {
                scanInList = false;
                continue;
            }
            if (TryParseListItem(text, out _, maxIndent: scanInList ? MaxNestedListIndent : 3))
            {
                scanInList = true;
            }
            else if (ink == Ink.Code)
            {
                scanInList = false;
                continue;
            }
            else if (!string.IsNullOrWhiteSpace(text) && !(scanInList && text.StartsWith("  ", StringComparison.Ordinal)))
            {
                scanInList = false;
            }

            var abbrMatch = AbbrDefRegex().Match(text);
            if (abbrMatch.Success)
            {
                abbrs ??= new(StringComparer.Ordinal);
                suppressed ??= [];
                abbrs[abbrMatch.Groups[1].Value.Trim()] = abbrMatch.Groups[2].Value.Trim();
                suppressed.Add(i);
                continue;
            }

            var fnMatch = FootnoteDefRegex().Match(text);
            if (fnMatch.Success)
            {
                fnRawDefs ??= new(StringComparer.Ordinal);
                fnDefOrder ??= [];
                suppressed ??= [];
                var id = fnMatch.Groups[1].Value;
                var body = new StringBuilder(fnMatch.Groups[2].Value.Trim());
                suppressed.Add(i);
                while (i + 1 < lines.Count && (lines[i + 1].Text.StartsWith("  ", StringComparison.Ordinal) ||
                    lines[i + 1].Text.StartsWith('\t')))
                {
                    i++;
                    suppressed.Add(i);
                    var cont = lines[i].Text.Trim();
                    if (cont.Length > 0)
                    {
                        if (body.Length > 0) body.Append(' ');
                        body.Append(cont);
                    }
                }
                if (!fnRawDefs.ContainsKey(id)) fnDefOrder.Add(id);
                fnRawDefs[id] = body.ToString();
                continue;
            }

            var refMatch = RefLinkDefRegex().Match(text);
            if (refMatch.Success)
            {
                var key = MarkdownInline.NormalizeRefKey(refMatch.Groups[1].Value);
                var url = refMatch.Groups[2].Value.Trim().Trim('<', '>');
                if (key.Length > 0 && url.Length > 0)
                {
                    linkDefs ??= new(StringComparer.Ordinal);
                    suppressed ??= [];
                    linkDefs.TryAdd(key, url);
                    suppressed.Add(i);
                    continue;
                }
            }

            // Collect headings for [TOC]
            if (ink == Ink.Heading && TryHeading(text, out var hDepth, out var hText))
            {
                headings ??= [];
                var num = headingCounters is not null ? NextHeadingNumber(headingCounters, hDepth, hText) : null;
                headings.Add(new(hDepth, hText, num));
            }
            else if (TrySetext(lines, i, out var sText, out var sDepth))
            {
                headings ??= [];
                var num = headingCounters is not null ? NextHeadingNumber(headingCounters, sDepth, sText) : null;
                headings.Add(new(sDepth, sText, num));
                i++; // skip underline
                continue;
            }

            // Track footnote reference order in prose
            if (text.Contains("[^", StringComparison.Ordinal))
            {
                foreach (Match m in FootnoteRefRegex().Matches(text))
                {
                    var id = m.Groups[1].Value;
                    if (refSeen.Add(id)) refOrder.Add(id);
                }
            }
        }

        Dictionary<string, int>? fnNumbers = null;
        List<(int Number, string Body)>? fnEntries = null;
        if (fnRawDefs is { Count: > 0 } && fnDefOrder is not null)
        {
            fnNumbers = new(StringComparer.Ordinal);
            fnEntries = [];
            var nextNum = 1;
            foreach (var id in refOrder)
            {
                if (fnRawDefs.TryGetValue(id, out var body) && fnNumbers.TryAdd(id, nextNum))
                {
                    fnEntries.Add((nextNum, body));
                    nextNum++;
                }
            }
            foreach (var id in fnDefOrder)
            {
                if (fnRawDefs.TryGetValue(id, out var body) && fnNumbers.TryAdd(id, nextNum))
                {
                    fnEntries.Add((nextNum, body));
                    nextNum++;
                }
            }
        }

        if (suppressed is { Count: > 0 })
            SuppressAdjacentBlankLines(lines, suppressed);

        var context = new MarkdownDocumentContext
        {
            Options = options,
            LinkDefinitions = linkDefs,
            Abbreviations = abbrs,
            Footnotes = fnNumbers,
            ExpandedAbbreviations = abbrs is { Count: > 0 } ? new HashSet<string>(StringComparer.Ordinal) : null
        };

        return new DocumentScan
        {
            Context = context,
            SuppressedLines = suppressed,
            Headings = headings,
            FootnoteEntries = fnEntries
        };
    }

    private static void SuppressAdjacentBlankLines(IReadOnlyList<SourceLine> lines, HashSet<int> suppressed)
    {
        // Collapse blank lines that exist solely to separate hidden definition blocks ([id]:, *[abbr]:, [^id]:).
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (suppressed.Contains(i) || !string.IsNullOrWhiteSpace(lines[i].Text)) continue;
                var prevSuppressed = i > 0 && suppressed.Contains(i - 1);
                var nextSuppressed = i + 1 < lines.Count && suppressed.Contains(i + 1);
                if (!prevSuppressed && !nextSuppressed) continue;

                // Trailing blank line leading into a hidden definition block at end-of-document.
                var restHidden = true;
                for (var j = i + 1; j < lines.Count; j++)
                {
                    if (!suppressed.Contains(j) && !string.IsNullOrWhiteSpace(lines[j].Text))
                    {
                        restHidden = false;
                        break;
                    }
                }
                if (restHidden)
                {
                    suppressed.Add(i);
                    changed = true;
                    continue;
                }

                // Duplicate blank line directly after a hidden block when another blank line precedes it.
                if (prevSuppressed)
                {
                    var k = i - 1;
                    while (k >= 0 && suppressed.Contains(k)) k--;
                    if (k < 0 || string.IsNullOrWhiteSpace(lines[k].Text))
                    {
                        suppressed.Add(i);
                        changed = true;
                    }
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

    // --- B12: YAML Front-Matter ---

    internal static bool TryFrontMatter(IReadOnlyList<SourceLine> lines, out int closeIndex)
    {
        closeIndex = -1;
        if (lines.Count < 3 || !lines[0].Complete || lines[0].Text.Trim() != "---") return false;
        var hasKeyValue = false;
        var limit = Math.Min(lines.Count, 80);
        for (var i = 1; i < limit; i++)
        {
            var trimmed = lines[i].Text.Trim();
            if (trimmed is "---" or "...")
            {
                if (!hasKeyValue) return false;
                closeIndex = i;
                return true;
            }
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || lines[i].Text.StartsWith("  ", StringComparison.Ordinal))
            {
                if (!hasKeyValue) return false;
                continue;
            }
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) return false;
            var key = trimmed.AsSpan(0, colon);
            if (!IsYamlKey(key)) return false;
            hasKeyValue = true;
        }
        return false;
    }

    private static bool IsYamlKey(ReadOnlySpan<char> key)
    {
        if (key.IsEmpty || !(char.IsAsciiLetter(key[0]) || key[0] == '_')) return false;
        for (var i = 1; i < key.Length; i++)
            if (!(char.IsAsciiLetterOrDigit(key[i]) || key[i] is '_' or '-' or '.')) return false;
        return true;
    }

    private void RenderFrontMatter(IReadOnlyList<SourceLine> lines, int first, int last, int width)
    {
        var boxWidth = Math.Min(width, 72);
        var title = " Metadata ";
        if (boxWidth >= 16)
        {
            var rightDashes = Math.Max(1, boxWidth - 4 - TerminalText.Width(title));
            var top = "╭─" + title + new string('─', rightDashes) + "╮";
            _rows.Add(new(TerminalText.Clip(top, width), Ink.ToolBorder,
                StyledSpanList.From([
                    new StyledSpan("╭─", Ink.ToolBorder),
                    new StyledSpan(title, Ink.PanelTitle),
                    new StyledSpan(new string('─', rightDashes) + "╮", Ink.ToolBorder)
                ])));
        }
        else
        {
            _rows.Add(new(TerminalText.Clip("─ Metadata ─", width), Ink.ToolBorder));
        }

        var rail = new StyledSpan[] { new("│ ", Ink.ToolBorder) };
        for (var i = first; i <= last; i++)
        {
            var raw = lines[i].Text;
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;
            var colon = trimmed.IndexOf(':');
            IReadOnlyList<StyledSpan> spans;
            if (colon > 0 && IsYamlKey(trimmed.AsSpan(0, colon)) && !raw.StartsWith("  ", StringComparison.Ordinal))
            {
                var key = trimmed[..colon];
                var val = trimmed[(colon + 1)..].Trim();
                spans = val.Length > 0
                    ? [new StyledSpan(key + ": ", Ink.SyntaxProperty), new StyledSpan(val, Ink.Assistant)]
                    : [new StyledSpan(key + ":", Ink.SyntaxProperty)];
            }
            else
            {
                spans = [new StyledSpan(raw.TrimEnd(), Ink.Quiet)];
            }
            foreach (var row in StyledText.WrapWithPrefix(spans, width, rail, rail))
                _rows.Add(new(row.Text, Ink.Assistant, row.Spans));
        }

        if (boxWidth >= 16)
        {
            var bottom = "╰" + new string('─', Math.Max(1, boxWidth - 2)) + "╯";
            _rows.Add(new(TerminalText.Clip(bottom, width), Ink.ToolBorder));
        }
    }

    // --- B1: Heading Hierarchy (H1..H6) + Optional Auto Numbering ---

    internal static Ink HeadingInk(int depth) => depth switch
    {
        1 => Ink.Heading1,
        2 => Ink.Heading2,
        3 => Ink.Heading3,
        4 => Ink.Heading4,
        5 => Ink.Heading5,
        _ => Ink.Heading6
    };

    internal static bool TryHeading(string line, out int depth, out string content)
    {
        depth = 0;
        content = "";
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        if (indent >= line.Length || line[indent] != '#') return false;
        var pos = indent;
        while (pos < line.Length && pos - indent < 6 && line[pos] == '#') pos++;
        var count = pos - indent;
        if (count == 0 || (pos < line.Length && line[pos] != ' ' && line[pos] != '\t')) return false;
        var raw = line[pos..].Trim();
        // Strip optional CommonMark closing `#` sequence preceded by whitespace.
        var end = raw.Length;
        while (end > 0 && raw[end - 1] == '#') end--;
        if (end < raw.Length && (end == 0 || char.IsWhiteSpace(raw[end - 1])))
            raw = raw[..end].TrimEnd();
        depth = count;
        content = raw;
        return true;
    }

    internal static IReadOnlyList<StyledSpan> FormatHeadingSpans(string content, int depth,
        string? numberPrefix = null, MarkdownDocumentContext? context = null)
    {
        var ink = HeadingInk(depth);
        var full = string.IsNullOrEmpty(numberPrefix) ? content : numberPrefix + content;
        var formatted = MarkdownInline.Format(full, ink, context);
        if (formatted.Spans is { Count: > 0 } spans) return spans;
        return [new StyledSpan(formatted.Text, ink)];
    }

    private void RenderHeading(string content, int depth, int[]? counters,
        MarkdownDocumentContext? context, int width)
    {
        var numPrefix = counters is not null ? NextHeadingNumber(counters, depth, content) : null;
        var spans = FormatHeadingSpans(content, depth, numPrefix, context);
        // Keep Row.Ink == Ink.Heading for backward compatibility while Span.Ink carries Heading1..Heading6.
        AddStyledWrapped(spans, Ink.Heading, width);
    }

    internal static string? NextHeadingNumber(int[] counters, int depth, string content)
    {
        var idx = Math.Clamp(depth, 1, 6) - 1;
        counters[idx]++;
        for (var k = idx + 1; k < counters.Length; k++) counters[k] = 0;
        if (HasExplicitHeadingNumber(content)) return null;
        var firstNonZero = 0;
        while (firstNonZero < idx && counters[firstNonZero] == 0) firstNonZero++;
        var sb = new StringBuilder();
        for (var k = firstNonZero; k <= idx; k++)
        {
            if (sb.Length > 0) sb.Append('.');
            sb.Append(counters[k]);
        }
        if (firstNonZero == idx) sb.Append('.');
        sb.Append(' ');
        return sb.ToString();
    }

    internal static bool HasExplicitHeadingNumber(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        var s = content.AsSpan().TrimStart();
        // Strip leading inline emphasis wrappers (e.g. **1. Title**, *1. Title*)
        while (s.Length >= 2 && ((s[0] == '*' && s[1] == '*') || (s[0] == '_' && s[1] == '_') || (s[0] == '~' && s[1] == '~')))
            s = s[2..].TrimStart();
        while (s.Length >= 1 && s[0] is '*' or '_')
            s = s[1..].TrimStart();
        if (s.IsEmpty) return false;

        // Parenthesized Arabic or Chinese numerals: (1), （1）, (一), （一）
        if (s[0] is '(' or '（')
        {
            var close = s[0] == '(' ? ')' : '）';
            var i = 1;
            if (i < s.Length && s[i] is >= '0' and <= '9')
            {
                var start = i;
                while (i < s.Length && s[i] is >= '0' and <= '9') i++;
                if (i - start <= 3 && i < s.Length && s[i] == close) return true;
            }
            else if (i < s.Length && IsChineseNumeral(s[i]))
            {
                var start = i;
                while (i < s.Length && IsChineseNumeral(s[i])) i++;
                if (i - start <= 3 && i < s.Length && s[i] == close) return true;
            }
        }

        // Chinese ordinal prefix: 第1章, 第一节, 第 2 步, 第3部分, ...
        if (s[0] == '第')
        {
            var i = 1;
            while (i < s.Length && s[i] == ' ') i++;
            var numStart = i;
            if (i < s.Length && s[i] is >= '0' and <= '9')
                while (i < s.Length && s[i] is >= '0' and <= '9') i++;
            else if (i < s.Length && IsChineseNumeral(s[i]))
                while (i < s.Length && IsChineseNumeral(s[i])) i++;
            if (i > numStart && i - numStart <= 4)
            {
                while (i < s.Length && s[i] == ' ') i++;
                if (i < s.Length && s[i] is '章' or '节' or '步' or '点' or '项' or '条' or '篇' or '讲' or '问' or '类' or '组' or '级' or '轮' or '阶' or '部')
                    return true;
            }
        }

        // Chinese numeral + punctuation: 一、 二. 三：
        if (IsChineseNumeral(s[0]))
        {
            var i = 0;
            while (i < s.Length && IsChineseNumeral(s[i])) i++;
            if (i <= 4 && i < s.Length && s[i] is '、' or '.' or '．' or '）' or ')' or '：')
                return true;
        }

        // Arabic numeric prefix: 1. Title, 1.2 Title, 1.2.3 Title, 1、标题, 1) Title, 1）标题
        if (s[0] is >= '0' and <= '9')
        {
            var i = 0;
            while (i < s.Length && s[i] is >= '0' and <= '9') i++;
            var firstLen = i;
            if (firstLen <= 2 && i < s.Length)
            {
                // Multi-level numbering like 1.2 or 1.2.3
                var segments = 1;
                while (i + 1 < s.Length && s[i] == '.' && s[i + 1] is >= '0' and <= '9')
                {
                    i++;
                    var segStart = i;
                    while (i < s.Length && s[i] is >= '0' and <= '9') i++;
                    if (i - segStart > 3) { segments = 0; break; }
                    segments++;
                }
                if (segments >= 2)
                {
                    if (i == s.Length || s[i] is ' ' or '\t' or '.' or '．' or '、' or ')' or '）' or ':' or '：' or '-' or '—' || s[i] > 127)
                        return true;
                }
                else if (segments == 1 && i < s.Length)
                {
                    if (s[i] is '.' or '．' or '、' or ')' or '）')
                    {
                        var next = i + 1;
                        if (next == s.Length || s[next] is ' ' or '\t' || s[next] > 127 || s[next] is '*' or '_' or '`' or '[' or '★' or '☆')
                            return true;
                    }
                }
            }
        }

        // Roman numeral prefix: I. II. III. IV. V. ... XII.
        if (s[0] is 'I' or 'V' or 'X')
        {
            var i = 0;
            while (i < s.Length && s[i] is 'I' or 'V' or 'X') i++;
            if (i <= 4 && i < s.Length && s[i] is '.' or '、')
            {
                var next = i + 1;
                if (next == s.Length || s[next] is ' ' or '\t' || s[next] > 127)
                    return true;
            }
        }

        return false;
    }

    private static bool IsChineseNumeral(char c) =>
        c is '一' or '二' or '三' or '四' or '五' or '六' or '七' or '八' or '九' or '十' or '百' or '零' or '〇';

    // --- B9: [TOC] ---

    private void RenderToc(List<HeadingEntry>? headings, int width)
    {
        if (headings is not { Count: > 0 })
        {
            _rows.Add(new(TerminalText.Clip("• (TOC)", width), Ink.Quiet));
            return;
        }
        var minDepth = int.MaxValue;
        foreach (var h in headings)
            if (h.Depth < minDepth) minDepth = h.Depth;
        foreach (var h in headings)
        {
            var indent = new string(' ', (h.Depth - minDepth) * 2);
            var marker = !string.IsNullOrEmpty(h.NumberPrefix) ? h.NumberPrefix : "• ";
            var firstPrefix = new StyledSpan[] { new(indent + marker, Ink.Quiet) };
            var contPrefix = new StyledSpan[] { new(new string(' ', TerminalText.Width(indent + marker)), Ink.Quiet) };
            var label = MarkdownInline.Plain(h.Text);
            var body = new StyledSpan[] { new(label, h.Depth == minDepth ? Ink.Heading3 : Ink.Link) };
            foreach (var row in StyledText.WrapWithPrefix(body, width, firstPrefix, contPrefix))
                _rows.Add(new(row.Text, Ink.Plain, row.Spans));
        }
    }

    // --- B4: Blockquotes & GitHub/Obsidian Alerts ---

    internal static bool TryParseAlertHeader(string quoteBody, out AlertKind kind, out string title)
    {
        kind = AlertKind.None;
        title = "";
        var trimmed = quoteBody.Trim();
        if (!trimmed.StartsWith("[!", StringComparison.Ordinal)) return false;
        var close = trimmed.IndexOf(']');
        if (close <= 2) return false;
        var tag = trimmed[2..close].Trim();
        kind = tag.ToUpperInvariant() switch
        {
            "NOTE" => AlertKind.Note,
            "TIP" => AlertKind.Tip,
            "IMPORTANT" => AlertKind.Important,
            "WARNING" => AlertKind.Warning,
            "CAUTION" => AlertKind.Caution,
            _ => AlertKind.None
        };
        if (kind == AlertKind.None) return false;
        var customTitle = trimmed[(close + 1)..].Trim();
        title = customTitle.Length > 0 ? customTitle : tag.ToUpperInvariant();
        return true;
    }

    internal static Ink AlertInk(AlertKind kind) => kind switch
    {
        AlertKind.Note => Ink.AlertNote,
        AlertKind.Tip => Ink.AlertTip,
        AlertKind.Important => Ink.AlertImportant,
        AlertKind.Warning => Ink.AlertWarning,
        AlertKind.Caution => Ink.AlertCaution,
        _ => Ink.QuoteBar
    };

    private static string AlertIcon(AlertKind kind) => kind switch
    {
        AlertKind.Note => "ⓘ",
        AlertKind.Tip => "💡",
        AlertKind.Important => "❗",
        AlertKind.Warning => "⚠",
        AlertKind.Caution => "⛔",
        _ => "│"
    };

    private void RenderQuoteLine(string indent, int depth, string body, ref AlertKind activeAlert,
        MarkdownDocumentContext? context, int width)
    {
        if (depth == 1 && TryParseAlertHeader(body, out var alertKind, out var alertTitle))
        {
            activeAlert = alertKind;
            var aInk = AlertInk(alertKind);
            var rail = new StyledSpan[] { new(indent + "┃ ", aInk) };
            var header = new StyledSpan[] { new(AlertIcon(alertKind) + " " + alertTitle, aInk) };
            foreach (var row in StyledText.WrapWithPrefix(header, width, rail, rail))
                _rows.Add(new(row.Text, aInk, row.Spans));
            return;
        }

        if (activeAlert != AlertKind.None && depth == 1)
        {
            var aInk = AlertInk(activeAlert);
            var rail = new StyledSpan[] { new(indent + "┃ ", aInk) };
            var contentSpans = MarkdownInline.FormatSpans(body, Ink.Quote, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(contentSpans, width, rail, rail))
                _rows.Add(new(row.Text, Ink.Quote, row.Spans));
            return;
        }

        var railBuilder = new StringBuilder(indent.Length + depth * 2);
        railBuilder.Append(indent);
        for (var d = 0; d < depth; d++) railBuilder.Append("│ ");
        var railSpan = new StyledSpan[] { new(railBuilder.ToString(), Ink.QuoteBar) };
        var bodySpans = MarkdownInline.FormatSpans(body, Ink.Quote, context, stripHardBreaks: true);
        foreach (var row in StyledText.WrapWithPrefix(bodySpans, width, railSpan, railSpan))
            _rows.Add(new(row.Text, Ink.Quote, row.Spans));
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

    private static bool IsQuoteLine(string line)
    {
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        return indent < line.Length && line[indent] == '>';
    }

    private static bool TryQuoteParts(string line, out string indentText, out int depth, out string body)
    {
        indentText = "";
        depth = 0;
        body = "";
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        if (indent >= line.Length || line[indent] != '>') return false;
        indentText = line[..indent];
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
            depth++;
            if (pos < line.Length && line[pos] == ' ') pos++;
        }
        body = line[pos..];
        return depth > 0;
    }

    internal static bool TryQuote(string line, out string quote)
    {
        quote = "";
        if (!TryQuoteParts(line, out var indent, out var depth, out var body)) return false;
        var result = new StringBuilder(line.Length + 2).Append(indent);
        for (var d = 0; d < depth; d++) result.Append("│ ");
        result.Append(body);
        quote = result.ToString();
        return true;
    }

    // --- B3: Hanging Indent Lists + Auto-Increment Ordered Lists + Task Checkboxes ---

    private readonly record struct ListItemInfo(
        int Indent,
        bool Ordered,
        int ExplicitNumber,
        string? TaskGlyph,
        string Body);

    private static bool TryParseListItem(string line, out ListItemInfo item, int maxIndent = 3)
    {
        item = default;
        var indent = 0;
        while (indent < line.Length && line[indent] == ' ') indent++;
        if (indent > maxIndent || indent >= line.Length) return false;
        var marker = line[indent];
        if (marker is '-' or '+' or '*' && indent + 1 < line.Length && line[indent + 1] == ' ')
        {
            var body = line[(indent + 2)..];
            string? task = null;
            if (body.Length >= 3 && body[0] == '[' && body[2] == ']' && body[1] is ' ' or 'x' or 'X')
            {
                task = body[1] is 'x' or 'X' ? "☑ " : "☐ ";
                body = body[3..].TrimStart();
            }
            item = new(indent, Ordered: false, ExplicitNumber: 0, task, body);
            return true;
        }
        var digits = indent;
        while (digits < line.Length && digits - indent < 9 && char.IsAsciiDigit(line[digits])) digits++;
        if (digits == indent || digits + 1 >= line.Length || line[digits] is not ('.' or ')') ||
            line[digits + 1] != ' ') return false;
        if (!int.TryParse(line.AsSpan(indent, digits - indent), NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            num = 1;
        var orderedBody = line[(digits + 1)..].TrimStart(' ');
        string? orderedTask = null;
        if (orderedBody.Length >= 3 && orderedBody[0] == '[' && orderedBody[2] == ']' && orderedBody[1] is ' ' or 'x' or 'X')
        {
            orderedTask = orderedBody[1] is 'x' or 'X' ? "☑ " : "☐ ";
            orderedBody = orderedBody[3..].TrimStart();
        }
        item = new(indent, Ordered: true, ExplicitNumber: num, orderedTask, orderedBody);
        return true;
    }

    private void RenderListItem(ListItemInfo item, Dictionary<int, int> orderedCounters,
        MarkdownDocumentContext? context, int width)
    {
        // Clear any nested ordered list counters deeper than current indent.
        if (orderedCounters.Count > 0)
        {
            List<int>? deeper = null;
            foreach (var key in orderedCounters.Keys)
                if (key > item.Indent) (deeper ??= []).Add(key);
            if (deeper is not null)
                foreach (var k in deeper) orderedCounters.Remove(k);
        }

        string lead;
        if (item.Ordered)
        {
            if (orderedCounters.TryGetValue(item.Indent, out var next))
            {
                orderedCounters[item.Indent] = next + 1;
                lead = new string(' ', item.Indent) + next.ToString(CultureInfo.InvariantCulture) + ". " + (item.TaskGlyph ?? "");
            }
            else
            {
                orderedCounters[item.Indent] = item.ExplicitNumber + 1;
                lead = new string(' ', item.Indent) + item.ExplicitNumber.ToString(CultureInfo.InvariantCulture) + ". " + (item.TaskGlyph ?? "");
            }
        }
        else
        {
            orderedCounters.Remove(item.Indent);
            lead = new string(' ', item.Indent) + "• " + (item.TaskGlyph ?? "");
        }

        var formatted = MarkdownInline.Format(item.Body, Ink.Plain, context);
        var leadWidth = TerminalText.Width(lead);
        var hang = new string(' ', leadWidth);

        if (formatted.Spans is null)
        {
            if (leadWidth >= width || !formatted.Text.Contains('\n') && leadWidth + TerminalText.Width(formatted.Text) <= width)
            {
                AddWrapped(lead + formatted.Text, Ink.Plain, width);
                return;
            }
            var plainSpans = new StyledSpan[] { new(formatted.Text, Ink.Plain) };
            foreach (var row in StyledText.WrapWithPrefix(plainSpans, width,
                [new StyledSpan(lead, Ink.Plain)], [new StyledSpan(hang, Ink.Plain)]))
            {
                _rows.Add(new(row.Text, Ink.Plain));
            }
            return;
        }

        foreach (var row in StyledText.WrapWithPrefix(formatted.Spans, width,
            [new StyledSpan(lead, Ink.Plain)], [new StyledSpan(hang, Ink.Plain)]))
        {
            _rows.Add(new(row.Text, Ink.Plain, row.Spans));
        }
    }

    internal static bool TryList(string line, out string list)
    {
        list = "";
        if (!TryParseListItem(line, out var item)) return false;
        var indent = new string(' ', item.Indent);
        list = item.Ordered
            ? indent + item.ExplicitNumber.ToString(CultureInfo.InvariantCulture) + ". " + (item.TaskGlyph ?? "") + item.Body
            : indent + "• " + (item.TaskGlyph ?? "") + item.Body;
        return true;
    }

    // --- B6: Code Block Metadata, Line Numbers, Line Highlights, & Bare URLs ---

    internal static bool TryParseCodeFenceMetadata(ReadOnlySpan<char> info,
        out string language, out string title, out string highlightSpec)
    {
        language = "";
        title = "";
        highlightSpec = "";
        var trimmed = info.Trim();
        if (trimmed.IsEmpty) return false;

        // Extract {highlight} spec if present (e.g. {1,3-5})
        var braceOpen = trimmed.IndexOf('{');
        if (braceOpen >= 0)
        {
            var braceClose = trimmed[braceOpen..].IndexOf('}');
            if (braceClose > 1)
            {
                var candidate = trimmed.Slice(braceOpen + 1, braceClose - 1).Trim();
                if (LooksLikeLineRangeSpec(candidate))
                    highlightSpec = candidate.ToString();
            }
        }

        // Extract title="..." / title='...' / title=value
        var rest = trimmed.ToString();
        var titleIdx = rest.IndexOf("title=", StringComparison.OrdinalIgnoreCase);
        if (titleIdx >= 0 && (titleIdx == 0 || char.IsWhiteSpace(rest[titleIdx - 1])))
        {
            var valStart = titleIdx + 6;
            if (valStart < rest.Length)
            {
                if (rest[valStart] is '"' or '\'')
                {
                    var q = rest[valStart];
                    var valEnd = rest.IndexOf(q, valStart + 1);
                    title = valEnd > valStart ? rest[(valStart + 1)..valEnd] : rest[(valStart + 1)..];
                }
                else
                {
                    var valEnd = valStart;
                    while (valEnd < rest.Length && !char.IsWhiteSpace(rest[valEnd]) && rest[valEnd] != '{') valEnd++;
                    title = rest[valStart..valEnd];
                }
            }
        }

        // First token before whitespace or '{' is the language (unless it starts with title= or {)
        if (titleIdx != 0 && braceOpen != 0)
        {
            var langEnd = trimmed.IndexOfAny(' ', '\t', '{');
            var rawLang = (langEnd < 0 ? trimmed : trimmed[..langEnd]).ToString().Trim('{', '}');
            var eq = rawLang.IndexOf('=');
            if (eq > 0) rawLang = rawLang[..eq];
            var colon = rawLang.IndexOf(':');
            if (colon > 0 && title.Length == 0 && colon + 1 < rawLang.Length)
            {
                language = rawLang[..colon];
                title = rawLang[(colon + 1)..];
            }
            else
            {
                language = rawLang;
            }
        }
        return language.Length > 0 || title.Length > 0 || highlightSpec.Length > 0;
    }

    private static bool LooksLikeLineRangeSpec(ReadOnlySpan<char> spec)
    {
        if (spec.IsEmpty) return false;
        var hasDigit = false;
        foreach (var ch in spec)
        {
            if (char.IsAsciiDigit(ch)) hasDigit = true;
            else if (ch is not (',' or '-' or ' ')) return false;
        }
        return hasDigit;
    }

    internal static HashSet<int>? ParseLineHighlightSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var inner = spec.Trim().Trim('{', '}');
        if (inner.Length == 0) return null;
        HashSet<int>? set = null;
        foreach (var part in inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-');
            if (dash > 0)
            {
                if (int.TryParse(part.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var from) &&
                    int.TryParse(part.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var to) &&
                    from > 0 && to >= from && to - from <= 500)
                {
                    set ??= [];
                    for (var n = from; n <= to; n++) set.Add(n);
                }
            }
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var single) && single > 0)
            {
                set ??= [];
                set.Add(single);
            }
        }
        return set;
    }

    private static bool IsLineHighlighted(string highlightSpec, int lineNumber)
    {
        if (string.IsNullOrEmpty(highlightSpec) || lineNumber <= 0) return false;
        var set = ParseLineHighlightSpec(highlightSpec);
        return set is not null && set.Contains(lineNumber);
    }

    private void RenderFenceLine(string line, Fence before, Fence after, int width)
    {
        if (before.Count == 0 && after.Count > 0 && after.Title.Length > 0)
        {
            var badge = after.Language.Length > 0
                ? $" {after.Title} ({after.Language}) "
                : $" {after.Title} ";
            var barWidth = Math.Min(width, Math.Max(TerminalText.Width(badge) + 4, Math.Min(width, 60)));
            var badgeWidth = TerminalText.Width(badge);
            if (badgeWidth + 4 <= width)
            {
                var rightCount = Math.Max(1, barWidth - 2 - badgeWidth);
                var right = new string('─', rightCount);
                var spans = StyledSpanList.From([
                    new StyledSpan("──", Ink.CodeFence),
                    new StyledSpan(badge, Ink.ToolTitle),
                    new StyledSpan(right, Ink.CodeFence)
                ]);
                _rows.Add(new(spans.Text, Ink.CodeFence, spans));
                return;
            }
            _rows.Add(new(TerminalText.Clip(badge.Trim(), width), Ink.CodeFence));
            return;
        }
        AddWrapped(line, Ink.CodeFence, width);
    }

    private void RenderCodeLine(string line, Fence fence, int lineNumber, MarkdownRenderOptions options, int width)
    {
        IReadOnlyList<StyledSpan> codeSpans = fence.Count != 0 && fence.Language.Length != 0
            ? SyntaxHighlighter.Highlight(line, fence.Language)
            : line.Length > 0 ? [new StyledSpan(line, Ink.Code)] : [];

        var hasCodeUrl = false;
        if (fence.Count > 0 && codeSpans.Count > 0 && MarkdownLinks.MayContainUrl(line))
        {
            var linked = AttachCodeUrls(codeSpans);
            if (!ReferenceEquals(linked, codeSpans))
            {
                codeSpans = linked;
                hasCodeUrl = true;
            }
        }

        var highlighted = fence.Count > 0 && IsLineHighlighted(fence.HighlightSpec, lineNumber);

        if (highlighted)
        {
            var marker = new StyledSpan[] { new("▎ ", Ink.CodeHighlight) };
            foreach (var row in StyledText.WrapWithPrefix(codeSpans, width, marker, marker))
                _rows.Add(new(row.Text, Ink.Code, row.Spans));
            return;
        }

        if ((fence.Count != 0 && fence.Language.Length != 0) || hasCodeUrl)
            AddStyledWrapped(codeSpans, Ink.Code, width);
        else
            AddWrapped(line, Ink.Code, width);
    }

    // Attaches OSC 8 Link targets to bare URLs inside fenced code blocks without disturbing syntax colors.
    internal static IReadOnlyList<StyledSpan> AttachCodeUrls(IReadOnlyList<StyledSpan> spans)
    {
        if (spans.Count == 0) return spans;
        var full = new StringBuilder();
        foreach (var s in spans) full.Append(s.Text);
        var text = full.ToString();
        var matches = CodeUrlRegex().Matches(text);
        if (matches.Count == 0) return spans;

        var urls = new string?[text.Length];
        var any = false;
        foreach (Match match in matches)
        {
            var url = TrimCodeUrl(text.AsSpan(match.Index, match.Length));
            if (url.Length == 0 || !TuiHyperlinkPolicy.IsSafeUrl(url)) continue;
            for (var k = 0; k < url.Length; k++) urls[match.Index + k] = url;
            any = true;
        }
        if (!any) return spans;

        var result = new List<StyledSpan>(spans.Count + 4);
        var offset = 0;
        foreach (var span in spans)
        {
            var len = span.Text.Length;
            var i = 0;
            while (i < len)
            {
                var start = i;
                var link = span.Link ?? urls[offset + i];
                while (i < len && (span.Link ?? urls[offset + i]) == link) i++;
                result.Add(span with { Text = span.Text[start..i], Link = link });
            }
            offset += len;
        }
        return result;
    }

    private static string TrimCodeUrl(ReadOnlySpan<char> candidate)
    {
        var end = candidate.Length;
        while (end > 0 && candidate[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"')
            end--;
        while (end > 0)
        {
            var last = candidate[end - 1];
            char opener = last switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
            if (opener == '\0') break;
            var slice = candidate[..end];
            if (slice.Count(opener) >= slice.Count(last)) break;
            end--;
        }
        return candidate[..end].ToString();
    }

    // --- B7: Definition Lists ---

    private static bool IsDefinitionLine(string line, out string body)
    {
        body = "";
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        if (indent + 1 >= line.Length || line[indent] != ':') return false;
        if (line[indent + 1] is not (' ' or '\t')) return false;
        body = line[(indent + 1)..].TrimStart();
        return body.Length > 0;
    }

    private bool TryDefinitionList(IReadOnlyList<SourceLine> lines, int start, HashSet<int>? suppressed,
        MarkdownDocumentContext? context, int width, out int next)
    {
        next = start;
        if (start + 1 >= lines.Count || !lines[start].Complete) return false;
        var term = lines[start].Text;
        if (string.IsNullOrWhiteSpace(term)) return false;
        if (IsQuoteLine(term) || IsRule(term) || TryHeading(term, out _, out _) ||
            TryParseListItem(term, out _) || IsDefinitionLine(term, out _))
            return false;
        if (suppressed is not null && suppressed.Contains(start + 1)) return false;
        if (!IsDefinitionLine(lines[start + 1].Text, out _)) return false;

        var termSpans = MarkdownInline.FormatSpans(term.Trim(), Ink.MarkdownStrong, context, stripHardBreaks: true);
        AddStyledWrapped(termSpans, Ink.MarkdownStrong, width);

        var i = start + 1;
        var firstPrefix = new StyledSpan[] { new("  ▸ ", Ink.Quiet) };
        var contPrefix = new StyledSpan[] { new("    ", Ink.Plain) };
        while (i < lines.Count && (suppressed is null || !suppressed.Contains(i)) &&
               IsDefinitionLine(lines[i].Text, out var defBody))
        {
            var defSpans = MarkdownInline.FormatSpans(defBody, Ink.Plain, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(defSpans, width, firstPrefix, contPrefix))
                _rows.Add(new(row.Text, Ink.Plain, row.Spans));
            i++;
        }
        next = i;
        return true;
    }

    // --- B8: Footnotes Block ---

    private void RenderFootnotes(List<(int Number, string Body)> entries, MarkdownDocumentContext? context, int width)
    {
        _rows.Add(new(new string('─', Math.Max(1, Math.Min(width, 24))), Ink.Quiet));
        foreach (var (number, body) in entries)
        {
            var badge = "[" + MarkdownInline.ToSuperscriptDigits(number) + "] ";
            var firstPrefix = new StyledSpan[] { new(badge, Ink.MarkdownScript) };
            var contPrefix = new StyledSpan[] { new(new string(' ', TerminalText.Width(badge)), Ink.Plain) };
            var bodySpans = MarkdownInline.FormatSpans(body, Ink.Quiet, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(bodySpans, width, firstPrefix, contPrefix))
                _rows.Add(new(row.Text, Ink.Quiet, row.Spans));
        }
    }

    // --- B10: Paragraph Alignment Syntax (->center<-, :>left<-, ->right<:, :>justify<:) ---

    private static bool TryParagraphAlignment(string line, out ParagraphAlign align, out string body)
    {
        align = ParagraphAlign.None;
        body = "";
        var trimmed = line.Trim();
        if (trimmed.Length < 5) return false;
        if (trimmed.StartsWith("->", StringComparison.Ordinal) && trimmed.EndsWith("<-", StringComparison.Ordinal))
        {
            align = ParagraphAlign.Center;
            body = trimmed[2..^2].Trim();
            return body.Length > 0;
        }
        if (trimmed.StartsWith(":>", StringComparison.Ordinal) && trimmed.EndsWith("<-", StringComparison.Ordinal))
        {
            align = ParagraphAlign.Left;
            body = trimmed[2..^2].Trim();
            return body.Length > 0;
        }
        if (trimmed.StartsWith("->", StringComparison.Ordinal) && trimmed.EndsWith("<:", StringComparison.Ordinal))
        {
            align = ParagraphAlign.Right;
            body = trimmed[2..^2].Trim();
            return body.Length > 0;
        }
        if (trimmed.StartsWith(":>", StringComparison.Ordinal) && trimmed.EndsWith("<:", StringComparison.Ordinal))
        {
            align = ParagraphAlign.Justify;
            body = trimmed[2..^2].Trim();
            return body.Length > 0;
        }
        return false;
    }

    private void RenderAlignedParagraph(string body, ParagraphAlign align, MarkdownDocumentContext? context, int width)
    {
        var spans = MarkdownInline.FormatSpans(body, Ink.Plain, context, stripHardBreaks: true);
        var wrapped = StyledText.Wrap(spans, width);
        for (var idx = 0; idx < wrapped.Count; idx++)
        {
            var row = wrapped[idx];
            var lineWidth = TerminalText.Width(row.Text);
            if (align == ParagraphAlign.Center && lineWidth < width)
            {
                var pad = new string(' ', (width - lineWidth) / 2);
                _rows.Add(PrependPadding(row, pad));
            }
            else if (align == ParagraphAlign.Right && lineWidth < width)
            {
                var pad = new string(' ', width - lineWidth);
                _rows.Add(PrependPadding(row, pad));
            }
            else if (align == ParagraphAlign.Justify && lineWidth < width)
            {
                _rows.Add(JustifyRow(row, width));
            }
            else
            {
                _rows.Add(new(row.Text, Ink.Plain, row.Spans));
            }
        }
    }

    private static Row PrependPadding(StyledLine line, string pad)
    {
        if (pad.Length == 0) return new(line.Text, Ink.Plain, line.Spans);
        var spans = new List<StyledSpan>(line.Spans.Count + 1) { new(pad, Ink.Plain) };
        spans.AddRange(line.Spans);
        return new(pad + line.Text, Ink.Plain, StyledSpanList.From(spans));
    }

    private static Row JustifyRow(StyledLine line, int width)
    {
        var currentWidth = TerminalText.Width(line.Text);
        var extra = width - currentWidth;
        if (extra <= 0) return new(line.Text, Ink.Plain, line.Spans);

        // Count single internal space gaps across the spans.
        var gaps = new List<(int SpanIndex, int CharIndex)>();
        for (var s = 0; s < line.Spans.Count; s++)
        {
            var t = line.Spans[s].Text;
            for (var c = 0; c < t.Length; c++)
            {
                if (t[c] == ' ' && (s > 0 || c > 0) && (s < line.Spans.Count - 1 || c < t.Length - 1))
                    gaps.Add((s, c));
            }
        }
        if (gaps.Count == 0) return new(line.Text, Ink.Plain, line.Spans);

        var perGap = extra / gaps.Count;
        var remainder = extra % gaps.Count;
        var extrasByPos = new Dictionary<(int, int), int>(gaps.Count);
        for (var g = 0; g < gaps.Count; g++)
            extrasByPos[gaps[g]] = perGap + (g < remainder ? 1 : 0);

        var newSpans = new List<StyledSpan>(line.Spans.Count);
        var full = new StringBuilder(line.Text.Length + extra);
        for (var s = 0; s < line.Spans.Count; s++)
        {
            var span = line.Spans[s];
            var sb = new StringBuilder(span.Text.Length + 4);
            for (var c = 0; c < span.Text.Length; c++)
            {
                sb.Append(span.Text[c]);
                if (extrasByPos.TryGetValue((s, c), out var add) && add > 0)
                    sb.Append(' ', add);
            }
            var updated = sb.ToString();
            newSpans.Add(span with { Text = updated });
            full.Append(updated);
        }
        return new(full.ToString(), Ink.Plain, StyledSpanList.From(newSpans));
    }

    // --- B11: Semantic HTML Block Subset ---

    private bool TryHtmlBlock(IReadOnlyList<SourceLine> lines, int start, out int next,
        MarkdownDocumentContext? context, int width)
    {
        next = start;
        var trimmed = lines[start].Text.Trim();
        if (trimmed.Length < 4 || trimmed[0] != '<') return false;

        if (TryExtractHtmlTagBlock(lines, start, "center", out var centerBody, out var centerNext))
        {
            foreach (var part in centerBody.Split('\n'))
            {
                var lineText = part.Trim();
                if (lineText.Length == 0) _rows.Add(new("", Ink.Plain));
                else RenderAlignedParagraph(lineText, ParagraphAlign.Center, context, width);
            }
            next = centerNext;
            return true;
        }

        if (TryExtractHtmlTagBlock(lines, start, "blockquote", out var quoteBody, out var quoteNext))
        {
            var alert = AlertKind.None;
            foreach (var part in quoteBody.Split('\n'))
                RenderQuoteLine("", 1, part.Trim(), ref alert, context, width);
            next = quoteNext;
            return true;
        }

        if (TryExtractHtmlTagBlock(lines, start, "details", out var detailsBody, out var detailsNext))
        {
            var (summary, innerBody) = ParseDetailsContent(detailsBody);

            var headerPrefix = new StyledSpan[] { new("▾ ", Ink.Heading3) };
            var headerCont = new StyledSpan[] { new("  ", Ink.Plain) };
            var summarySpans = MarkdownInline.FormatSpans(summary, Ink.ToolTitle, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(summarySpans, width, headerPrefix, headerCont))
                _rows.Add(new(row.Text, Ink.ToolTitle, row.Spans));

            if (innerBody.Length > 0)
            {
                if (_recursionDepth < MaxDetailsRecursionDepth)
                {
                    var innerWidth = Math.Max(8, width - 2);
                    var nested = new MarkdownLines(_recursionDepth + 1);
                    nested.Project(innerBody, innerWidth, context?.Options);
                    for (var r = 0; r < nested.Count; r++)
                        _rows.Add(PrefixRow(nested[r], "  ", Ink.Plain));
                }
                else
                {
                    var bodyRail = new StyledSpan[] { new("  ", Ink.Plain) };
                    foreach (var bodyLine in innerBody.Split('\n'))
                    {
                        var cleanLine = bodyLine.Trim();
                        if (cleanLine.Length == 0) continue;
                        var bodySpans = MarkdownInline.FormatSpans(cleanLine, Ink.Plain, context, stripHardBreaks: true);
                        foreach (var row in StyledText.WrapWithPrefix(bodySpans, width, bodyRail, bodyRail))
                            _rows.Add(new(row.Text, Ink.Plain, row.Spans));
                    }
                }
            }
            next = detailsNext;
            return true;
        }

        if (TryExtractHtmlTagBlock(lines, start, "ul", out var ulBody, out var ulNext))
        {
            RenderHtmlList(ulBody, ordered: false, startNum: 1, context, width);
            next = ulNext;
            return true;
        }

        if (TryExtractHtmlTagBlock(lines, start, "ol", out var olBody, out var olNext, out var olOpenAttrs))
        {
            var startNum = 1;
            var startMatch = HtmlOlStartRegex().Match(olOpenAttrs);
            if (startMatch.Success && int.TryParse(startMatch.Groups[1].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var parsed))
                startNum = parsed;
            RenderHtmlList(olBody, ordered: true, startNum, context, width);
            next = olNext;
            return true;
        }

        return false;
    }

    private void RenderHtmlList(string body, bool ordered, int startNum, MarkdownDocumentContext? context, int width)
    {
        var matches = HtmlLiRegex().Matches(body);
        var idx = startNum;
        foreach (Match match in matches)
        {
            var content = match.Groups[1].Value.Trim();
            var lead = ordered ? $"{idx++}. " : "• ";
            var hang = new string(' ', TerminalText.Width(lead));
            var spans = MarkdownInline.FormatSpans(content, Ink.Plain, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(spans, width,
                [new StyledSpan(lead, Ink.Plain)], [new StyledSpan(hang, Ink.Plain)]))
            {
                _rows.Add(new(row.Text, Ink.Plain, row.Spans));
            }
        }
    }

    internal static (string Summary, string InnerBody) ParseDetailsContent(string detailsBody)
    {
        var summary = "Details";
        string rawInner;
        var summaryMatch = HtmlSummaryRegex().Match(detailsBody);
        if (summaryMatch.Success)
        {
            summary = summaryMatch.Groups[1].Value.Trim();
            if (summary.Length == 0) summary = "Details";
            rawInner = detailsBody[..summaryMatch.Index] + detailsBody[(summaryMatch.Index + summaryMatch.Length)..];
        }
        else
        {
            rawInner = detailsBody;
        }

        var rawLines = rawInner.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var firstNonBlank = 0;
        while (firstNonBlank < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[firstNonBlank])) firstNonBlank++;
        var lastNonBlank = rawLines.Length - 1;
        while (lastNonBlank >= firstNonBlank && string.IsNullOrWhiteSpace(rawLines[lastNonBlank])) lastNonBlank--;
        if (firstNonBlank > lastNonBlank) return (summary, "");

        var minIndent = int.MaxValue;
        for (var i = firstNonBlank; i <= lastNonBlank; i++)
        {
            if (string.IsNullOrWhiteSpace(rawLines[i])) continue;
            var spaces = 0;
            while (spaces < rawLines[i].Length && rawLines[i][spaces] == ' ') spaces++;
            if (spaces < minIndent) minIndent = spaces;
        }
        var strip = minIndent is > 0 and <= 3 ? minIndent : 0;

        var sb = new StringBuilder();
        for (var i = firstNonBlank; i <= lastNonBlank; i++)
        {
            if (i > firstNonBlank) sb.Append('\n');
            var line = rawLines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            sb.Append(strip > 0 && line.Length >= strip ? line[strip..] : line);
        }
        return (summary, sb.ToString());
    }

    private static Row PrefixRow(Row row, string prefix, Ink prefixInk)
    {
        if (row.Spans is { Count: > 0 } spans && string.Equals(spans.Text, row.Text, StringComparison.Ordinal))
        {
            var prefixed = new List<StyledSpan>(spans.Count + 1) { new(prefix, prefixInk) };
            prefixed.AddRange(spans);
            var spanList = StyledSpanList.From(prefixed);
            return new(spanList.Text, row.Ink, spanList);
        }
        var text = prefix + row.Text;
        if (row.Text.Length == 0)
            return new(text, row.Ink, StyledSpanList.From([new StyledSpan(prefix, prefixInk)]));
        return new(text, row.Ink, StyledSpanList.From([new StyledSpan(prefix, prefixInk), new StyledSpan(row.Text, row.Ink)]));
    }

    internal static bool TryExtractHtmlTagBlock(IReadOnlyList<SourceLine> lines, int start, string tag,
        out string body, out int next) =>
        TryExtractHtmlTagBlock(lines, start, tag, out body, out next, out _);

    internal static bool TryExtractHtmlTagBlock(IReadOnlyList<SourceLine> lines, int start, string tag,
        out string body, out int next, out string openAttrs)
    {
        body = "";
        next = start;
        openAttrs = "";
        var first = lines[start].Text.Trim();
        var openPrefix = "<" + tag;
        if (!first.StartsWith(openPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (first.Length <= openPrefix.Length || first[openPrefix.Length] is not ('>' or ' ' or '\t'))
            return false;
        var openEnd = first.IndexOf('>');
        if (openEnd < 0) return false;
        openAttrs = first[openPrefix.Length..openEnd];
        var closeToken = "</" + tag + ">";
        var trackNesting = tag.Equals("details", StringComparison.OrdinalIgnoreCase);

        var depth = 1;
        var firstRest = first[(openEnd + 1)..];
        if (trackNesting)
        {
            var closePos = ScanTagBalance(firstRest, tag, ref depth);
            if (closePos >= 0)
            {
                if (closePos + closeToken.Length < firstRest.Length &&
                    !firstRest.AsSpan(closePos + closeToken.Length).IsWhiteSpace())
                    return false;
                body = firstRest[..closePos];
                next = start + 1;
                return true;
            }
        }
        else
        {
            var sameLineClose = first.IndexOf(closeToken, openEnd + 1, StringComparison.OrdinalIgnoreCase);
            if (sameLineClose >= 0)
            {
                if (sameLineClose + closeToken.Length < first.Length &&
                    !first.AsSpan(sameLineClose + closeToken.Length).IsWhiteSpace())
                    return false;
                body = first[(openEnd + 1)..sameLineClose];
                next = start + 1;
                return true;
            }
        }

        // Multi-line block
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(firstRest)) sb.Append(firstRest);
        var limit = Math.Min(lines.Count, start + 240);
        var innerFence = default(Fence);
        for (var i = start + 1; i < limit; i++)
        {
            var cur = lines[i].Text;
            var priorFence = innerFence;
            var curInk = trackNesting ? Classify(cur, ref innerFence) : Ink.Plain;
            var inCodeFence = trackNesting && (priorFence.Count > 0 || curInk == Ink.CodeFence);
            if (!inCodeFence)
            {
                if (trackNesting)
                {
                    var closeAt = ScanTagBalance(cur, tag, ref depth);
                    if (closeAt >= 0)
                    {
                        var beforeClose = cur[..closeAt];
                        if (sb.Length > 0 && beforeClose.Length > 0) sb.Append('\n');
                        sb.Append(beforeClose);
                        body = sb.ToString();
                        next = i + 1;
                        return true;
                    }
                }
                else
                {
                    var closeAt = cur.IndexOf(closeToken, StringComparison.OrdinalIgnoreCase);
                    if (closeAt >= 0)
                    {
                        var beforeClose = cur[..closeAt];
                        if (sb.Length > 0 && beforeClose.Length > 0) sb.Append('\n');
                        sb.Append(beforeClose);
                        body = sb.ToString();
                        next = i + 1;
                        return true;
                    }
                }
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(cur);
        }
        return false;
    }

    private static int ScanTagBalance(string line, string tag, ref int depth)
    {
        var openPrefix = "<" + tag;
        var closeToken = "</" + tag + ">";
        var i = 0;
        while (i < line.Length)
        {
            var lt = line.IndexOf('<', i);
            if (lt < 0) break;
            if (lt + closeToken.Length <= line.Length &&
                line.AsSpan(lt, closeToken.Length).Equals(closeToken, StringComparison.OrdinalIgnoreCase))
            {
                depth--;
                if (depth == 0) return lt;
                i = lt + closeToken.Length;
                continue;
            }
            if (lt + openPrefix.Length < line.Length &&
                line.AsSpan(lt, openPrefix.Length).Equals(openPrefix, StringComparison.OrdinalIgnoreCase) &&
                line[lt + openPrefix.Length] is '>' or ' ' or '\t')
            {
                depth++;
                i = lt + openPrefix.Length;
                continue;
            }
            i = lt + 1;
        }
        return -1;
    }

    // --- Helpers: Wrapping, Rules, Setext, Fence Classify, Mermaid ---

    private void AddWrapped(string text, Ink ink, int width)
    {
        _wrapScratch.Clear();
        TerminalText.Wrap(text, width, 0, _wrapScratch);
        for (var i = 0; i < _wrapScratch.Count; i++) _rows.Add(new(_wrapScratch[i].Text, ink));
    }

    private void AddInline(string text, Ink ink, MarkdownDocumentContext? context, int width)
    {
        var formatted = MarkdownInline.Format(text, ink, context);
        if (formatted.Spans is null) AddWrapped(formatted.Text, ink, width);
        else AddStyledWrapped(formatted.Spans, ink, width);
    }

    private void AddStyledWrapped(IReadOnlyList<StyledSpan> spans, Ink baseInk, int width)
    {
        foreach (var row in StyledText.Wrap(spans, width))
            _rows.Add(new(row.Text, baseInk, row.Spans));
    }

    // Multi-style horizontal rules matching OMP: ---, ***, ___, ───, ━━━, ═══, ===, –––, ———, and <hr>/<hr/>.
    internal static bool TryRule(string line, out char ruleChar)
    {
        ruleChar = '─';
        var indent = 0;
        while (indent < line.Length && indent < 3 && line[indent] == ' ') indent++;
        if (indent >= line.Length) return false;
        var value = line.AsSpan(indent).TrimEnd();
        if (value.Length < 3) return false;

        if (value[0] == '<' && HtmlHrRegex().IsMatch(value))
        {
            ruleChar = '─';
            return true;
        }

        var marker = value[0];
        if (marker is not ('-' or '_' or '*' or '─' or '━' or '═' or '=' or '–' or '—')) return false;
        var count = 0;
        foreach (var ch in value)
        {
            if (ch == marker) count++;
            else if (ch is not (' ' or '\t')) return false;
        }
        if (count < 3) return false;
        ruleChar = marker switch
        {
            '=' => '=',
            '═' => '═',
            '━' => '━',
            '─' => '─',
            '–' => '–',
            '—' => '—',
            _ => '─'
        };
        return true;
    }

    internal static bool IsRule(string line) => TryRule(line, out _);

    internal static bool TrySetext(IReadOnlyList<SourceLine> lines, int start, out string text, out int depth)
    {
        text = "";
        depth = 0;
        if (start + 1 >= lines.Count || !lines[start].Complete || string.IsNullOrWhiteSpace(lines[start].Text)) return false;
        var first = lines[start].Text.TrimStart();
        if (first[0] is '>' or '#' or '|' || first.StartsWith("```", StringComparison.Ordinal) ||
            first.StartsWith("~~~", StringComparison.Ordinal) ||
            (first.Length > 1 && first[0] is ('-' or '+' or '*') && first[1] == ' ') ||
            IsRule(first)) return false;
        var underline = lines[start + 1].Text.Trim();
        if (underline.Length < 3 || underline[0] is not ('=' or '-')) return false;
        var mark = underline[0];
        for (var k = 1; k < underline.Length; k++)
            if (underline[k] != mark) return false;
        text = lines[start].Text.Trim();
        depth = underline[0] == '=' ? 1 : 2;
        return true;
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
                TryParseCodeFenceMetadata(info, out var language, out var title, out var highlightSpec);
                fence = new(ch, size, language, title, highlightSpec, info.ToString());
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
