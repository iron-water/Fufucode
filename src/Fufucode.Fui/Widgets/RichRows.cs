using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace Fufucode.Fui;

// Unified rich-content projector for terminal messages: combines full upgraded Markdown (tables with colspan/rowspan,
// alerts, hanging lists, headings H1-H6, multi-style HRs, code metadata/line-numbers/highlights/URLs, deflists,
// footnotes, TOC, alignment, semantic HTML subset, YAML front-matter, swatches, highlights, scripts, kbd, wiki, abbr),
// HD 2x SSAA LaTeX & mhchem chemistry, crisp inline Unicode math, TikZ (T1/T2/T3), Typst documents & Typst math,
// built-in Skia/Unicode diagrams, optional diagram plugins (PlantUML / Draw.io), and sized embedded/attached images.
internal sealed partial class RichRows
{
    private enum ParagraphAlign { None, Left, Center, Right, Justify }

    private sealed record HeadingEntry(int Depth, string Text, string? NumberPrefix);

    private sealed class DocumentScan
    {
        internal MarkdownDocumentContext? Context { get; init; }
        internal HashSet<int>? SuppressedLines { get; init; }
        internal List<HeadingEntry>? Headings { get; init; }
        internal List<(int Number, string Body)>? FootnoteEntries { get; init; }
    }

    private readonly record struct ListItemInfo(
        int Indent,
        bool Ordered,
        int ExplicitNumber,
        string? TaskGlyph,
        string Body);

    private readonly record struct PlacedFormula(int Column, FormulaRaster Image);

    private readonly record struct FormulaCacheKey(
        string Source,
        bool Display,
        string Hint,
        FormulaRenderOptions Options,
        bool HasCell);

    private readonly record struct ImageCacheKey(string Target, int? WidthPx, int? HeightPx);

    private const int MaxRuleWidth = 80;
    private const int MaxCachedFormulas = 64;
    private const int MaxCachedImages = 32;
    private const int MaxDetailsRecursionDepth = 3;
    private const int MaxNestedListIndent = 24;

    private readonly int _recursionDepth;

    internal RichRows() : this(0) { }

    private RichRows(int recursionDepth) => _recursionDepth = recursionDepth;

    private static readonly HashSet<string> BareMathEnvironments = new(StringComparer.OrdinalIgnoreCase)
    {
        "align", "align*", "aligned",
        "gather", "gather*", "gathered",
        "equation", "equation*",
        "multline", "multline*",
        "eqnarray", "eqnarray*",
        "split", "cases", "dcases", "rcases",
        "matrix", "pmatrix", "bmatrix", "Bmatrix", "vmatrix", "Vmatrix", "smallmatrix",
        "array"
    };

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

    private readonly List<ScreenRow> _rows = [];
    private readonly List<MarkdownLines.SourceLine> _lineScratch = [];
    private readonly List<int> _lineEndScratch = [];
    private readonly List<MarkdownLines.Row> _tableScratch = [];
    private readonly Dictionary<FormulaCacheKey, FormulaRaster?> _formulas = [];
    private readonly Dictionary<ImageCacheKey, ImageRaster?> _embeddedImages = [];
    private readonly Dictionary<TuiImage, ImageRaster?> _attachedImages = new(ReferenceEqualityComparer.Instance);

    private string? _rawSource;
    private string _source = "";
    private int _width = -1;
    private ImageCells? _cell;
    private bool _allowMarkdown;
    private bool _allowMath;
    private bool _allowDiagrams = true;
    private Ink _baseInk;
    private MarkdownRenderOptions _markdownOptions = MarkdownRenderOptions.Default;
    private FormulaRenderOptions _mathOptions = FormulaRenderOptions.Default;
    private string? _projectRoot;
    private Func<string, ResolvedImage?>? _resolveImage;
    private FuiDiagramHost? _diagramHostOverride;
    private long _diagramGeneration = -1;
    private IReadOnlyList<TuiImage>? _attached;
    private int _safePrefixChars;
    private int _safeRowCount;
    private MarkdownLines.Fence _safeFence;
    private int _safeFenceLine;
    private MarkdownLines.AlertKind _safeAlert;
    private bool _safeInList;
    private bool _hasLoadingImage;
    private bool _sawLoadingImageInPass;

    internal IReadOnlyList<ScreenRow> Rows => _rows;

    internal FuiDiagramHost DiagramHost
    {
        get => _diagramHostOverride ?? FuiDiagramHost.Default;
        set => _diagramHostOverride = value;
    }

    internal static bool MayContainMath(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains('$') ||
            text.Contains(@"\(", StringComparison.Ordinal) ||
            text.Contains(@"\[", StringComparison.Ordinal) ||
            text.Contains(@"\begin{", StringComparison.OrdinalIgnoreCase))
            return true;

        if (text.Contains("```", StringComparison.Ordinal) || text.Contains("~~~", StringComparison.Ordinal))
        {
            return text.Contains("math", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("latex", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("katex", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("tikz", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("typst", StringComparison.OrdinalIgnoreCase) ||
                   ContainsFencePrefix(text, "typ") ||
                   ContainsFencePrefix(text, "tex");
        }
        return false;
    }

    internal static bool MayContainMermaid(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains("```mermaid", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("~~~mermaid", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("mermaid:", StringComparison.OrdinalIgnoreCase))
            return true;
        return MayContainRichDiagram(text);
    }

    internal static bool MayContainRichDiagram(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains("~~~", StringComparison.Ordinal))
            return false;

        // Fast substring check covering built-in dispatchers, known optional plugins, or any installed custom plugin.
        return text.Contains("mindmap", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("markmap", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("plot", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("chart", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("flot", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("wavedrom", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("wave", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("relation", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("network", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("graph-net", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("decision", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("venn", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("upset", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("graphviz", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("vega-lite", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("vegalite", StringComparison.OrdinalIgnoreCase) ||
               ContainsFencePrefix(text, "dot") ||
               text.Contains("plantuml", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("puml", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("uml", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("drawio", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("mxgraph", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("diagrams.net", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsFencePrefix(string text, string lang)
    {
        foreach (var marker in new[] { "```", "~~~" })
        {
            var pos = 0;
            while ((pos = text.IndexOf(marker, pos, StringComparison.Ordinal)) >= 0)
            {
                pos += marker.Length;
                while (pos < text.Length && text[pos] == ' ') pos++;
                if (pos + lang.Length <= text.Length &&
                    text.AsSpan(pos, lang.Length).Equals(lang, StringComparison.OrdinalIgnoreCase))
                {
                    var after = pos + lang.Length;
                    if (after == text.Length || text[after] is ' ' or '\t' or '\r' or '\n' or '{' or '=')
                        return true;
                }
            }
        }
        return false;
    }

    internal static bool MayContainDiagramFile(string text) =>
        !string.IsNullOrEmpty(text) &&
        (text.Contains(".drawio", StringComparison.OrdinalIgnoreCase) ||
         text.Contains(".puml", StringComparison.OrdinalIgnoreCase) ||
         text.Contains(".plantuml", StringComparison.OrdinalIgnoreCase) ||
         text.Contains(".pu", StringComparison.OrdinalIgnoreCase));

    internal void Project(
        string rawText,
        int width,
        ImageCells? cell,
        bool allowMarkdown,
        bool allowMath,
        Func<string, ResolvedImage?>? resolveImage,
        IReadOnlyList<TuiImage>? attached = null,
        Ink baseInk = Ink.Plain,
        MarkdownRenderOptions? markdownOptions = null,
        FormulaRenderOptions? mathOptions = null,
        string? projectRoot = null,
        bool allowDiagrams = true)
    {
        width = Math.Max(1, width);
        var mdOpts = markdownOptions ?? MarkdownRenderOptions.Default;
        var resolvedMathOpts = FormulaRaster.ResolveOptions(cell, mathOptions);

        var diagramGen = DiagramHost.Generation;
        var configChanged = width != _width || cell != _cell || allowMarkdown != _allowMarkdown ||
            allowMath != _allowMath || allowDiagrams != _allowDiagrams || baseInk != _baseInk || mdOpts != _markdownOptions ||
            resolvedMathOpts != _mathOptions || !string.Equals(projectRoot, _projectRoot, StringComparison.Ordinal) ||
            diagramGen != _diagramGeneration;

        if (!configChanged && !_hasLoadingImage && ReferenceEquals(rawText, _rawSource) && ReferenceEquals(attached, _attached))
            return;

        if (configChanged)
        {
            _formulas.Clear();
            _embeddedImages.Clear();
            _attachedImages.Clear();
        }

        var text = TerminalText.Clean(rawText);
        var hasDocWide = allowMarkdown && HasDocumentWideFeatures(text, mdOpts);

        var incremental = !configChanged && !hasDocWide && !_hasLoadingImage && _safePrefixChars > 0 &&
            text.Length >= _safePrefixChars &&
            text.AsSpan(0, _safePrefixChars).SequenceEqual(_source.AsSpan(0, _safePrefixChars));

        int parseOffset;
        MarkdownLines.Fence fence;
        int fenceLine;
        MarkdownLines.AlertKind activeAlert;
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
            _safeAlert = MarkdownLines.AlertKind.None;
            _safeInList = false;
            parseOffset = 0;
            fence = default;
            fenceLine = 0;
            activeAlert = MarkdownLines.AlertKind.None;
            inList = false;
        }

        _rawSource = rawText;
        _source = text;
        _width = width;
        _cell = cell;
        _allowMarkdown = allowMarkdown;
        _allowMath = allowMath;
        _allowDiagrams = allowDiagrams;
        _baseInk = baseInk;
        _markdownOptions = mdOpts;
        _mathOptions = resolvedMathOpts;
        _projectRoot = projectRoot;
        _diagramGeneration = diagramGen;
        _resolveImage = resolveImage;
        _attached = attached;
        _sawLoadingImageInPass = false;

        _lineScratch.Clear();
        _lineEndScratch.Clear();
        MarkdownLines.SplitLinesFrom(text, parseOffset, _lineScratch, _lineEndScratch);
        var lines = _lineScratch;

        var scan = hasDocWide ? ScanDocument(lines, mdOpts) : null;
        var docContext = !allowMarkdown
            ? null
            : scan?.Context ?? (mdOpts == MarkdownRenderOptions.Default
                ? null
                : new MarkdownDocumentContext { Options = mdOpts });
        var headingCounters = allowMarkdown && mdOpts.NumberedHeadings ? new int[6] : null;
        var orderedCounters = new Dictionary<int, int>();
        var openMathOrDiagramBlock = false;
        var monoNoGraphics = cell is null && string.Equals(resolvedMathOpts.ColorMode, "mono", StringComparison.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Count;)
        {
            var startI = i;
            if (scan?.SuppressedLines is { } suppressed && suppressed.Contains(i))
            {
                i++;
                continue;
            }

            var line = lines[i].Text;
            var prior = fence;

            // B12: YAML Front-Matter at document start.
            if (allowMarkdown && parseOffset == 0 && i == 0 && prior.Count == 0 &&
                MarkdownLines.TryFrontMatter(lines, out var fmEnd))
            {
                activeAlert = MarkdownLines.AlertKind.None;
                inList = false;
                orderedCounters.Clear();
                RenderFrontMatter(lines, 1, fmEnd - 1, width);
                i = fmEnd + 1;
                continue;
            }

            var ink = allowMarkdown ? MarkdownLines.Classify(line, ref fence) : ClassifyFenceOnly(line, ref fence, baseInk);

            if (prior.Count != 0 || ink != Ink.Plain || !IsQuoteLine(line))
                activeAlert = MarkdownLines.AlertKind.None;

            // Mermaid shorthand (mermaid: ...)
            if (prior.Count == 0 && allowMarkdown && allowDiagrams &&
                MarkdownLines.TryMermaidShorthand(lines, i, out var mermaidSource, out var mermaidNext))
            {
                inList = false;
                orderedCounters.Clear();
                RenderMermaidSource(mermaidSource, width);
                fence = default;
                fenceLine = 0;
                i = mermaidNext;
            }
            // B9: [TOC]
            else if (prior.Count == 0 && allowMarkdown && ink == Ink.Plain &&
                     line.Trim().Equals("[TOC]", StringComparison.OrdinalIgnoreCase))
            {
                inList = false;
                orderedCounters.Clear();
                RenderToc(scan?.Headings, width);
                i++;
            }
            // Setext heading (=== / ---)
            else if (prior.Count == 0 && allowMarkdown && MarkdownLines.TrySetext(lines, i, out var setext, out var setextDepth))
            {
                inList = false;
                orderedCounters.Clear();
                RenderHeading(setext, setextDepth, headingCounters, docContext, width, cell, allowMath, resolveImage);
                i += 2;
            }
            // Bare \begin{tikzpicture}...\end{tikzpicture}
            else if (prior.Count == 0 && allowMath && !monoNoGraphics &&
                     TryBareEnvironment(lines, i, static env => env.Equals("tikzpicture", StringComparison.OrdinalIgnoreCase),
                         out var bareTikz, out var tikzEnd, out var sawUnclosedTikz))
            {
                inList = false;
                orderedCounters.Clear();
                if (GetUnifiedFormula(bareTikz, display: true, width, cell, resolvedMathOpts, "tikz") is { } tikzRaster &&
                    tikzRaster.Strips.Count > 0)
                {
                    AddFormulaRows(tikzRaster, baseInk);
                    fence = default;
                    fenceLine = 0;
                    i = tikzEnd + 1;
                }
                else
                {
                    Plain(line, baseInk, width);
                    i++;
                }
            }
            // Closed fenced blocks for Mermaid, Rich Diagrams, Diagram Extensions, TikZ, Typst, and Math/LaTeX
            else if (prior.Count == 0 && ink == Ink.CodeFence &&
                     IsSpecialFence(fence.Language, allowMarkdown && allowDiagrams, allowMath) &&
                     MarkdownLines.TryClosingFence(lines, i + 1, fence, out var specialClose))
            {
                inList = false;
                orderedCounters.Clear();
                RenderSpecialFence(lines, i, specialClose, fence, width, cell, allowMarkdown && allowDiagrams, allowMath,
                    monoNoGraphics, mdOpts, resolvedMathOpts);
                fence = default;
                fenceLine = 0;
                i = specialClose + 1;
            }
            // Display math: $$...$$, \[...\], and bare \begin{align|cases|matrix|equation|gather|...}
            else if (prior.Count == 0 && allowMath && ink == Ink.Plain &&
                     TryDisplayMathBlock(lines, i, out var dispMath, out var dispDelim, out var dispLast, out var unclosedMath))
            {
                inList = false;
                orderedCounters.Clear();
                if (TryRenderDisplayMath(dispMath, dispDelim, width, cell, monoNoGraphics, resolvedMathOpts, baseInk))
                {
                    fence = default;
                    fenceLine = 0;
                    i = dispLast + 1;
                }
                else
                {
                    // Invalid, oversized, or mono-text math falls back to readable literal lines.
                    for (var k = i; k <= dispLast; k++)
                        Plain(lines[k].Text, baseInk, width);
                    i = dispLast + 1;
                }
            }
            // B11: Semantic HTML blocks (<center>, <blockquote>, <details>, <ul>, <ol>)
            else if (prior.Count == 0 && allowMarkdown && ink == Ink.Plain &&
                     TryHtmlBlock(lines, i, out var htmlNext, docContext, width))
            {
                inList = false;
                orderedCounters.Clear();
                i = htmlNext;
            }
            // B5: Tables (including multi-header, colspan ||, rowspan ^^)
            else if (prior.Count == 0 && allowMarkdown && ink == Ink.Plain &&
                     TryAppendTable(lines, i, width, baseInk, docContext, out var tableNext))
            {
                inList = false;
                orderedCounters.Clear();
                fence = prior;
                i = tableNext;
            }
            // B7: Definition lists
            else if (prior.Count == 0 && allowMarkdown && ink == Ink.Plain &&
                     TryDefinitionList(lines, i, scan?.SuppressedLines, docContext, width, out var defNext))
            {
                inList = false;
                orderedCounters.Clear();
                i = defNext;
            }
            // Code fences & code lines (B6: title=, line numbers, {1,3-5} highlights, OSC 8 URLs)
            else if (ink == Ink.CodeFence)
            {
                inList = false;
                orderedCounters.Clear();
                fenceLine = 0;
                if (allowMarkdown) RenderFenceLine(line, prior, fence, width);
                else Plain(line, Ink.CodeFence, width);
                i++;
            }
            // B3: Lists with hanging indent, auto-increment ordered numbering, and task checkboxes (including 3+ level indent >= 4)
            else if (prior.Count == 0 && allowMarkdown &&
                     TryParseListItem(line, out var listItem, maxIndent: inList ? MaxNestedListIndent : 3))
            {
                inList = true;
                RenderListItem(listItem, orderedCounters, docContext, width, baseInk, cell, allowMath, resolveImage);
                i++;
            }
            else if (ink == Ink.Code)
            {
                inList = false;
                orderedCounters.Clear();
                if (prior.Count > 0) fenceLine++;
                if (allowMarkdown)
                    RenderCodeLine(line, prior, fenceLine, mdOpts, width);
                else if (prior.Count != 0 && prior.Language.Length != 0)
                    AddStyledWrapped(SyntaxHighlighter.Highlight(line, prior.Language), Ink.Code, width);
                else
                    Plain(line, Ink.Code, width);
                i++;
            }
            // Multi-style Horizontal Rules
            else if (allowMarkdown && MarkdownLines.TryRule(line, out var ruleChar))
            {
                inList = false;
                orderedCounters.Clear();
                _rows.Add(new(new string(ruleChar, Math.Max(1, Math.Min(width, MaxRuleWidth))), Ink.Quiet));
                i++;
            }
            // B1: ATX Headings H1..H6 + optional auto-numbering
            else if (allowMarkdown && ink == Ink.Heading && MarkdownLines.TryHeading(line, out var hDepth, out var hContent))
            {
                inList = false;
                orderedCounters.Clear();
                RenderHeading(hContent, hDepth, headingCounters, docContext, width, cell, allowMath, resolveImage);
                i++;
            }
            // B4: Blockquotes & GitHub/Obsidian Alerts ([!NOTE/TIP/IMPORTANT/WARNING/CAUTION])
            else if (allowMarkdown && TryQuoteParts(line, out var qIndent, out var qDepth, out var qBody))
            {
                inList = false;
                orderedCounters.Clear();
                RenderQuoteLine(qIndent, qDepth, qBody, ref activeAlert, docContext, width, cell, allowMath, resolveImage);
                i++;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    orderedCounters.Clear();
                    if (!(inList && line.StartsWith("  ", StringComparison.Ordinal)))
                        inList = false;
                }
                if (allowMath && prior.Count == 0)
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("$$", StringComparison.Ordinal) ||
                        trimmed.StartsWith(@"\[", StringComparison.Ordinal) ||
                        StartsWithUnclosedBeginEnvironment(trimmed))
                    {
                        openMathOrDiagramBlock = true;
                    }
                }

                var effectiveInk = ink == Ink.Plain ? baseInk : ink;
                if (allowMarkdown && TryParagraphAlignment(line, out var align, out var alignedBody))
                {
                    RenderAlignedParagraph(alignedBody, align, docContext, effectiveInk, width);
                }
                else
                {
                    RenderProseLine(line, effectiveInk, width, cell, allowMarkdown, allowMath, resolveImage, docContext);
                }
                i++;
            }

            if (!hasDocWide && !openMathOrDiagramBlock && !_sawLoadingImageInPass && orderedCounters.Count == 0 &&
                i > startI && i < lines.Count && lines[i - 1].Complete)
            {
                var deferredFence = fence.Count > 0 && IsSpecialFence(fence.Language, allowMarkdown && allowDiagrams, allowMath);
                if (!deferredFence && (fence.Count > 0 || i < lines.Count - 1))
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

        // B8: Footnotes block rendered at document bottom before trailing attachments.
        if (allowMarkdown && scan?.FootnoteEntries is { Count: > 0 } footnotes)
            RenderFootnotes(footnotes, docContext, width);

        _hasLoadingImage = _sawLoadingImageInPass;
        AppendAttached(attached, width, cell);
    }

    // ─── Special Fence Dispatch (Mermaid, Rich Diagrams, Extensions, TikZ, Typst, Math) ───

    private bool IsSpecialFence(string? fenceLanguage, bool allowMarkdown, bool allowMath)
    {
        if (string.IsNullOrWhiteSpace(fenceLanguage)) return false;
        var raw = fenceLanguage.Trim();
        var norm = SyntaxHighlighter.NormalizeLanguage(raw);
        if (allowMarkdown)
        {
            if (norm == "mermaid") return true;
            if (FuiRichDiagramDispatcher.IsSupportedLanguage(raw)) return true;
            if (raw.Equals("dot", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("graphviz", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("vega-lite", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("vegalite", StringComparison.OrdinalIgnoreCase))
                return true;
            if (DiagramHost.CanHandleLanguage(raw)) return true;
        }
        if (allowMath)
        {
            if (raw.Equals("math", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("latex", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("katex", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("tex", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("tikz", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("typst", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("typ", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("typst-math", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("typ-math", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void RenderSpecialFence(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int open,
        int close,
        MarkdownLines.Fence fence,
        int width,
        ImageCells? cell,
        bool allowMarkdown,
        bool allowMath,
        bool monoNoGraphics,
        MarkdownRenderOptions mdOpts,
        FormulaRenderOptions mathOpts)
    {
        var rawLang = fence.Language.Trim();
        var normLang = SyntaxHighlighter.NormalizeLanguage(rawLang);
        var source = JoinFenceBody(lines, open, close);

        // 1. Mermaid (including flowchart/sequence/state/class/er/xychart/pie + gantt/mindmap/timeline)
        if (allowMarkdown && normLang == "mermaid")
        {
            RenderMermaidSource(source, width, lines[open].Text, lines[close].Text);
            return;
        }

        // 2. Built-in rich diagrams (mindmap, plot/chart/flot, wavedrom, relation/network, decision, venn, upset)
        if (allowMarkdown && FuiRichDiagramDispatcher.IsSupportedLanguage(rawLang))
        {
            if (monoNoGraphics && TryRenderRichDiagramTextOnly(rawLang, source, width))
                return;

            if (FuiRichDiagramDispatcher.TryRender(rawLang, source, width, cell, mathOpts.IsDark,
                out var diagRaster, out var textFallback, out var diagError))
            {
                if (diagRaster is not null && !monoNoGraphics)
                {
                    AddImageRows(diagRaster);
                    return;
                }
                if (textFallback is { Length: > 0 })
                {
                    foreach (var row in textFallback)
                        _rows.Add(new(TerminalText.Clip(row, width), Ink.Assistant));
                    return;
                }
            }
            _rows.Add(new(TerminalText.Clip($"图表渲染失败 ({rawLang}) · {diagError ?? "语法不支持"}", width), Ink.Error));
            RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
            return;
        }

        // 3. Optional diagram extensions (contributed via ExtensionRuntime.Diagrams)
        if (allowMarkdown && DiagramHost.CanHandleLanguage(rawLang))
        {
            var res = DiagramHost.RenderFence(rawLang, source, width, cell, isDark: mathOpts.IsDark);
            if (res.Status == DiagramHostStatus.Rendered && res.Raster is not null && !monoNoGraphics)
            {
                AddImageRows(res.Raster);
                return;
            }
            if (!string.IsNullOrWhiteSpace(res.Notice))
                _rows.Add(new(TerminalText.Clip(res.Notice, width), Ink.Info));
            RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
            return;
        }

        var fenceMathOpts = ResolveFenceMathOptions(fence, width, cell, mathOpts);

        // 4. TikZ fence (T1 builtin default, or T2 tex / T3 typst / auto per TikzMode)
        if (allowMath && rawLang.Equals("tikz", StringComparison.OrdinalIgnoreCase))
        {
            if (!monoNoGraphics &&
                GetUnifiedFormula(source, display: true, width, cell, fenceMathOpts, "tikz") is { } tikzRaster &&
                tikzRaster.Strips.Count > 0)
            {
                AddFormulaRows(tikzRaster, _baseInk);
                return;
            }
            RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
            return;
        }

        // 5. Typst full document fence (```typst / ```typ)
        if (allowMath && (rawLang.Equals("typst", StringComparison.OrdinalIgnoreCase) ||
                          rawLang.Equals("typ", StringComparison.OrdinalIgnoreCase)))
        {
            if (!monoNoGraphics)
            {
                var docRaster = GetTypstDocument(source, width, cell, fenceMathOpts, out var diag);
                if (docRaster is not null && docRaster.Strips.Count > 0)
                {
                    AddFormulaRows(docRaster, _baseInk);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(diag))
                    _rows.Add(new(TerminalText.Clip(diag, width), Ink.Info));
            }
            RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
            return;
        }

        // 6. Typst math fence (```typst-math / ```typ-math)
        if (allowMath && (rawLang.Equals("typst-math", StringComparison.OrdinalIgnoreCase) ||
                          rawLang.Equals("typ-math", StringComparison.OrdinalIgnoreCase)))
        {
            TypstRaster.TryRenderMath(source, display: true, width, cell, fenceMathOpts, out var tmRaster, out var tmUni, out _);
            if (!monoNoGraphics && tmRaster is not null && tmRaster.Strips.Count > 0)
            {
                AddFormulaRows(tmRaster, _baseInk);
                return;
            }
            if (!string.IsNullOrWhiteSpace(tmUni))
            {
                Plain(tmUni, _baseInk, width);
                return;
            }
            RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
            return;
        }

        // 7. Math / LaTeX fence (```math / ```latex / ```katex / ```tex)
        if (allowMath && (rawLang.Equals("math", StringComparison.OrdinalIgnoreCase) ||
                          rawLang.Equals("latex", StringComparison.OrdinalIgnoreCase) ||
                          rawLang.Equals("katex", StringComparison.OrdinalIgnoreCase) ||
                          rawLang.Equals("tex", StringComparison.OrdinalIgnoreCase)))
        {
            if (!monoNoGraphics && source.Length <= FormulaRaster.MaxSourceLength)
            {
                var hint = rawLang.Equals("math", StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(fenceMathOpts.MathSyntax, "typst", StringComparison.OrdinalIgnoreCase)
                    ? "typst-math"
                    : rawLang;
                var mathRaster = GetUnifiedFormula(source, display: true, width, cell, fenceMathOpts, hint);
                if (mathRaster is not null && (mathRaster.Strips.Count > 0 || !string.IsNullOrEmpty(mathRaster.UnicodeFallback)))
                {
                    AddFormulaRows(mathRaster, _baseInk);
                    return;
                }
            }
            RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
            return;
        }

        RenderFallbackCodeBlock(lines, open, close, fence, mdOpts, width, allowMarkdown);
    }

    internal static FormulaRenderOptions ResolveFenceMathOptions(
        MarkdownLines.Fence fence, int width, ImageCells? cell, FormulaRenderOptions baseOpts)
    {
        var rawInfo = fence.RawInfo.Trim();
        if (rawInfo.Length == 0) return baseOpts;

        var scaleFactor = 1.0f;
        var maxW = baseOpts.MaxWidthPxOverride;
        var maxH = baseOpts.MaxHeightPxOverride;
        var changed = false;

        var tokens = SplitFenceInfoTokens(rawInfo);
        foreach (var rawToken in tokens)
        {
            var tok = rawToken.Trim('{', '}', ',');
            if (tok.Length == 0) continue;

            if (!string.IsNullOrEmpty(fence.Language) &&
                tok.StartsWith(fence.Language + "=", StringComparison.OrdinalIgnoreCase))
            {
                tok = tok[fence.Language.Length..];
            }

            if (tok.StartsWith('=') && tok.Length > 1)
            {
                var rhs = tok[1..].Trim().Trim('"', '\'');
                if (rhs.EndsWith('%') &&
                    float.TryParse(rhs[..^1].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var pctScale) &&
                    float.IsFinite(pctScale) && pctScale > 0f)
                {
                    scaleFactor *= pctScale / 100f;
                    changed = true;
                    continue;
                }

                if (TryParseFencePixelDimensions(rhs, out var dimW, out var dimH))
                {
                    if (dimW is { } pw)
                        maxW = Math.Clamp(pw, 16, FormulaRaster.MaxWidthPx);
                    if (dimH is { } ph)
                        maxH = Math.Clamp(ph, 12, FormulaRaster.MaxHeightPx);
                    changed = true;
                }
                continue;
            }

            var eqIdx = tok.IndexOf('=');
            if (eqIdx <= 0 || eqIdx + 1 >= tok.Length) continue;

            var key = tok[..eqIdx].Trim().ToLowerInvariant();
            var val = tok[(eqIdx + 1)..].Trim().Trim('"', '\'');
            if (val.Length == 0) continue;

            switch (key)
            {
                case "scale" or "size":
                    if (TryParseFenceScaleValue(val, out var parsedScale))
                    {
                        scaleFactor *= parsedScale;
                        changed = true;
                    }
                    break;

                case "width":
                    if (val.EndsWith('%'))
                    {
                        if (float.TryParse(val[..^1].Trim(), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var wPct) &&
                            float.IsFinite(wPct) && wPct > 0f)
                        {
                            var cellW = cell?.Width ?? 10;
                            var availPx = Math.Max(16, Math.Min(FormulaRaster.MaxWidthPx, width * cellW));
                            maxW = Math.Clamp((int)MathF.Round(availPx * (wPct / 100f)), 16, FormulaRaster.MaxWidthPx);
                            changed = true;
                        }
                    }
                    else if (TryParsePixelScalar(val, out var widthPx))
                    {
                        maxW = Math.Clamp(widthPx, 16, FormulaRaster.MaxWidthPx);
                        changed = true;
                    }
                    break;

                case "height":
                    if (TryParsePixelScalar(val, out var heightPx))
                    {
                        maxH = Math.Clamp(heightPx, 12, FormulaRaster.MaxHeightPx);
                        changed = true;
                    }
                    break;

                case "rows":
                    if (float.TryParse(val, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var rowCount) &&
                        float.IsFinite(rowCount) && rowCount > 0f)
                    {
                        var cellH = cell?.Height ?? 20;
                        maxH = Math.Clamp((int)MathF.Round(rowCount * cellH), 12, FormulaRaster.MaxHeightPx);
                        changed = true;
                    }
                    break;
            }
        }

        if (!changed) return baseOpts;
        return baseOpts with
        {
            Scale = Math.Clamp(baseOpts.Scale * scaleFactor, 0.25f, 3.0f),
            MaxWidthPxOverride = maxW,
            MaxHeightPxOverride = maxH
        };
    }

    private static List<string> SplitFenceInfoTokens(string rawInfo)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < rawInfo.Length)
        {
            while (i < rawInfo.Length && char.IsWhiteSpace(rawInfo[i])) i++;
            if (i >= rawInfo.Length) break;

            var start = i;
            var quote = '\0';
            while (i < rawInfo.Length)
            {
                var ch = rawInfo[i];
                if (quote != '\0')
                {
                    if (ch == quote) quote = '\0';
                }
                else
                {
                    if (ch is '"' or '\'') quote = ch;
                    else if (char.IsWhiteSpace(ch)) break;
                }
                i++;
            }
            tokens.Add(rawInfo[start..i]);
        }
        return tokens;
    }

    private static bool TryParseFenceScaleValue(string raw, out float factor)
    {
        factor = 1.0f;
        var norm = raw.Trim().ToLowerInvariant();
        switch (norm)
        {
            case "xs" or "tiny" or "极小": factor = 0.60f; return true;
            case "sm" or "small" or "compact" or "小" or "紧凑": factor = 0.80f; return true;
            case "md" or "normal" or "default" or "标准" or "默认": factor = 1.00f; return true;
            case "lg" or "large" or "大": factor = 1.25f; return true;
            case "xl" or "huge" or "超大": factor = 1.50f; return true;
        }
        if (norm.EndsWith('%'))
        {
            if (float.TryParse(norm[..^1].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var pct) &&
                float.IsFinite(pct) && pct > 0f)
            {
                factor = Math.Clamp(pct / 100f, 0.20f, 4.0f);
                return true;
            }
            return false;
        }
        var num = raw.Trim().TrimEnd('×', 'x', 'X').Trim();
        if (float.TryParse(num, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var mult) &&
            float.IsFinite(mult) && mult > 0f)
        {
            factor = Math.Clamp(mult, 0.20f, 4.0f);
            return true;
        }
        return false;
    }

    private static bool TryParseFencePixelDimensions(string rhs, out int? widthPx, out int? heightPx)
    {
        widthPx = null;
        heightPx = null;
        var sep = rhs.IndexOfAny(['x', 'X', '×']);
        if (sep < 0) return false;
        var wText = rhs[..sep].Trim();
        var hText = rhs[(sep + 1)..].Trim();
        if (wText.Length == 0 && hText.Length == 0) return false;

        if (wText.Length > 0)
        {
            if (!TryParsePixelScalar(wText, out var pw)) return false;
            widthPx = pw;
        }
        if (hText.Length > 0)
        {
            if (!TryParsePixelScalar(hText, out var ph)) return false;
            heightPx = ph;
        }
        return widthPx is not null || heightPx is not null;
    }

    private static bool TryParsePixelScalar(string raw, out int pixels)
    {
        pixels = 0;
        var trimmed = raw.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^2].Trim();
        if (!float.TryParse(trimmed, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var val) ||
            !float.IsFinite(val) || val < 1f)
            return false;
        pixels = (int)MathF.Round(val);
        return true;
    }

    private bool TryRenderRichDiagramTextOnly(string rawLang, string source, int width)
    {
        if (FuiRichDiagramDispatcher.TryRender(rawLang, source, width, null, isDark: true, out _, out var textOnly, out _) &&
            textOnly is { Length: > 0 })
        {
            foreach (var row in textOnly)
                _rows.Add(new(TerminalText.Clip(row, width), Ink.Assistant));
            return true;
        }
        return false;
    }

    private void RenderFallbackCodeBlock(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int open,
        int close,
        MarkdownLines.Fence fence,
        MarkdownRenderOptions mdOpts,
        int width,
        bool allowMarkdown)
    {
        if (allowMarkdown) RenderFenceLine(lines[open].Text, default, fence, width);
        else Plain(lines[open].Text, Ink.CodeFence, width);

        var lineNo = 0;
        for (var k = open + 1; k < close; k++)
        {
            lineNo++;
            if (allowMarkdown) RenderCodeLine(lines[k].Text, fence, lineNo, mdOpts, width);
            else Plain(lines[k].Text, Ink.Code, width);
        }

        if (allowMarkdown) RenderFenceLine(lines[close].Text, fence, default, width);
        else Plain(lines[close].Text, Ink.CodeFence, width);
    }

    private static string JoinFenceBody(IReadOnlyList<MarkdownLines.SourceLine> lines, int open, int close)
    {
        if (close <= open + 1) return "";
        var sb = new StringBuilder();
        for (var k = open + 1; k < close; k++)
        {
            if (k > open + 1) sb.Append('\n');
            sb.Append(lines[k].Text);
        }
        return sb.ToString();
    }

    // ─── Display Math & Bare Environment Parsing ──────────────────────────────

    private bool TryRenderDisplayMath(
        string source,
        string delimiter,
        int width,
        ImageCells? cell,
        bool monoNoGraphics,
        FormulaRenderOptions mathOpts,
        Ink baseInk)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;

        if (delimiter == "$$" && string.Equals(mathOpts.MathSyntax, "typst", StringComparison.OrdinalIgnoreCase))
        {
            TypstRaster.TryRenderMath(source, display: true, width, cell, mathOpts, out var typstRaster, out var typstUni, out _);
            if (!monoNoGraphics && typstRaster is not null && typstRaster.Strips.Count > 0)
            {
                AddFormulaRows(typstRaster, baseInk);
                return true;
            }
            if (!string.IsNullOrWhiteSpace(typstUni))
            {
                Plain(typstUni, baseInk, width);
                return true;
            }
            return false;
        }

        if (monoNoGraphics) return false;

        var formula = GetUnifiedFormula(source, display: true, width, cell, mathOpts, languageHint: "");
        if (formula is null || formula.Strips.Count == 0) return false;
        AddFormulaRows(formula, baseInk);
        return true;
    }

    private static bool TryDisplayMathBlock(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int startLine,
        out string mathSource,
        out string delimiter,
        out int lastLine,
        out bool sawUnclosed)
    {
        mathSource = "";
        delimiter = "";
        lastLine = startLine;
        sawUnclosed = false;

        var body = lines[startLine].Text.Trim();
        if (body.Length < 2) return false;

        if (body.StartsWith(@"\begin{", StringComparison.OrdinalIgnoreCase))
        {
            if (TryBareEnvironment(lines, startLine, BareMathEnvironments.Contains, out mathSource, out lastLine, out sawUnclosed))
            {
                delimiter = @"\begin";
                return true;
            }
            return false;
        }

        string? openTok = body.StartsWith("$$", StringComparison.Ordinal) ? "$$"
            : body.StartsWith(@"\[", StringComparison.Ordinal) ? @"\["
            : null;
        if (openTok is null) return false;
        var closeTok = openTok == "$$" ? "$$" : @"\]";

        var firstContent = body[2..];
        var sameLineClose = firstContent.IndexOf(closeTok, StringComparison.Ordinal);
        if (sameLineClose >= 0)
        {
            if (!firstContent.AsSpan(sameLineClose + 2).Trim().IsEmpty) return false;
            mathSource = firstContent[..sameLineClose].Trim();
            delimiter = openTok;
            lastLine = startLine;
            return mathSource.Length > 0;
        }

        var acc = new StringBuilder(firstContent);
        for (var i = startLine + 1; i < lines.Count && acc.Length <= FormulaRaster.MaxSourceLength + 2; i++)
        {
            var cur = lines[i].Text;
            var closePos = cur.IndexOf(closeTok, StringComparison.Ordinal);
            if (closePos >= 0)
            {
                if (!cur.AsSpan(closePos + 2).Trim().IsEmpty) return false;
                if (acc.Length > 0) acc.Append('\n');
                acc.Append(cur, 0, closePos);
                mathSource = acc.ToString().Trim();
                delimiter = openTok;
                lastLine = i;
                return mathSource.Length > 0;
            }
            if (acc.Length > 0) acc.Append('\n');
            acc.Append(cur);
        }
        sawUnclosed = true;
        return false;
    }

    private static bool TryBareEnvironment(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int startLine,
        Func<string, bool> acceptEnv,
        out string fullSource,
        out int lastLine,
        out bool sawUnclosed)
    {
        fullSource = "";
        lastLine = startLine;
        sawUnclosed = false;

        var trimmed = lines[startLine].Text.TrimStart();
        if (!trimmed.StartsWith(@"\begin{", StringComparison.OrdinalIgnoreCase)) return false;
        var closeBrace = trimmed.IndexOf('}', 7);
        if (closeBrace <= 7) return false;
        var envName = trimmed[7..closeBrace].Trim();
        if (!acceptEnv(envName)) return false;

        var endTag = @"\end{" + envName + "}";
        var openTag = @"\begin{" + envName + "}";
        var maxChars = envName.Equals("tikzpicture", StringComparison.OrdinalIgnoreCase) ? 32768 : FormulaRaster.MaxSourceLength;

        var sb = new StringBuilder();
        var depth = 0;
        for (var i = startLine; i < lines.Count && sb.Length <= maxChars + 64; i++)
        {
            var cur = lines[i].Text;
            if (i > startLine) sb.Append('\n');
            sb.Append(cur);

            depth += CountOccurrences(cur, openTag) - CountOccurrences(cur, endTag);
            if (depth <= 0 && cur.Contains(endTag, StringComparison.OrdinalIgnoreCase))
            {
                var endIdx = cur.LastIndexOf(endTag, StringComparison.OrdinalIgnoreCase);
                if (endIdx >= 0 && cur.AsSpan(endIdx + endTag.Length).Trim().IsEmpty)
                {
                    fullSource = sb.ToString().Trim();
                    lastLine = i;
                    return true;
                }
                return false;
            }
        }
        sawUnclosed = true;
        return false;
    }

    private static bool StartsWithUnclosedBeginEnvironment(string trimmedLine)
    {
        if (!trimmedLine.StartsWith(@"\begin{", StringComparison.OrdinalIgnoreCase)) return false;
        var close = trimmedLine.IndexOf('}', 7);
        if (close <= 7) return false;
        var env = trimmedLine[7..close].Trim();
        return env.Equals("tikzpicture", StringComparison.OrdinalIgnoreCase) || BareMathEnvironments.Contains(env);
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += token.Length;
        }
        return count;
    }

    private FormulaRaster? GetUnifiedFormula(
        string source,
        bool display,
        int width,
        ImageCells? cell,
        FormulaRenderOptions options,
        string languageHint)
    {
        var key = new FormulaCacheKey(source, display, languageHint, options, cell is not null);
        if (_formulas.TryGetValue(key, out var cached)) return cached;
        if (_formulas.Count >= MaxCachedFormulas) return null;
        var rendered = string.IsNullOrEmpty(languageHint)
            ? FormulaRaster.Create(source, display, width, cell, options)
            : FormulaRaster.RenderUnified(source, display, width, cell, options, languageHint);
        _formulas[key] = rendered;
        return rendered;
    }

    private FormulaRaster? GetTypstDocument(
        string source,
        int width,
        ImageCells? cell,
        FormulaRenderOptions options,
        out string diagnostic)
    {
        diagnostic = "";
        var key = new FormulaCacheKey(source, true, "typst-doc", options, cell is not null);
        if (_formulas.TryGetValue(key, out var cached) && cached is not null) return cached;
        var rendered = TypstRaster.RenderDocument(source, width, cell, options, out diagnostic);
        if (rendered is not null && _formulas.Count < MaxCachedFormulas)
            _formulas[key] = rendered;
        return rendered;
    }

    private void AddFormulaRows(FormulaRaster raster, Ink fallbackInk)
    {
        if (raster.Strips.Count == 0)
        {
            if (!string.IsNullOrEmpty(raster.UnicodeFallback))
                Plain(raster.UnicodeFallback, fallbackInk, _width);
            return;
        }
        foreach (var strip in raster.Strips)
        {
            if (strip.Length == 0) _rows.Add(new("", fallbackInk));
            else _rows.Add(new("", fallbackInk, [new ImageStrip(0, strip)]));
        }
    }

    // ─── Prose, Inline Markdown + Inline Math, & Embedded Images/Diagrams ─────

    private void RenderProseLine(
        string line,
        Ink ink,
        int width,
        ImageCells? cell,
        bool allowMarkdown,
        bool allowMath,
        Func<string, ResolvedImage?>? resolveImage,
        MarkdownDocumentContext? docContext,
        IReadOnlyList<StyledSpan>? firstPrefix = null,
        IReadOnlyList<StyledSpan>? contPrefix = null,
        bool stripHardBreaks = true)
    {
        var refs = ExtractMediaRefs(line);
        if (refs is { Count: > 0 })
        {
            RenderLineWithMedia(line, refs, ink, width, cell, allowMarkdown, allowMath, resolveImage,
                docContext, firstPrefix, contPrefix, stripHardBreaks);
            return;
        }

        line = MarkdownImages.CollapseIncompleteDataUri(line);
        if (allowMath && MayContainInlineMath(line) && MarkdownInline.HasMathOutsideCode(line))
        {
            RenderInlineMathAndProse(line, ink, width, cell, allowMarkdown, docContext, firstPrefix, contPrefix, stripHardBreaks);
            return;
        }

        if (!allowMarkdown)
        {
            Plain(line, ink, width);
            return;
        }

        var spans = MarkdownInline.FormatSpans(line, ink, docContext, stripHardBreaks);
        EmitWrappedSpans(spans, ink, width, firstPrefix, contPrefix);
    }

    private List<MarkdownImageRef>? ExtractMediaRefs(string line)
    {
        List<MarkdownImageRef>? refs = null;
        if (MarkdownImages.MayContainImage(line))
            refs = MarkdownImages.Extract(line);

        // Also detect bare diagram file paths registered by active extensions.
        if (DiagramHost.MayContainRegisteredSuffix(line))
        {
            refs ??= [];
            ExtractBareDiagramFileRefs(line, refs);
        }
        return refs;
    }

    private void ExtractBareDiagramFileRefs(string line, List<MarkdownImageRef> existing)
    {
        var code = 0;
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
            if (code != 0 || Escaped(line, i)) continue;
            if (i > 0 && !char.IsWhiteSpace(line[i - 1]) && line[i - 1] is not ('(' or '[' or '"' or '\'' or '：' or ':'))
                continue;

            var quoted = line[i] is '"' or '\'';
            var end = i;
            if (quoted)
            {
                var q = line[i];
                end = i + 1;
                while (end < line.Length && line[end] != q && line[end] != '\n') end++;
                if (end >= line.Length || line[end] != q) continue;
                end++;
            }
            else
            {
                while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not ('`' or '<' or '>'))
                    end++;
            }

            var token = line[i..end];
            var raw = quoted ? token[1..^1] : token.TrimEnd(',', ';', '。', '，', ')', ']', '!', '?');
            if (raw.Length < 4 || raw.StartsWith("![", StringComparison.Ordinal) || raw.StartsWith("[", StringComparison.Ordinal))
                continue;
            if (!DiagramHost.CanHandleFile(raw)) continue;

            var len = quoted ? end - i : raw.Length;
            var overlaps = false;
            foreach (var ex in existing)
            {
                if (i < ex.Start + ex.Length && i + len > ex.Start) { overlaps = true; break; }
            }
            if (!overlaps)
            {
                existing.Add(new(Path.GetFileName(raw), raw, i, len, KeepText: true));
                existing.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }
            i += Math.Max(0, len - 1);
        }
    }

    private void RenderLineWithMedia(
        string line,
        List<MarkdownImageRef> refs,
        Ink ink,
        int width,
        ImageCells? cell,
        bool allowMarkdown,
        bool allowMath,
        Func<string, ResolvedImage?>? resolveImage,
        MarkdownDocumentContext? docContext,
        IReadOnlyList<StyledSpan>? firstPrefix,
        IReadOnlyList<StyledSpan>? contPrefix,
        bool stripHardBreaks)
    {
        var textBuilder = new StringBuilder(line.Length);
        var literalFallbacks = new List<(string Text, Ink Ink)>();
        var audioCards = new List<AudioCardInfo>();
        var blocks = new List<ImageRaster>();
        var copied = 0;

        var rawPrefixCols = Math.Max(SpanListWidth(firstPrefix), SpanListWidth(contPrefix));
        var mediaPrefixCols = rawPrefixCols > 0 && rawPrefixCols < width - 2 ? rawPrefixCols : 0;
        var mediaWidth = Math.Max(1, width - mediaPrefixCols);

        foreach (var item in refs)
        {
            if (item.Start < copied) continue;
            textBuilder.Append(line, copied, item.Start - copied);

            if (MarkdownImages.IsAudioRef(item))
            {
                audioCards.Add(MarkdownImages.InspectAudio(item, _projectRoot));
                copied = item.Start + item.Length;
                continue;
            }

            var raster = GetEmbeddedMedia(item, mediaWidth, cell, resolveImage, out var loading, out var pluginNotice);
            if (item.KeepText)
            {
                textBuilder.Append(line, item.Start, item.Length);
                if (raster is not null) blocks.Add(raster);
                else if (pluginNotice is { Length: > 0 }) literalFallbacks.Add((pluginNotice, Ink.Info));
                else if (loading) literalFallbacks.Add(($"[图片加载中：{item.Target}]", Ink.Quiet));
            }
            else if (raster is not null)
            {
                blocks.Add(raster);
            }
            else if (pluginNotice is { Length: > 0 })
            {
                literalFallbacks.Add((pluginNotice, Ink.Info));
            }
            else if (loading)
            {
                literalFallbacks.Add(($"[图片加载中：{item.Target}]", Ink.Quiet));
            }
            else
            {
                literalFallbacks.Add((MarkdownImages.FormatFallback(item), Ink.Quiet));
            }
            copied = item.Start + item.Length;
        }
        textBuilder.Append(line, copied, line.Length - copied);

        var remaining = MarkdownImages.CollapseIncompleteDataUri(textBuilder.ToString());
        var hasProse = !string.IsNullOrWhiteSpace(remaining);
        if (hasProse)
        {
            if (allowMath && MayContainInlineMath(remaining) && MarkdownInline.HasMathOutsideCode(remaining))
            {
                RenderInlineMathAndProse(remaining, ink, width, cell, allowMarkdown, docContext, firstPrefix, contPrefix, stripHardBreaks);
            }
            else if (allowMarkdown)
            {
                var spans = MarkdownInline.FormatSpans(remaining, ink, docContext, stripHardBreaks);
                EmitWrappedSpans(spans, ink, width, firstPrefix, contPrefix);
            }
            else
            {
                Plain(remaining, ink, width);
            }
        }

        var hasPrefixRows = hasProse;
        foreach (var card in audioCards)
        {
            var cardFirst = mediaPrefixCols > 0
                ? (hasPrefixRows ? contPrefix : firstPrefix ?? contPrefix)
                : (hasProse ? null : firstPrefix);
            var cardCont = mediaPrefixCols > 0
                ? (contPrefix ?? firstPrefix)
                : (hasProse ? null : contPrefix);
            EmitAudioCard(card, width, cardFirst, cardCont);
            hasPrefixRows = true;
        }
        foreach (var (fallback, fbInk) in literalFallbacks)
        {
            if (mediaPrefixCols > 0)
            {
                EmitWrappedSpans([new StyledSpan(fallback, fbInk)], fbInk, width,
                    hasPrefixRows ? contPrefix : (firstPrefix ?? contPrefix), contPrefix ?? firstPrefix);
            }
            else
            {
                Plain(fallback, fbInk, width);
            }
            hasPrefixRows = true;
        }
        foreach (var raster in blocks)
        {
            AddImageRows(raster, hasPrefixRows ? contPrefix : (firstPrefix ?? contPrefix), contPrefix ?? firstPrefix);
            hasPrefixRows = true;
        }
    }

    private void EmitAudioCard(AudioCardInfo card, int width,
        IReadOnlyList<StyledSpan>? firstPrefix = null, IReadOnlyList<StyledSpan>? contPrefix = null)
    {
        var spans = new StyledSpan[]
        {
            new("♪ 音频", Ink.Info),
            new(" · ", Ink.ToolBorder),
            new(card.FileName, Ink.Assistant),
            new($" ({card.FormatLabel} · {card.Details})", Ink.Quiet)
        };
        EmitWrappedSpans(spans, Ink.Info, width, firstPrefix, contPrefix);
    }

    private void AddImageRows(
        ImageRaster raster,
        IReadOnlyList<StyledSpan>? firstRowPrefix = null,
        IReadOnlyList<StyledSpan>? nextRowPrefix = null)
    {
        var firstWidth = SpanListWidth(firstRowPrefix);
        var nextWidth = SpanListWidth(nextRowPrefix);
        if ((firstWidth == 0 && nextWidth == 0) || Math.Max(firstWidth, nextWidth) >= _width - 2)
        {
            foreach (var strip in raster.Strips)
            {
                if (strip.Length == 0) _rows.Add(new("", Ink.Plain));
                else _rows.Add(new("", Ink.Plain, [new ImageStrip(0, strip)]));
            }
            return;
        }

        var firstSpanList = firstWidth > 0 ? StyledSpanList.From(firstRowPrefix!) : null;
        var nextSpanList = nextWidth > 0 ? StyledSpanList.From(nextRowPrefix!) : null;
        for (var i = 0; i < raster.Strips.Count; i++)
        {
            var strip = raster.Strips[i];
            var spans = i == 0 ? (firstSpanList ?? nextSpanList) : (nextSpanList ?? firstSpanList);
            var text = spans?.Text ?? "";
            var indent = i == 0 ? (firstWidth > 0 ? firstWidth : nextWidth) : (nextWidth > 0 ? nextWidth : firstWidth);
            if (strip.Length == 0)
                _rows.Add(new(text, Ink.Plain, Spans: spans));
            else
                _rows.Add(new(text, Ink.Plain, [new ImageStrip(0, strip)], ImageIndent: indent, Spans: spans));
        }
    }

    private static int SpanListWidth(IReadOnlyList<StyledSpan>? spans)
    {
        if (spans is not { Count: > 0 }) return 0;
        var total = 0;
        for (var i = 0; i < spans.Count; i++)
            total += TerminalText.Width(spans[i].Text);
        return total;
    }

    private ImageRaster? GetEmbeddedMedia(
        MarkdownImageRef item,
        int width,
        ImageCells? cell,
        Func<string, ResolvedImage?>? resolveImage,
        out bool loading,
        out string? pluginNotice)
    {
        loading = false;
        pluginNotice = null;
        var target = item.Target;
        var monoNoGraphics = cell is null && string.Equals(_mathOptions.ColorMode, "mono", StringComparison.OrdinalIgnoreCase);

        // Route file paths claimed by active diagram extensions first.
        var pathOnly = StripQueryAndFragment(target);
        if (!MarkdownImages.IsDataUri(target) && !MarkdownImages.IsRemoteUrl(target) && DiagramHost.CanHandleFile(pathOnly))
        {
            ComputeTargetCells(item.WidthPx, item.HeightPx, width, cell, defaultMaxRows: 18, out var plugCols, out var plugRows);
            var localPath = TryResolveLocalFilePath(pathOnly);
            var plugRes = localPath is not null && File.Exists(localPath)
                ? DiagramHost.RenderFile(localPath, plugCols, cell, isDark: _mathOptions.IsDark, maxRows: plugRows)
                : resolveImage?.Invoke(target) is { } resolvedBytes
                    ? DiagramHost.RenderFileBytes(resolvedBytes.Bytes, pathOnly, plugCols, cell, isDark: _mathOptions.IsDark, maxRows: plugRows)
                    : DiagramHost.RenderFile(localPath ?? pathOnly, plugCols, cell, isDark: _mathOptions.IsDark, maxRows: plugRows);

            if (plugRes.Status == DiagramHostStatus.Rendered && plugRes.Raster is not null && !monoNoGraphics)
                return plugRes.Raster;
            if (plugRes.Status == DiagramHostStatus.RenderFailed)
            {
                pluginNotice = plugRes.Notice;
                return null;
            }
        }

        if (monoNoGraphics) return null;

        var cacheKey = new ImageCacheKey(target, item.WidthPx, item.HeightPx);
        if (_embeddedImages.TryGetValue(cacheKey, out var cached))
        {
            if (cached is not null) return cached;
            if (!MarkdownImages.IsRemoteUrl(target)) return null;
        }
        if (_embeddedImages.Count >= MaxCachedImages) return null;

        ComputeTargetCells(item.WidthPx, item.HeightPx, width, cell, defaultMaxRows: 16, out var effCols, out var effMaxRows);

        ImageRaster? raster = null;
        if (MarkdownImages.IsDataUri(target))
        {
            if (MarkdownImages.TryDecodeDataUri(target, out var mime, out var bytes))
                raster = RasterizeImage(bytes, mime, effCols, cell, effMaxRows, item.WidthPx, item.HeightPx, _mathOptions.IsDark);
        }
        else if (resolveImage is not null)
        {
            var resolved = resolveImage(target);
            if (resolved is not null)
            {
                raster = RasterizeImage(resolved.Bytes, resolved.MimeType, effCols, cell, effMaxRows,
                    item.WidthPx, item.HeightPx, _mathOptions.IsDark,
                    predecoded: resolved.MimeType == "image/svg+xml" ? null : resolved.Decoded);
            }
            else if (MarkdownImages.IsRemoteUrl(target) && RemoteImageCache.IsLoading(target))
            {
                loading = true;
                _sawLoadingImageInPass = true;
                return null;
            }
        }
        else if (TryResolveLocalFilePath(pathOnly) is { } directFile && File.Exists(directFile))
        {
            try
            {
                var bytes = File.ReadAllBytes(directFile);
                raster = RasterizeImage(bytes, null, effCols, cell, effMaxRows, item.WidthPx, item.HeightPx, _mathOptions.IsDark);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        _embeddedImages[cacheKey] = raster;
        return raster;
    }

    private string? TryResolveLocalFilePath(string rawTarget)
    {
        if (string.IsNullOrWhiteSpace(rawTarget)) return null;
        var cleaned = rawTarget.Trim();
        if (cleaned.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(cleaned, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
        {
            cleaned = fileUri.LocalPath;
        }
        try
        {
            if (Path.IsPathRooted(cleaned)) return Path.GetFullPath(cleaned);
            if (!string.IsNullOrWhiteSpace(_projectRoot))
                return Path.GetFullPath(Path.Combine(_projectRoot, cleaned));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return null;
    }

    private static string StripQueryAndFragment(string target)
    {
        var idx = target.IndexOfAny(['?', '#']);
        return idx >= 0 ? target[..idx] : target;
    }

    private static void ComputeTargetCells(
        int? widthPx,
        int? heightPx,
        int availableColumns,
        ImageCells? cell,
        int defaultMaxRows,
        out int effectiveColumns,
        out int effectiveMaxRows)
    {
        var cellW = cell?.Width ?? 8;
        var cellH = cell?.Height ?? 16;

        effectiveColumns = widthPx is { } w && w > 0
            ? Math.Clamp((w + cellW - 1) / cellW, cell is null ? Math.Min(2, availableColumns) : 1, availableColumns)
            : availableColumns;

        if (heightPx is { } h && h > 0)
        {
            effectiveMaxRows = Math.Clamp((h + cellH - 1) / cellH, 1, cell is null ? 28 : 48);
        }
        else if (widthPx is { } wOnly && wOnly > 0)
        {
            effectiveMaxRows = cell is null ? 24 : 32;
        }
        else
        {
            effectiveMaxRows = cell is null ? Math.Min(defaultMaxRows, 14) : defaultMaxRows;
        }
    }

    private ImageRaster? GetAttachedImage(TuiImage item, int width, ImageCells? cell)
    {
        if (_attachedImages.TryGetValue(item, out var cached)) return cached;
        if (_attachedImages.Count >= MaxCachedImages) return null;

        var bytes = item.Bytes ?? item.LoadBytes?.Invoke();
        var raster = bytes is { Length: > 0 }
            ? RasterizeImage(bytes, item.MimeType, width, cell, item.MaxRows, null, null, _mathOptions.IsDark)
            : null;
        _attachedImages[item] = raster;
        return raster;
    }

    private static ImageRaster? RasterizeImage(
        ReadOnlySpan<byte> bytes,
        string? mime,
        int width,
        ImageCells? cell,
        int maxRows,
        int? explicitWidthPx = null,
        int? explicitHeightPx = null,
        bool isDark = true,
        DecodedImage? predecoded = null)
    {
        if (explicitWidthPx is not null || explicitHeightPx is not null)
        {
            var cellW = cell?.Width ?? 8;
            var cellH = cell?.Height ?? 16;
            var maxW = Math.Min(ImageRaster.MaxDisplayWidth, width * cellW);
            var maxH = Math.Min(ImageRaster.MaxDisplayHeight, maxRows * cellH);
            var decoded = predecoded ?? ImageDecoder.TryDecode(bytes, mime, Math.Max(maxW, explicitWidthPx ?? maxW), Math.Max(maxH, explicitHeightPx ?? maxH));
            if (decoded is not null && decoded.Width > 0 && decoded.Height > 0)
            {
                int targetW, targetH;
                if (explicitWidthPx is { } ew && explicitHeightPx is { } eh)
                {
                    targetW = Math.Clamp(ew, 1, maxW);
                    targetH = Math.Clamp(eh, 1, maxH);
                }
                else if (explicitWidthPx is { } wOnly)
                {
                    targetW = Math.Clamp(wOnly, 1, maxW);
                    targetH = Math.Clamp((int)Math.Round(decoded.Height * ((double)targetW / decoded.Width)), 1, maxH);
                }
                else
                {
                    targetH = Math.Clamp(explicitHeightPx!.Value, 1, maxH);
                    targetW = Math.Clamp((int)Math.Round(decoded.Width * ((double)targetH / decoded.Height)), 1, maxW);
                }

                if (targetW != decoded.Width || targetH != decoded.Height)
                    predecoded = ResizeDecodedImage(decoded, targetW, targetH) ?? decoded;
                else
                    predecoded = decoded;
            }
        }

        var bgRgb = isDark ? FormulaRaster.DefaultDarkBackground : FormulaRaster.DefaultLightBackground;
        return cell is { } pixels
            ? ImageRaster.Create(bytes, mime, width, pixels, maxRows, predecoded)
            : ImageRaster.CreateHalfBlock(bytes, mime, width, Math.Min(maxRows, 28), backgroundRgb: bgRgb, predecoded: predecoded);
    }

    private static DecodedImage? ResizeDecodedImage(DecodedImage src, int dstW, int dstH)
    {
        try
        {
            using var bitmap = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            var ptr = bitmap.GetPixels();
            if (ptr == nint.Zero) return null;
            System.Runtime.InteropServices.Marshal.Copy(src.Rgba, 0, ptr, src.Rgba.Length);
            using var resized = bitmap.Resize(new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Unpremul), SKFilterQuality.High);
            if (resized is null) return null;
            var outBytes = new byte[dstW * dstH * 4];
            System.Runtime.InteropServices.Marshal.Copy(resized.GetPixels(), outBytes, 0, outBytes.Length);
            return new DecodedImage(outBytes, dstW, dstH, src.FormatLabel);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    // ─── Inline Math + Rich Prose Composition (Preserves Bold/Code/Links/Highlights/Swatches) ───

    private readonly record struct InlineSegment(IReadOnlyList<StyledSpan>? Spans, FormulaRaster? Image);

    private void RenderInlineMathAndProse(
        string line,
        Ink ink,
        int width,
        ImageCells? cell,
        bool allowMarkdown,
        MarkdownDocumentContext? docContext,
        IReadOnlyList<StyledSpan>? firstPrefix,
        IReadOnlyList<StyledSpan>? contPrefix,
        bool stripHardBreaks)
    {
        var segments = new List<InlineSegment>(8);
        var hasAnyImage = false;
        var literal = 0;
        var code = 0;
        var isTypstSyntax = string.Equals(_mathOptions.MathSyntax, "typst", StringComparison.OrdinalIgnoreCase);
        var monoNoGraphics = cell is null && string.Equals(_mathOptions.ColorMode, "mono", StringComparison.OrdinalIgnoreCase);
        var rawPrefixCols = Math.Max(SpanListWidth(firstPrefix), SpanListWidth(contPrefix));
        var mathPrefixCols = rawPrefixCols > 0 && rawPrefixCols < width - 2 ? rawPrefixCols : 0;
        var mathWidth = Math.Max(1, width - mathPrefixCols);

        void AppendProseSlice(int from, int to)
        {
            if (to <= from) return;
            var slice = line[from..to];
            IReadOnlyList<StyledSpan> spans = allowMarkdown
                ? MarkdownInline.FormatSpans(slice, ink, docContext, stripHardBreaks)
                : [new StyledSpan(slice, ink)];
            if (spans.Count > 0)
                segments.Add(new(spans, null));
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
            if (code != 0 || line[i] is not ('$' or '\\') || Escaped(line, i)) continue;
            var dollar = line[i] == '$';
            if (dollar)
            {
                if ((i > 0 && line[i - 1] == '$') || i + 1 >= line.Length || line[i + 1] == '$') continue;
                // In LaTeX syntax, $5 is a price when followed by whitespace; in Typst syntax, `$ a + b $` uses spaces!
                if (!isTypstSyntax && char.IsWhiteSpace(line[i + 1])) continue;
                if (isTypstSyntax && char.IsAsciiDigit(line[i + 1]) && !HasClosingTypstDollar(line, i + 1)) continue;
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
            if (Escaped(line, end)) continue;
            if (dollar)
            {
                if (!isTypstSyntax && char.IsWhiteSpace(line[end - 1])) continue;
                if (end + 1 < line.Length && (char.IsDigit(line[end + 1]) || line[end + 1] == '$')) continue;
            }

            var expr = line[offset..end].Trim();
            if (expr.Length == 0) continue;

            if (TryResolveInlineMath(expr, dollar && isTypstSyntax, ink, mathWidth, cell, monoNoGraphics,
                out var mathSpans, out var mathImage))
            {
                AppendProseSlice(literal, i);
                if (mathImage is not null)
                {
                    segments.Add(new(null, mathImage));
                    hasAnyImage = true;
                }
                else if (mathSpans is { Count: > 0 })
                {
                    segments.Add(new(mathSpans, null));
                }
                literal = end + close.Length;
                i = end + close.Length - 1;
            }
        }

        AppendProseSlice(literal, line.Length);

        if (!hasAnyImage)
        {
            var combined = new List<StyledSpan>(segments.Count * 2);
            foreach (var seg in segments)
            {
                if (seg.Spans is { Count: > 0 } sp) combined.AddRange(sp);
            }
            EmitWrappedSpans(combined, ink, width, firstPrefix, contPrefix);
            return;
        }

        EmitMixedSpansAndFormulas(segments, ink, width, firstPrefix, contPrefix);
    }

    private static bool HasClosingTypstDollar(string line, int afterOpen)
    {
        var close = line.IndexOf('$', afterOpen);
        return close > afterOpen;
    }

    private bool TryResolveInlineMath(
        string expr,
        bool useTypstSyntax,
        Ink ink,
        int width,
        ImageCells? cell,
        bool monoNoGraphics,
        out IReadOnlyList<StyledSpan>? spans,
        out FormulaRaster? image)
    {
        spans = null;
        image = null;

        if (useTypstSyntax)
        {
            if (cell is not null && !monoNoGraphics)
            {
                TypstRaster.TryRenderMath(expr, display: false, width, cell, _mathOptions, out var typstImg, out var typstUni, out _);
                if (typstImg is not null && typstImg.Strips.Count > 0)
                {
                    image = typstImg;
                    return true;
                }
                if (!string.IsNullOrEmpty(typstUni))
                {
                    spans = [new StyledSpan(typstUni, ink)];
                    return true;
                }
                return false;
            }
            else
            {
                // When cell == null or typst binary is unavailable, crisp inline Unicode fallback keeps single-line flow clean;
                // still probe Typst binary when InlineMode == "sixel" if half-block was explicitly requested.
                if (!monoNoGraphics && string.Equals(_mathOptions.InlineMode, "sixel", StringComparison.OrdinalIgnoreCase))
                {
                    TypstRaster.TryRenderMath(expr, display: false, width, null, _mathOptions, out var hbImg, out _, out _);
                    if (hbImg is not null && hbImg.Strips.Count > 0)
                    {
                        image = hbImg;
                        return true;
                    }
                }
                var uni = UnicodeMath.FormatTypstFallback(expr);
                if (!string.IsNullOrEmpty(uni))
                {
                    spans = [new StyledSpan(uni, ink)];
                    return true;
                }
                return false;
            }
        }

        // LaTeX inline math ($...$ or \(...\)): honor InlineMathMode ("auto" | "unicode" | "sixel")
        expr = LatexPreprocessor.ExpandMacros(expr);
        var mode = (_mathOptions.InlineMode ?? "auto").Trim().ToLowerInvariant();
        if (monoNoGraphics) return false;

        if (mode == "unicode")
        {
            if (HasUnsupportedLatexCommand(expr)) return false;
            var uniSpans = UnicodeMath.FormatSpans(expr, ink, _mathOptions.IsDark);
            if (uniSpans.Count == 0) return false;
            spans = uniSpans;
            return true;
        }

        if (mode == "sixel")
        {
            if (cell is not null)
            {
                var sixelImg = GetUnifiedFormula(expr, display: false, width, cell, _mathOptions, "");
                if (sixelImg is not null && sixelImg.Strips.Count > 0)
                {
                    image = sixelImg;
                    return true;
                }
                return false;
            }
            if (HasUnsupportedLatexCommand(expr)) return false;
            var fallbackSpans = UnicodeMath.FormatSpans(expr, ink, _mathOptions.IsDark);
            if (fallbackSpans.Count == 0) return false;
            spans = fallbackSpans;
            return true;
        }

        // Default "auto": crisp Unicode when cell is null or expression renders crisply single-line; else HD SIXEL!
        if (cell is null || UnicodeMath.CanRenderCrispInline(expr))
        {
            if (cell is null && HasUnsupportedLatexCommand(expr)) return false;
            var crispSpans = UnicodeMath.FormatSpans(expr, ink, _mathOptions.IsDark);
            if (crispSpans.Count > 0)
            {
                spans = crispSpans;
                return true;
            }
        }

        if (cell is not null)
        {
            var autoImg = GetUnifiedFormula(expr, display: false, width, cell, _mathOptions, "");
            if (autoImg is not null && autoImg.Strips.Count > 0)
            {
                image = autoImg;
                return true;
            }
        }
        return false;
    }

    private static bool HasUnsupportedLatexCommand(string latex)
    {
        if (latex.Length > FormulaRaster.MaxSourceLength) return true;
        // If UnicodeMath.Format still leaves a raw '\command' token (unknown command), keep original $...$ intact.
        var formatted = UnicodeMath.Format(latex);
        for (var i = 0; i < formatted.Length - 1; i++)
        {
            if (formatted[i] == '\\' && char.IsAsciiLetter(formatted[i + 1]))
                return true;
        }
        return false;
    }

    private void EmitMixedSpansAndFormulas(
        List<InlineSegment> segments,
        Ink ink,
        int width,
        IReadOnlyList<StyledSpan>? firstPrefix,
        IReadOnlyList<StyledSpan>? contPrefix)
    {
        var rowText = new StringBuilder();
        var rowSpans = new List<StyledSpan>();
        var rowImages = new List<PlacedFormula>();
        var column = 0;
        var isFirstRow = true;

        void StartRowIfNeeded()
        {
            if (column > 0 || rowText.Length > 0) return;
            var pref = isFirstRow ? firstPrefix : contPrefix;
            if (pref is { Count: > 0 })
            {
                foreach (var p in pref)
                {
                    if (p.Text.Length == 0) continue;
                    rowText.Append(p.Text);
                    AppendMergedSpan(rowSpans, p);
                    column += TerminalText.Width(p.Text);
                }
            }
        }

        void Flush(bool forceEmpty = false)
        {
            if (!forceEmpty && rowText.Length == 0 && rowImages.Count == 0) return;
            var text = rowText.ToString();
            var spanList = rowSpans.Count > 0 ? StyledSpanList.From(rowSpans) : null;
            if (rowImages.Count == 0)
            {
                _rows.Add(new(text, ink, Spans: spanList));
            }
            else
            {
                var height = rowImages.Max(p => p.Image.Strips.Count);
                var mid = (height - 1) / 2;
                var railPrefix = height > 1 ? contPrefix : null;
                var railWidth = SpanListWidth(railPrefix);
                if (railWidth >= width - 2) railPrefix = null;
                var railSpans = railPrefix is { Count: > 0 } && railWidth > 0 ? StyledSpanList.From(railPrefix) : null;
                var railText = railSpans?.Text ?? "";
                for (var r = 0; r < height; r++)
                {
                    var strips = new List<ImageStrip>(rowImages.Count);
                    foreach (var item in rowImages)
                    {
                        var idx = r - (height - item.Image.Strips.Count) / 2;
                        if ((uint)idx < (uint)item.Image.Strips.Count && item.Image.Strips[idx].Length > 0)
                            strips.Add(new(item.Column, item.Image.Strips[idx]));
                    }
                    _rows.Add(r == mid
                        ? new(text, ink, strips, Spans: spanList)
                        : new(railText, ink, strips, Spans: railSpans));
                }
            }
            rowText.Clear();
            rowSpans.Clear();
            rowImages.Clear();
            column = 0;
            isFirstRow = false;
        }

        foreach (var seg in segments)
        {
            if (seg.Image is { } img)
            {
                StartRowIfNeeded();
                if (column > 0 && column + img.Columns > width)
                {
                    Flush();
                    StartRowIfNeeded();
                }
                rowImages.Add(new(column, img));
                var pad = new string(' ', img.Columns);
                rowText.Append(pad);
                AppendMergedSpan(rowSpans, new StyledSpan(pad, ink));
                column += img.Columns;
                continue;
            }

            if (seg.Spans is not { Count: > 0 } spans) continue;
            foreach (var span in spans)
            {
                foreach (var glyph in span.Text.EnumerateRunes())
                {
                    if (glyph.Value == '\n')
                    {
                        StartRowIfNeeded();
                        Flush(forceEmpty: true);
                        continue;
                    }
                    StartRowIfNeeded();
                    var gStr = glyph.ToString();
                    var cells = TerminalText.GlyphWidth(gStr);
                    if (column > 0 && column + cells > width)
                    {
                        Flush();
                        StartRowIfNeeded();
                    }
                    if (cells > width)
                    {
                        rowText.Append('…');
                        AppendMergedSpan(rowSpans, span with { Text = "…" });
                        column++;
                    }
                    else
                    {
                        rowText.Append(gStr);
                        AppendMergedSpan(rowSpans, span with { Text = gStr });
                        column += cells;
                    }
                }
            }
        }

        Flush(forceEmpty: isFirstRow);
    }

    private static void AppendMergedSpan(List<StyledSpan> list, StyledSpan next)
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

    private void EmitWrappedSpans(
        IReadOnlyList<StyledSpan> spans,
        Ink baseInk,
        int width,
        IReadOnlyList<StyledSpan>? firstPrefix = null,
        IReadOnlyList<StyledSpan>? contPrefix = null)
    {
        if (firstPrefix is { Count: > 0 } || contPrefix is { Count: > 0 })
        {
            foreach (var row in StyledText.WrapWithPrefix(spans, width, firstPrefix ?? [], contPrefix ?? firstPrefix ?? []))
                _rows.Add(new(row.Text, baseInk, Spans: row.Spans));
            return;
        }
        AddStyledWrapped(spans, baseInk, width);
    }

    // ─── Upgraded Markdown Block Renderers (Parity with MarkdownLines) ────────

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

    private static DocumentScan ScanDocument(IReadOnlyList<MarkdownLines.SourceLine> lines, MarkdownRenderOptions options)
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
        if (MarkdownLines.TryFrontMatter(lines, out var fmEnd)) startLine = fmEnd + 1;

        var fence = default(MarkdownLines.Fence);
        var scanInList = false;
        for (var i = startLine; i < lines.Count; i++)
        {
            var text = lines[i].Text;
            var before = fence;
            var ink = MarkdownLines.Classify(text, ref fence);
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

            if (ink == Ink.Heading && MarkdownLines.TryHeading(text, out var hDepth, out var hText))
            {
                headings ??= [];
                var num = headingCounters is not null ? NextHeadingNumber(headingCounters, hDepth) : null;
                headings.Add(new(hDepth, hText, num));
            }
            else if (MarkdownLines.TrySetext(lines, i, out var sText, out var sDepth))
            {
                headings ??= [];
                var num = headingCounters is not null ? NextHeadingNumber(headingCounters, sDepth) : null;
                headings.Add(new(sDepth, sText, num));
                i++;
                continue;
            }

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
                    fnEntries.Add((nextNum++, body));
            }
            foreach (var id in fnDefOrder)
            {
                if (fnRawDefs.TryGetValue(id, out var body) && fnNumbers.TryAdd(id, nextNum))
                    fnEntries.Add((nextNum++, body));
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

    private static void SuppressAdjacentBlankLines(IReadOnlyList<MarkdownLines.SourceLine> lines, HashSet<int> suppressed)
    {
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

    private void RenderFrontMatter(IReadOnlyList<MarkdownLines.SourceLine> lines, int first, int last, int width)
    {
        var boxWidth = Math.Min(width, 72);
        var title = " Metadata ";
        if (boxWidth >= 16)
        {
            var rightDashes = Math.Max(1, boxWidth - 4 - TerminalText.Width(title));
            var top = "╭─" + title + new string('─', rightDashes) + "╮";
            _rows.Add(new(TerminalText.Clip(top, width), Ink.ToolBorder,
                Spans: StyledSpanList.From([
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
                _rows.Add(new(row.Text, Ink.Assistant, Spans: row.Spans));
        }

        if (boxWidth >= 16)
        {
            var bottom = "╰" + new string('─', Math.Max(1, boxWidth - 2)) + "╯";
            _rows.Add(new(TerminalText.Clip(bottom, width), Ink.ToolBorder));
        }
    }

    private static bool IsYamlKey(ReadOnlySpan<char> key)
    {
        if (key.IsEmpty || !(char.IsAsciiLetter(key[0]) || key[0] == '_')) return false;
        for (var i = 1; i < key.Length; i++)
            if (!(char.IsAsciiLetterOrDigit(key[i]) || key[i] is '_' or '-' or '.')) return false;
        return true;
    }

    private void RenderHeading(
        string content,
        int depth,
        int[]? counters,
        MarkdownDocumentContext? context,
        int width,
        ImageCells? cell,
        bool allowMath,
        Func<string, ResolvedImage?>? resolveImage)
    {
        var numPrefix = counters is not null ? NextHeadingNumber(counters, depth) : null;
        var full = string.IsNullOrEmpty(numPrefix) ? content : numPrefix + content;
        var hInk = MarkdownLines.HeadingInk(depth);
        if (allowMath && MayContainInlineMath(full) && MarkdownInline.HasMathOutsideCode(full))
        {
            var beforeCount = _rows.Count;
            RenderInlineMathAndProse(full, hInk, width, cell, allowMarkdown: true, context, null, null, stripHardBreaks: true);
            for (var k = beforeCount; k < _rows.Count; k++)
                _rows[k] = _rows[k] with { Ink = Ink.Heading };
            return;
        }
        var spans = MarkdownLines.FormatHeadingSpans(content, depth, numPrefix, context);
        AddStyledWrapped(spans, Ink.Heading, width);
    }

    private static string NextHeadingNumber(int[] counters, int depth)
    {
        var idx = Math.Clamp(depth, 1, 6) - 1;
        counters[idx]++;
        for (var k = idx + 1; k < counters.Length; k++) counters[k] = 0;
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
                _rows.Add(new(row.Text, _baseInk, Spans: row.Spans));
        }
    }

    private static string AlertIcon(MarkdownLines.AlertKind kind) => kind switch
    {
        MarkdownLines.AlertKind.Note => "ⓘ",
        MarkdownLines.AlertKind.Tip => "💡",
        MarkdownLines.AlertKind.Important => "❗",
        MarkdownLines.AlertKind.Warning => "⚠",
        MarkdownLines.AlertKind.Caution => "⛔",
        _ => "│"
    };

    private void RenderQuoteLine(
        string indent,
        int depth,
        string body,
        ref MarkdownLines.AlertKind activeAlert,
        MarkdownDocumentContext? context,
        int width,
        ImageCells? cell,
        bool allowMath,
        Func<string, ResolvedImage?>? resolveImage)
    {
        if (depth == 1 && MarkdownLines.TryParseAlertHeader(body, out var alertKind, out var alertTitle))
        {
            activeAlert = alertKind;
            var aInk = MarkdownLines.AlertInk(alertKind);
            var rail = new StyledSpan[] { new(indent + "┃ ", aInk) };
            var header = new StyledSpan[] { new(AlertIcon(alertKind) + " " + alertTitle, aInk) };
            foreach (var row in StyledText.WrapWithPrefix(header, width, rail, rail))
                _rows.Add(new(row.Text, aInk, Spans: row.Spans));
            return;
        }

        if (activeAlert != MarkdownLines.AlertKind.None && depth == 1)
        {
            var aInk = MarkdownLines.AlertInk(activeAlert);
            var rail = new StyledSpan[] { new(indent + "┃ ", aInk) };
            RenderProseLine(body, Ink.Quote, width, cell, allowMarkdown: true, allowMath, resolveImage,
                context, firstPrefix: rail, contPrefix: rail, stripHardBreaks: true);
            return;
        }

        var railBuilder = new StringBuilder(indent.Length + depth * 2);
        railBuilder.Append(indent);
        for (var d = 0; d < depth; d++) railBuilder.Append("│ ");
        var railSpan = new StyledSpan[] { new(railBuilder.ToString(), Ink.QuoteBar) };
        RenderProseLine(body, Ink.Quote, width, cell, allowMarkdown: true, allowMath, resolveImage,
            context, firstPrefix: railSpan, contPrefix: railSpan, stripHardBreaks: true);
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

    private void RenderListItem(
        ListItemInfo item,
        Dictionary<int, int> orderedCounters,
        MarkdownDocumentContext? context,
        int width,
        Ink baseInk,
        ImageCells? cell,
        bool allowMath,
        Func<string, ResolvedImage?>? resolveImage)
    {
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

        var leadWidth = TerminalText.Width(lead);
        var hang = new string(' ', leadWidth);
        var firstPrefix = new StyledSpan[] { new(lead, baseInk) };
        var contPrefix = new StyledSpan[] { new(hang, baseInk) };

        RenderProseLine(item.Body, baseInk, width, cell, allowMarkdown: true, allowMath, resolveImage,
            context, firstPrefix, contPrefix);
    }

    private void RenderFenceLine(string line, MarkdownLines.Fence before, MarkdownLines.Fence after, int width)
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
                _rows.Add(new(spans.Text, Ink.CodeFence, Spans: spans));
                return;
            }
            _rows.Add(new(TerminalText.Clip(badge.Trim(), width), Ink.CodeFence));
            return;
        }
        Plain(line, Ink.CodeFence, width);
    }

    private void RenderCodeLine(string line, MarkdownLines.Fence fence, int lineNumber, MarkdownRenderOptions options, int width)
    {
        IReadOnlyList<StyledSpan> codeSpans = fence.Count != 0 && fence.Language.Length != 0
            ? SyntaxHighlighter.Highlight(line, fence.Language)
            : line.Length > 0 ? [new StyledSpan(line, Ink.Code)] : [];

        var hasCodeUrl = false;
        if (fence.Count > 0 && codeSpans.Count > 0 && MarkdownLinks.MayContainUrl(line))
        {
            var linked = MarkdownLines.AttachCodeUrls(codeSpans);
            if (!ReferenceEquals(linked, codeSpans))
            {
                codeSpans = linked;
                hasCodeUrl = true;
            }
        }

        var highlighted = fence.Count > 0 && IsLineHighlighted(fence.HighlightSpec, lineNumber);
        var showLineNumbers = fence.Count > 0 && options.CodeLineNumbers && width >= 20;

        if (showLineNumbers)
        {
            var numText = lineNumber < 100
                ? lineNumber.ToString(CultureInfo.InvariantCulture).PadLeft(2)
                : lineNumber.ToString(CultureInfo.InvariantCulture);
            var blankText = new string(' ', numText.Length);
            var gutterInk = highlighted ? Ink.CodeHighlight : Ink.CodeLineNumber;
            var sep = highlighted ? " ▎ " : " ▏ ";
            var firstPrefix = new StyledSpan[] { new(numText + sep, gutterInk) };
            var contPrefix = new StyledSpan[] { new(blankText + sep, gutterInk) };
            foreach (var row in StyledText.WrapWithPrefix(codeSpans, width, firstPrefix, contPrefix))
                _rows.Add(new(row.Text, Ink.Code, Spans: row.Spans));
            return;
        }

        if (highlighted)
        {
            var marker = new StyledSpan[] { new("▎ ", Ink.CodeHighlight) };
            foreach (var row in StyledText.WrapWithPrefix(codeSpans, width, marker, marker))
                _rows.Add(new(row.Text, Ink.Code, Spans: row.Spans));
            return;
        }

        if ((fence.Count != 0 && fence.Language.Length != 0) || hasCodeUrl)
            AddStyledWrapped(codeSpans, Ink.Code, width);
        else
            Plain(line, Ink.Code, width);
    }

    private static bool IsLineHighlighted(string highlightSpec, int lineNumber)
    {
        if (string.IsNullOrEmpty(highlightSpec) || lineNumber <= 0) return false;
        var set = MarkdownLines.ParseLineHighlightSpec(highlightSpec);
        return set is not null && set.Contains(lineNumber);
    }

    private bool TryAppendTable(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int start,
        int width,
        Ink baseInk,
        MarkdownDocumentContext? docContext,
        out int next)
    {
        _tableScratch.Clear();
        if (!MarkdownTable.TryFormat(lines, start, width, _tableScratch, out next, docContext, _allowMath, _mathOptions, baseInk))
            return false;
        for (var k = 0; k < _tableScratch.Count; k++)
        {
            var row = _tableScratch[k];
            _rows.Add(new(row.Text, row.Ink == Ink.Plain ? baseInk : row.Ink, Spans: row.Spans));
        }
        return true;
    }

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

    private bool TryDefinitionList(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int start,
        HashSet<int>? suppressed,
        MarkdownDocumentContext? context,
        int width,
        out int next)
    {
        next = start;
        if (start + 1 >= lines.Count || !lines[start].Complete) return false;
        var term = lines[start].Text;
        if (string.IsNullOrWhiteSpace(term)) return false;
        if (IsQuoteLine(term) || MarkdownLines.IsRule(term) || MarkdownLines.TryHeading(term, out _, out _) ||
            TryParseListItem(term, out _) || IsDefinitionLine(term, out _))
            return false;
        if (suppressed is not null && suppressed.Contains(start + 1)) return false;
        if (!IsDefinitionLine(lines[start + 1].Text, out _)) return false;

        var termSpans = MarkdownInline.FormatSpans(term.Trim(), Ink.MarkdownStrong, context, stripHardBreaks: true);
        AddStyledWrapped(termSpans, Ink.MarkdownStrong, width);

        var i = start + 1;
        var firstPrefix = new StyledSpan[] { new("  ▸ ", Ink.Quiet) };
        var contPrefix = new StyledSpan[] { new("    ", _baseInk) };
        while (i < lines.Count && (suppressed is null || !suppressed.Contains(i)) &&
               IsDefinitionLine(lines[i].Text, out var defBody))
        {
            var defSpans = MarkdownInline.FormatSpans(defBody, _baseInk, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(defSpans, width, firstPrefix, contPrefix))
                _rows.Add(new(row.Text, _baseInk, Spans: row.Spans));
            i++;
        }
        next = i;
        return true;
    }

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
                _rows.Add(new(row.Text, Ink.Quiet, Spans: row.Spans));
        }
    }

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

    private void RenderAlignedParagraph(
        string body,
        ParagraphAlign align,
        MarkdownDocumentContext? context,
        Ink baseInk,
        int width)
    {
        var spans = MarkdownInline.FormatSpans(body, baseInk, context, stripHardBreaks: true);
        var wrapped = StyledText.Wrap(spans, width);
        for (var idx = 0; idx < wrapped.Count; idx++)
        {
            var row = wrapped[idx];
            var lineWidth = TerminalText.Width(row.Text);
            if (align == ParagraphAlign.Center && lineWidth < width)
                _rows.Add(PrependPadding(row, new string(' ', (width - lineWidth) / 2), baseInk));
            else if (align == ParagraphAlign.Right && lineWidth < width)
                _rows.Add(PrependPadding(row, new string(' ', width - lineWidth), baseInk));
            else if (align == ParagraphAlign.Justify && lineWidth < width)
                _rows.Add(JustifyRow(row, width, baseInk));
            else
                _rows.Add(new(row.Text, baseInk, Spans: row.Spans));
        }
    }

    private static ScreenRow PrependPadding(StyledLine line, string pad, Ink baseInk)
    {
        if (pad.Length == 0) return new(line.Text, baseInk, Spans: line.Spans);
        var spans = new List<StyledSpan>(line.Spans.Count + 1) { new(pad, baseInk) };
        spans.AddRange(line.Spans);
        return new(pad + line.Text, baseInk, Spans: StyledSpanList.From(spans));
    }

    private static ScreenRow JustifyRow(StyledLine line, int width, Ink baseInk)
    {
        var currentWidth = TerminalText.Width(line.Text);
        var extra = width - currentWidth;
        if (extra <= 0) return new(line.Text, baseInk, Spans: line.Spans);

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
        if (gaps.Count == 0) return new(line.Text, baseInk, Spans: line.Spans);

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
        return new(full.ToString(), baseInk, Spans: StyledSpanList.From(newSpans));
    }

    private bool TryHtmlBlock(
        IReadOnlyList<MarkdownLines.SourceLine> lines,
        int start,
        out int next,
        MarkdownDocumentContext? context,
        int width)
    {
        next = start;
        var trimmed = lines[start].Text.Trim();
        if (trimmed.Length < 4 || trimmed[0] != '<') return false;

        if (MarkdownLines.TryExtractHtmlTagBlock(lines, start, "center", out var centerBody, out var centerNext, out _))
        {
            foreach (var part in centerBody.Split('\n'))
            {
                var lineText = part.Trim();
                if (lineText.Length == 0) _rows.Add(new("", _baseInk));
                else RenderAlignedParagraph(lineText, ParagraphAlign.Center, context, _baseInk, width);
            }
            next = centerNext;
            return true;
        }

        if (MarkdownLines.TryExtractHtmlTagBlock(lines, start, "blockquote", out var quoteBody, out var quoteNext, out _))
        {
            var alert = MarkdownLines.AlertKind.None;
            foreach (var part in quoteBody.Split('\n'))
                RenderQuoteLine("", 1, part.Trim(), ref alert, context, width, _cell, _allowMath, null);
            next = quoteNext;
            return true;
        }

        if (MarkdownLines.TryExtractHtmlTagBlock(lines, start, "details", out var detailsBody, out var detailsNext, out _))
        {
            var (summary, innerBody) = MarkdownLines.ParseDetailsContent(detailsBody);

            var headerPrefix = new StyledSpan[] { new("▾ ", Ink.Heading3) };
            var headerCont = new StyledSpan[] { new("  ", _baseInk) };
            var summarySpans = MarkdownInline.FormatSpans(summary, Ink.ToolTitle, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(summarySpans, width, headerPrefix, headerCont))
                _rows.Add(new(row.Text, Ink.ToolTitle, Spans: row.Spans));

            if (innerBody.Length > 0)
            {
                if (_recursionDepth < MaxDetailsRecursionDepth)
                {
                    var innerWidth = Math.Max(8, width - 2);
                    var nested = new RichRows(_recursionDepth + 1) { DiagramHost = DiagramHost };
                    nested.Project(innerBody, innerWidth, _cell, _allowMarkdown, _allowMath, _resolveImage,
                        attached: null, _baseInk, _markdownOptions, _mathOptions, _projectRoot);
                    foreach (var row in nested.Rows)
                        _rows.Add(PrefixDetailsRow(row, _baseInk));
                }
                else
                {
                    var bodyRail = new StyledSpan[] { new("│ ", Ink.ToolBorder) };
                    foreach (var bodyLine in innerBody.Split('\n'))
                    {
                        var cleanLine = bodyLine.Trim();
                        if (cleanLine.Length == 0) continue;
                        var bodySpans = MarkdownInline.FormatSpans(cleanLine, _baseInk, context, stripHardBreaks: true);
                        foreach (var row in StyledText.WrapWithPrefix(bodySpans, width, bodyRail, bodyRail))
                            _rows.Add(new(row.Text, _baseInk, Spans: row.Spans));
                    }
                }
            }
            next = detailsNext;
            return true;
        }

        if (MarkdownLines.TryExtractHtmlTagBlock(lines, start, "ul", out var ulBody, out var ulNext, out _))
        {
            RenderHtmlList(ulBody, ordered: false, startNum: 1, context, width);
            next = ulNext;
            return true;
        }

        if (MarkdownLines.TryExtractHtmlTagBlock(lines, start, "ol", out var olBody, out var olNext, out var olOpenAttrs))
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

    private static ScreenRow PrefixDetailsRow(ScreenRow row, Ink baseInk)
    {
        var effInk = row.Ink == Ink.Plain ? baseInk : row.Ink;
        StyledSpanList spans;
        if (row.Spans is { Count: > 0 } existing && string.Equals(existing.Text, row.Text, StringComparison.Ordinal))
        {
            var prefixed = new List<StyledSpan>(existing.Count + 1) { new("│ ", Ink.ToolBorder) };
            prefixed.AddRange(existing);
            spans = StyledSpanList.From(prefixed);
        }
        else if (row.Text.Length > 0)
        {
            spans = StyledSpanList.From([new StyledSpan("│ ", Ink.ToolBorder), new StyledSpan(row.Text, effInk)]);
        }
        else
        {
            spans = StyledSpanList.From([new StyledSpan("│ ", Ink.ToolBorder)]);
        }

        return row with
        {
            Text = spans.Text,
            Ink = effInk,
            ImageIndent = row.ImageIndent + 2,
            Spans = spans
        };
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
            var spans = MarkdownInline.FormatSpans(content, _baseInk, context, stripHardBreaks: true);
            foreach (var row in StyledText.WrapWithPrefix(spans, width,
                [new StyledSpan(lead, _baseInk)], [new StyledSpan(hang, _baseInk)]))
            {
                _rows.Add(new(row.Text, _baseInk, Spans: row.Spans));
            }
        }
    }

    // ─── Attachments, Mermaid, & Low-Level Helpers ────────────────────────────

    internal void AppendAttached(IReadOnlyList<TuiImage>? attached, int width, ImageCells? cell)
    {
        if (attached is not { Count: > 0 }) return;
        var monoNoGraphics = cell is null &&
            string.Equals(_mathOptions.ColorMode, "mono", StringComparison.OrdinalIgnoreCase);
        if (monoNoGraphics)
        {
            if (!_source.Contains("[图片 × ", StringComparison.Ordinal))
            {
                foreach (var item in attached)
                    _rows.Add(new(TerminalText.Clip($"[图片：{item.Label}]", width), Ink.Quiet));
            }
            return;
        }
        foreach (var item in attached)
        {
            var raster = GetAttachedImage(item, width, cell);
            if (raster is not null) AddImageRows(raster);
            else _rows.Add(new(TerminalText.Clip($"[图片不可读：{item.Label}]", width), Ink.Quiet));
        }
    }

    private void RenderMermaidSource(string source, int width, string? openFence = null, string? closeFence = null)
    {
        if (MermaidDiagram.TryRender(source, width, out var diagram, out var reason))
        {
            foreach (var line in diagram)
                _rows.Add(new(TerminalText.Clip(line, width), Ink.Assistant));
            return;
        }

        _rows.Add(new(TerminalText.Clip("此 Mermaid 子集不支持 · " + reason, width), Ink.Error));
        if (openFence is not null) Plain(openFence, Ink.CodeFence, width);
        foreach (var line in source.Split('\n')) Plain(line, Ink.Code, width);
        if (closeFence is not null) Plain(closeFence, Ink.CodeFence, width);
    }

    private static Ink ClassifyFenceOnly(string line, ref MarkdownLines.Fence fence, Ink baseInk)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        var body = line.AsSpan(indent);
        if (indent <= 3 && !body.IsEmpty && body[0] is '`' or '~')
        {
            var ch = body[0];
            var size = 1;
            while (size < body.Length && body[size] == ch) size++;
            if (fence.Count == 0 && size >= 3 && (ch != '`' || !body[size..].Contains('`')))
            { fence = new(ch, size); return Ink.CodeFence; }
            if (fence.Marker == ch && size >= fence.Count && body[size..].Trim().IsEmpty)
            { fence = default; return Ink.CodeFence; }
        }
        return fence.Count > 0 ? Ink.Code : baseInk;
    }

    private static bool MayContainInlineMath(string text) =>
        text.Contains('$') || text.Contains(@"\(", StringComparison.Ordinal);

    private void AddStyledWrapped(IReadOnlyList<StyledSpan> spans, Ink baseInk, int width)
    {
        foreach (var row in StyledText.Wrap(spans, width))
            _rows.Add(new(row.Text, baseInk, Spans: row.Spans));
    }

    private void Plain(string text, Ink ink, int width)
    {
        var wrapped = new List<TerminalText.Slice>();
        TerminalText.Wrap(text, width, 0, wrapped);
        foreach (var piece in wrapped) _rows.Add(new(piece.Text, ink));
    }

    private static bool Escaped(string text, int index)
    {
        var count = 0;
        while (index > 0 && text[--index] == '\\') count++;
        return (count & 1) != 0;
    }
}
