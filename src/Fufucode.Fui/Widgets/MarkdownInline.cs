using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Fufucode.Fui;

internal sealed record MarkdownRenderOptions(
    bool Typographer = false,
    bool NumberedHeadings = false,
    bool CodeLineNumbers = true)
{
    internal static readonly MarkdownRenderOptions Default = new();
}

internal sealed class MarkdownDocumentContext
{
    internal MarkdownRenderOptions Options { get; init; } = MarkdownRenderOptions.Default;
    internal IReadOnlyDictionary<string, string>? LinkDefinitions { get; init; }
    internal IReadOnlyDictionary<string, string>? Abbreviations { get; init; }
    internal IReadOnlyDictionary<string, int>? Footnotes { get; init; }
    internal HashSet<string>? ExpandedAbbreviations { get; init; }
}

internal readonly record struct MarkdownInlineResult(string Text, StyledSpanList? Spans);

/// <summary>
/// Model-friendly inline Markdown renderer aligned with OMP dialects and extended Markdown syntax.
/// Owns visible text and semantic/RGB spans together so raw markers never leak into the terminal
/// while links, color swatches, highlights, keycaps, emoji, and scripts preserve full fidelity.
/// </summary>
internal static partial class MarkdownInline
{
    private const int DefaultHighlightBg = 0xFDE047;
    private const int DefaultHighlightFg = 0x111827;

    private static readonly SearchValues<char> InlineMarkers = SearchValues.Create("\\`*_~[<&#+=^:");

    [GeneratedRegex(@"&(#\d+|#x[\da-f]+|[a-z]+);", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EntityRegex();

    // OMP prose hex swatch pattern: 6 hex digits, or 3 hex digits with at least one letter (avoids #123).
    [GeneratedRegex(@"(^|[^\w#&])(#(?:[\da-f]{6}|(?=[\da-f]{0,2}[a-f])[\da-f]{3}))(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProseHexRegex();

    [GeneratedRegex(@"^#(?:[\da-f]{6}|(?=[\da-f]{0,2}[a-f])[\da-f]{3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeHexRegex();

    private static readonly FrozenDictionary<string, string> NamedEntities =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["amp"] = "&",
            ["lt"] = "<",
            ["gt"] = ">",
            ["quot"] = "\"",
            ["apos"] = "'",
            ["nbsp"] = " ",
            ["copy"] = "©",
            ["reg"] = "®",
            ["trade"] = "™",
            ["mdash"] = "—",
            ["ndash"] = "–",
            ["hellip"] = "…",
            ["times"] = "×",
            ["divide"] = "÷",
            ["plusmn"] = "±",
            ["laquo"] = "«",
            ["raquo"] = "»",
            ["bull"] = "•",
            ["middot"] = "·",
            ["rarr"] = "→",
            ["larr"] = "←",
            ["uarr"] = "↑",
            ["darr"] = "↓",
            ["harr"] = "↔",
            ["sect"] = "§"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, int> NamedHighlightColors =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["red"] = 0xEF4444,
            ["rose"] = 0xF43F5E,
            ["pink"] = 0xEC4899,
            ["orange"] = 0xF97316,
            ["amber"] = 0xF59E0B,
            ["yellow"] = 0xFDE047,
            ["gold"] = 0xFACC15,
            ["lime"] = 0x84CC16,
            ["green"] = 0x22C55E,
            ["emerald"] = 0x10B981,
            ["mint"] = 0x34D399,
            ["teal"] = 0x14B8A6,
            ["cyan"] = 0x06B6D4,
            ["sky"] = 0x38BDF8,
            ["blue"] = 0x3B82F6,
            ["indigo"] = 0x6366F1,
            ["violet"] = 0x8B5CF6,
            ["purple"] = 0xA855F7,
            ["magenta"] = 0xD946EF,
            ["coral"] = 0xFB7185,
            ["gray"] = 0x94A3B8,
            ["grey"] = 0x94A3B8,
            ["slate"] = 0x64748B
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static MarkdownInlineResult Format(string source, Ink ink) =>
        Format(source, ink, context: null, stripHardBreaks: true);

    internal static MarkdownInlineResult Format(string source, Ink ink, MarkdownDocumentContext? context,
        bool stripHardBreaks = true)
    {
        source = TerminalText.Clean(source);
        if (stripHardBreaks) source = StripTrailingHardBreak(source);
        if (source.Length == 0) return new("", null);

        var hasTypographer = context?.Options.Typographer == true;
        var hasAbbr = context?.Abbreviations is { Count: > 0 };
        // Zero-allocation fast path for ordinary prose lines without inline markers, options, or bare URLs.
        if (!hasTypographer && !hasAbbr &&
            source.AsSpan().IndexOfAny(InlineMarkers) < 0 &&
            !MarkdownLinks.MayContainUrl(source))
            return new(source, null);

        var text = new StringBuilder(source.Length);
        var spans = new List<StyledSpan>();
        Parse(source, 0, source.Length, ink, null, null, null, context, text, spans);
        var visible = text.ToString();
        var linkSpans = MarkdownLinks.Annotate(visible, ink);
        if (linkSpans is null)
        {
            if (spans.Count == 0 ||
                (spans.Count == 1 && spans[0].Ink == ink && spans[0].Link is null &&
                 spans[0].FgRgb is null && spans[0].BgRgb is null))
                return new(visible, null);
            return new(visible, StyledSpanList.From(spans));
        }
        if (spans.Count == 0)
            return new(visible, StyledSpanList.From(linkSpans));

        var styles = new Ink[visible.Length];
        var targets = new string?[visible.Length];
        var fgRgbs = new int?[visible.Length];
        var bgRgbs = new int?[visible.Length];
        Fill(spans, styles, targets, fgRgbs, bgRgbs);
        FillLinks(linkSpans, styles, targets, fgRgbs, bgRgbs);
        return new(visible, StyledSpanList.From(Merge(visible, styles, targets, fgRgbs, bgRgbs)));
    }

    // Helper exposed for RichRows.InlineMath so prose runs around inline math preserve bold/italic/code/link/RGB styling.
    internal static IReadOnlyList<StyledSpan> FormatSpans(string source, Ink ink,
        MarkdownDocumentContext? context = null, bool stripHardBreaks = false)
    {
        var result = Format(source, ink, context, stripHardBreaks);
        if (result.Spans is { Count: > 0 } spans) return spans;
        if (result.Text.Length == 0) return [];
        return [new StyledSpan(result.Text, ink)];
    }

    internal static string Plain(string source, Ink ink = Ink.Plain) => Format(source, ink).Text;

    internal static string NormalizeRefKey(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return "";
        var sb = new StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace) { sb.Append(' '); prevSpace = true; }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    internal static string StripTrailingHardBreak(string source)
    {
        if (source.Length == 0) return source;
        // Strip trailing unescaped backslash hard break (`foo\`). Keep escaped literal (`foo\\`).
        if (source[^1] == '\\' && !IsEscaped(source, source.Length - 1))
            return source[..^1].TrimEnd(' ');
        // Strip CommonMark 2+ trailing spaces hard break while preserving a single trailing space.
        if (source.Length >= 2 && source[^1] == ' ' && source[^2] == ' ')
            return source.TrimEnd(' ');
        return source;
    }

    internal static string DecodeEntities(string text)
    {
        if (!text.Contains('&')) return text;
        return EntityRegex().Replace(text, static match =>
        {
            var body = match.Groups[1].Value;
            if (body[0] == '#')
            {
                var isHex = body.Length > 1 && body[1] is 'x' or 'X';
                var digits = isHex ? body.AsSpan(2) : body.AsSpan(1);
                var style = isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.None;
                if (int.TryParse(digits, style, CultureInfo.InvariantCulture, out var code) &&
                    code >= 0x20 && code != 0x7F && code <= 0x10FFFF &&
                    !(code is >= 0xD800 and <= 0xDFFF))
                {
                    return char.ConvertFromUtf32(code);
                }
                return match.Value;
            }
            return NamedEntities.TryGetValue(body, out var named) ? named : match.Value;
        });
    }

    private static void Parse(string source, int start, int end, Ink ink, string? link,
        int? fgRgb, int? bgRgb, MarkdownDocumentContext? context,
        StringBuilder output, List<StyledSpan> spans)
    {
        var literal = start;

        void Flush(int until)
        {
            if (until > literal) AddProse(source[literal..until], ink, link, fgRgb, bgRgb);
            literal = until;
        }

        void AddSpan(string value, Ink style, string? target, int? fg = null, int? bg = null)
        {
            if (value.Length == 0) return;
            if (spans.Count != 0)
            {
                var last = spans[^1];
                if (last.Ink == style && last.Link == target && last.FgRgb == fg && last.BgRgb == bg)
                {
                    spans[^1] = last with { Text = last.Text + value };
                    output.Append(value);
                    return;
                }
            }
            spans.Add(new(value, style, target, fg, bg));
            output.Append(value);
        }

        void AddProse(string raw, Ink style, string? target, int? fg, int? bg)
        {
            var decoded = DecodeEntities(raw);
            if (decoded.Length == 0) return;
            if (context?.Options.Typographer == true && target is null)
                decoded = ApplyTypographer(decoded);

            // Only swatch hex colors in prose when not already inside a custom-colored highlight chip.
            if (bg is null && decoded.Contains('#'))
            {
                EmitProseWithHexSwatches(decoded, style, target, fg, bg);
                return;
            }

            EmitProseWithAbbreviations(decoded, style, target, fg, bg);
        }

        void EmitProseWithHexSwatches(string text, Ink style, string? target, int? fg, int? bg)
        {
            var last = 0;
            foreach (Match match in ProseHexRegex().Matches(text))
            {
                var hexStart = match.Index + match.Groups[1].Length;
                var hex = match.Groups[2].Value;
                if (IsInsideUrlFragment(text, hexStart)) continue;
                if (hexStart > last)
                    EmitProseWithAbbreviations(text[last..hexStart], style, target, fg, bg);
                EmitHexSwatch(hex, style, target);
                last = hexStart + hex.Length;
            }
            if (last < text.Length)
                EmitProseWithAbbreviations(text[last..], style, target, fg, bg);
        }

        void EmitHexSwatch(string hex, Ink baseStyle, string? target)
        {
            var rgb = ParseHexRgb(hex);
            var contrast = ContrastForegroundRgb(rgb);
            AddSpan("■", Ink.Plain, target, fg: rgb, bg: null);
            AddSpan(" ", baseStyle, target, fg: fgRgb, bg: bgRgb);
            AddSpan(hex, Ink.Plain, target, fg: contrast, bg: rgb);
        }

        void EmitProseWithAbbreviations(string text, Ink style, string? target, int? fg, int? bg)
        {
            var abbrs = context?.Abbreviations;
            if (abbrs is not { Count: > 0 } || target is not null || fg is not null || bg is not null)
            {
                AddSpan(text, style, target, fg, bg);
                return;
            }

            var pos = 0;
            while (pos < text.Length)
            {
                var bestIdx = -1;
                string? bestKey = null;
                string? bestDef = null;
                foreach (var kv in abbrs)
                {
                    if (kv.Key.Length == 0) continue;
                    var searchFrom = pos;
                    while (searchFrom < text.Length)
                    {
                        var found = text.IndexOf(kv.Key, searchFrom, StringComparison.Ordinal);
                        if (found < 0) break;
                        if (IsWordBoundary(text, found, kv.Key.Length))
                        {
                            if (bestIdx < 0 || found < bestIdx || (found == bestIdx && kv.Key.Length > bestKey!.Length))
                            {
                                bestIdx = found;
                                bestKey = kv.Key;
                                bestDef = kv.Value;
                            }
                            break;
                        }
                        searchFrom = found + 1;
                    }
                }
                if (bestIdx < 0 || bestKey is null || bestDef is null)
                {
                    AddSpan(text[pos..], style, target, fg, bg);
                    return;
                }
                if (bestIdx > pos) AddSpan(text[pos..bestIdx], style, target, fg, bg);
                AddSpan(bestKey, Ink.MarkdownAbbr, target);
                var expanded = context!.ExpandedAbbreviations;
                if (expanded is null || expanded.Add(bestKey))
                    AddSpan(" (" + bestDef + ")", Ink.Quiet, target);
                pos = bestIdx + bestKey.Length;
            }
        }

        void EmitScript(string content, bool superscript)
        {
            if (content.Length == 0) return;
            var converted = superscript ? TryToSuperscript(content) : TryToSubscript(content);
            if (converted is not null)
                AddSpan(converted, Ink.MarkdownScript, link, fgRgb, bgRgb);
            else
                AddSpan(content, Ink.MarkdownScript, link, fgRgb, bgRgb);
        }

        void TrimTrailingSpacesBeforeBreak()
        {
            while (output.Length > 0 && output[^1] == ' ')
            {
                output.Length--;
                if (spans.Count > 0)
                {
                    var last = spans[^1];
                    if (last.Text.Length <= 1) spans.RemoveAt(spans.Count - 1);
                    else spans[^1] = last with { Text = last.Text[..^1] };
                }
            }
        }

        for (var i = start; i < end; i++)
        {
            var ch = source[i];

            // Backslash escape or hard break before '\n'
            if (ch == '\\' && i + 1 < end)
            {
                if (source[i + 1] == '\n')
                {
                    Flush(i);
                    TrimTrailingSpacesBeforeBreak();
                    AddSpan("\n", ink, link, fgRgb, bgRgb);
                    i++;
                    literal = i + 1;
                    continue;
                }
                if (IsMarkdownEscape(source[i + 1]))
                {
                    Flush(i);
                    AddSpan(source[i + 1].ToString(), ink, link, fgRgb, bgRgb);
                    i++;
                    literal = i + 1;
                    continue;
                }
            }

            // Inline code span
            if (ch == '`')
            {
                var marker = i;
                var size = 1;
                while (i + size < end && source[i + size] == '`') size++;
                var close = FindRun(source, i + size, end, size);
                if (close >= 0)
                {
                    Flush(marker);
                    var code = source[(i + size)..close];
                    if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && !code.AsSpan().IsWhiteSpace())
                        code = code[1..^1];
                    if (bgRgb is null && CodeHexRegex().IsMatch(code))
                        EmitHexSwatch(code, ink, link);
                    else
                        AddSpan(code, Ink.Code, link);
                    literal = close + size;
                    i = literal - 1;
                }
                else
                {
                    i += size - 1;
                }
                continue;
            }

            // Highlight ==text== or ==text #ff6b6b== / ==text red==
            if (ch == '=' && i + 1 < end && source[i + 1] == '=' && (i + 2 >= end || source[i + 2] != '='))
            {
                var contentStart = i + 2;
                if (contentStart < end && !char.IsWhiteSpace(source[contentStart]) && source[contentStart] != '=')
                {
                    var close = FindStrictDoubleDelimiter(source, contentStart, end, '=');
                    if (close > contentStart)
                    {
                        Flush(i);
                        var rawInner = source[contentStart..close];
                        var (bodyText, hFg, hBg) = ResolveHighlight(rawInner);
                        Parse(bodyText, 0, bodyText.Length, Ink.MarkdownHighlight, link, hFg, hBg, context, output, spans);
                        literal = close + 2;
                        i = literal - 1;
                        continue;
                    }
                }
            }

            // Underline ++text++
            if (ch == '+' && i + 1 < end && source[i + 1] == '+' && (i + 2 >= end || source[i + 2] != '+'))
            {
                var contentStart = i + 2;
                if (contentStart < end && !char.IsWhiteSpace(source[contentStart]) && source[contentStart] != '+')
                {
                    var close = FindStrictDoubleDelimiter(source, contentStart, end, '+');
                    if (close > contentStart)
                    {
                        Flush(i);
                        Parse(source, contentStart, close, Ink.MarkdownUnderline, link, fgRgb, bgRgb, context, output, spans);
                        literal = close + 2;
                        i = literal - 1;
                        continue;
                    }
                }
            }

            // Strikethrough ~~text~~ (strictly double tilde) and subscript ~sub~ (strictly single tilde)
            if (ch == '~')
            {
                var run = 1;
                while (i + run < end && source[i + run] == '~') run++;
                if (run == 2)
                {
                    var contentStart = i + 2;
                    if (contentStart < end && !char.IsWhiteSpace(source[contentStart]) && source[contentStart] != '~')
                    {
                        var close = FindStrictDoubleDelimiter(source, contentStart, end, '~');
                        if (close > contentStart)
                        {
                            Flush(i);
                            Parse(source, contentStart, close, Ink.MarkdownStrike, link, fgRgb, bgRgb, context, output, spans);
                            literal = close + 2;
                            i = literal - 1;
                            continue;
                        }
                    }
                    i += run - 1;
                    continue;
                }
                if (run == 1)
                {
                    var close = FindScriptDelimiter(source, i + 1, end, '~');
                    if (close > i + 1)
                    {
                        Flush(i);
                        EmitScript(DecodeEntities(source[(i + 1)..close]), superscript: false);
                        literal = close + 1;
                        i = literal - 1;
                        continue;
                    }
                }
                else
                {
                    i += run - 1;
                    continue;
                }
            }

            // Superscript ^sup^
            if (ch == '^' && (i + 1 >= end || source[i + 1] != '^'))
            {
                var close = FindScriptDelimiter(source, i + 1, end, '^');
                if (close > i + 1)
                {
                    Flush(i);
                    EmitScript(DecodeEntities(source[(i + 1)..close]), superscript: true);
                    literal = close + 1;
                    i = literal - 1;
                    continue;
                }
            }

            // Emphasis / Strong / StrongEmphasis (* / ** / *** and _ / __ / ___ with CommonMark flanking)
            if (ch is '*' or '_' && TryEmphasisDelimiter(source, i, start, end, out var markerLen, out var emKind))
            {
                var contentStart = i + markerLen;
                var close = FindEmphasisClose(source, contentStart, end, ch, markerLen);
                if (close > contentStart && !source.AsSpan(contentStart, close - contentStart).IsWhiteSpace())
                {
                    Flush(i);
                    var composed = ComposeEmphasis(ink, emKind);
                    Parse(source, contentStart, close, composed, link, fgRgb, bgRgb, context, output, spans);
                    literal = close + markerLen;
                    i = literal - 1;
                    continue;
                }
            }

            // Wiki links [[target]] or [[target|label]]
            if (ch == '[' && i + 1 < end && source[i + 1] == '[' &&
                TryWikiLink(source, i, end, out var wikiEnd, out var wikiTarget, out var wikiLabel))
            {
                Flush(i);
                var safe = TuiHyperlinkPolicy.IsSafeUrl(wikiTarget) ? wikiTarget : null;
                AddSpan(DecodeEntities(wikiLabel), Ink.Link, safe);
                literal = wikiEnd + 1;
                i = literal - 1;
                continue;
            }

            // Footnote reference [^id]
            if (ch == '[' && i + 1 < end && source[i + 1] == '^' &&
                TryFootnoteRef(source, i, end, out var fnEnd, out var fnId))
            {
                Flush(i);
                var badge = FormatFootnoteBadge(fnId, context);
                AddSpan(badge, Ink.MarkdownScript, link, fgRgb, bgRgb);
                literal = fnEnd + 1;
                i = literal - 1;
                continue;
            }

            // Markdown inline link [label](url) or reference link [label][id] / [label][] / [label]
            if (ch == '[')
            {
                if (TryLink(source, i, end, out var labelEnd, out var linkEnd, out var target))
                {
                    Flush(i);
                    EmitMarkdownLink(source, i + 1, labelEnd, target, ink, context, output, spans);
                    literal = linkEnd + 1;
                    i = literal - 1;
                    continue;
                }
                if (context?.LinkDefinitions is { Count: > 0 } linkDefs &&
                    TryReferenceLink(source, i, end, linkDefs, out var refLabelEnd, out var refEnd, out var refTarget))
                {
                    Flush(i);
                    EmitMarkdownLink(source, i + 1, refLabelEnd, refTarget, ink, context, output, spans);
                    literal = refEnd + 1;
                    i = literal - 1;
                    continue;
                }
            }

            // Semantic HTML subset (<br>, <hr>, <kbd>, <sup>, <sub>, <mark>, <ins>, <del>, <s>, <b>, <strong>, <i>, <em>, <code>, comments)
            if (ch == '<')
            {
                // HTML comment <!-- ... -->
                if (source.AsSpan(i, end - i).StartsWith("<!--", StringComparison.Ordinal))
                {
                    var commentEnd = source.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (commentEnd >= 0 && commentEnd + 3 <= end)
                    {
                        Flush(i);
                        literal = commentEnd + 3;
                        i = literal - 1;
                        continue;
                    }
                }

                // <br>, <br/>, <br /> and inline <hr>, <hr/>
                if (TryBreakTag(source, i, end, out var breakEnd))
                {
                    Flush(i);
                    TrimTrailingSpacesBeforeBreak();
                    AddSpan("\n", ink, link, fgRgb, bgRgb);
                    var next = breakEnd;
                    while (next < end && source[next] == ' ') next++;
                    literal = next;
                    i = literal - 1;
                    continue;
                }

                // Paired semantic inline tags
                if (TrySemanticInlineTag(source, i, end, out var tagName, out var innerStart, out var innerEnd, out var closeTagEnd))
                {
                    Flush(i);
                    switch (tagName)
                    {
                        case "kbd":
                            AddSpan("[" + DecodeEntities(source[innerStart..innerEnd].Trim()) + "]", Ink.MarkdownKbd, link);
                            break;
                        case "sup":
                            EmitScript(DecodeEntities(source[innerStart..innerEnd]), superscript: true);
                            break;
                        case "sub":
                            EmitScript(DecodeEntities(source[innerStart..innerEnd]), superscript: false);
                            break;
                        case "mark":
                            Parse(source, innerStart, innerEnd, Ink.MarkdownHighlight, link,
                                DefaultHighlightFg, DefaultHighlightBg, context, output, spans);
                            break;
                        case "ins":
                            Parse(source, innerStart, innerEnd, Ink.MarkdownUnderline, link, fgRgb, bgRgb, context, output, spans);
                            break;
                        case "del":
                        case "s":
                            Parse(source, innerStart, innerEnd, Ink.MarkdownStrike, link, fgRgb, bgRgb, context, output, spans);
                            break;
                        case "b":
                        case "strong":
                            Parse(source, innerStart, innerEnd, ComposeEmphasis(ink, Ink.MarkdownStrong),
                                link, fgRgb, bgRgb, context, output, spans);
                            break;
                        case "i":
                        case "em":
                            Parse(source, innerStart, innerEnd, ComposeEmphasis(ink, Ink.MarkdownEmphasis),
                                link, fgRgb, bgRgb, context, output, spans);
                            break;
                        case "code":
                        {
                            var code = DecodeEntities(source[innerStart..innerEnd]);
                            if (bgRgb is null && CodeHexRegex().IsMatch(code))
                                EmitHexSwatch(code, ink, link);
                            else
                                AddSpan(code, Ink.Code, link);
                            break;
                        }
                    }
                    literal = closeTagEnd;
                    i = literal - 1;
                    continue;
                }

                // Structural / formatting pass-through tags
                if (TryFormattingTag(source, i, end, out var tagEnd))
                {
                    Flush(i);
                    literal = tagEnd;
                    i = tagEnd - 1;
                    continue;
                }
            }

            // :shortcode: Emoji
            if (ch == ':' && TryEmojiShortcode(source, i, start, end, out var emojiEnd, out var emojiGlyph))
            {
                Flush(i);
                AddSpan(emojiGlyph, ink, link, fgRgb, bgRgb);
                literal = emojiEnd + 1;
                i = literal - 1;
                continue;
            }
        }
        Flush(end);
    }

    private static void EmitMarkdownLink(string source, int labelStart, int labelEnd, string target,
        Ink outerInk, MarkdownDocumentContext? context, StringBuilder output, List<StyledSpan> spans)
    {
        var cleanTarget = target.Trim('<', '>');
        var safe = TuiHyperlinkPolicy.IsSafeUrl(cleanTarget) ? cleanTarget : null;
        var outStart = output.Length;
        Parse(source, labelStart, labelEnd, Ink.Link, safe, null, null, context, output, spans);
        var visibleLabel = output.ToString(outStart, output.Length - outStart).Trim();
        var isDuplicate = string.Equals(visibleLabel, cleanTarget, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleanTarget, "mailto:" + visibleLabel, StringComparison.OrdinalIgnoreCase);
        if (!isDuplicate)
        {
            var suffix = " (" + cleanTarget + ")";
            if (spans.Count != 0 && spans[^1].Ink == outerInk && spans[^1].Link == safe &&
                spans[^1].FgRgb is null && spans[^1].BgRgb is null)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + suffix };
            else spans.Add(new(suffix, outerInk, safe));
            output.Append(suffix);
        }
    }

    private static Ink ComposeEmphasis(Ink current, Ink added) => (current, added) switch
    {
        (Ink.MarkdownStrongEmphasis, _) => Ink.MarkdownStrongEmphasis,
        (_, Ink.MarkdownStrongEmphasis) => Ink.MarkdownStrongEmphasis,
        (Ink.MarkdownStrong, Ink.MarkdownEmphasis) => Ink.MarkdownStrongEmphasis,
        (Ink.MarkdownEmphasis, Ink.MarkdownStrong) => Ink.MarkdownStrongEmphasis,
        _ => added
    };

    private static bool TryEmphasisDelimiter(string source, int at, int start, int end,
        out int length, out Ink kind)
    {
        length = 0;
        kind = Ink.Plain;
        var ch = source[at];
        var run = 1;
        while (at + run < end && source[at + run] == ch) run++;
        if (run > 3) return false;

        // Per CommonMark: left-flanking requires next char is not whitespace/end.
        var after = at + run < end ? source[at + run] : ' ';
        if (char.IsWhiteSpace(after)) return false;

        // CommonMark underscore intraword guard: `_` / `__` / `___` cannot open inside a word (foo_bar_baz).
        if (ch == '_' && at > start && char.IsLetterOrDigit(source[at - 1]))
            return false;

        length = run;
        kind = run switch
        {
            3 => Ink.MarkdownStrongEmphasis,
            2 => Ink.MarkdownStrong,
            _ => Ink.MarkdownEmphasis
        };
        return true;
    }

    private static int FindEmphasisClose(string source, int start, int end, char marker, int markerLen)
    {
        for (var i = start; i + markerLen <= end; i++)
        {
            if (source[i] == '`')
            {
                var size = 1;
                while (i + size < end && source[i + size] == '`') size++;
                var codeClose = FindRun(source, i + size, end, size);
                if (codeClose >= 0) { i = codeClose + size - 1; continue; }
                i += size - 1;
                continue;
            }
            if (source[i] != marker || IsEscaped(source, i)) continue;
            var run = 1;
            while (i + run < end && source[i + run] == marker) run++;
            if (run >= markerLen)
            {
                // Right-flanking: char before delimiter must not be whitespace.
                var prev = i > start ? source[i - 1] : ' ';
                if (!char.IsWhiteSpace(prev))
                {
                    // For `_`, closing run cannot be followed immediately by a word character.
                    var closeAt = i + run - markerLen;
                    var afterPos = closeAt + markerLen;
                    var after = afterPos < end ? source[afterPos] : ' ';
                    if (marker != '_' || !char.IsLetterOrDigit(after))
                    {
                        // Avoid matching a 2-char run as a 1-char opener's closer when inside **bold** unless
                        // the run has exact length or is a 3-char run closing an outer + inner pair.
                        if (run == markerLen || (markerLen == 1 && run == 3) || (markerLen == 2 && run == 3))
                            return run == markerLen ? i : closeAt;
                    }
                }
            }
            i += run - 1;
        }
        return -1;
    }

    private static int FindStrictDoubleDelimiter(string source, int start, int end, char marker)
    {
        for (var i = start; i + 2 <= end; i++)
        {
            if (source[i] == '`')
            {
                var size = 1;
                while (i + size < end && source[i + size] == '`') size++;
                var close = FindRun(source, i + size, end, size);
                if (close >= 0) { i = close + size - 1; continue; }
                i += size - 1;
                continue;
            }
            if (source[i] != marker || i + 1 >= end || source[i + 1] != marker || IsEscaped(source, i))
                continue;
            if (i + 2 < end && source[i + 2] == marker)
            {
                while (i + 1 < end && source[i + 1] == marker) i++;
                continue;
            }
            if (i > start && !char.IsWhiteSpace(source[i - 1]) && source[i - 1] != marker)
                return i;
        }
        return -1;
    }

    private static int FindScriptDelimiter(string source, int start, int end, char marker)
    {
        for (var i = start; i < end; i++)
        {
            var c = source[i];
            if (char.IsWhiteSpace(c)) return -1;
            if (c == '\\' && i + 1 < end) { i++; continue; }
            if (c == marker)
            {
                if (i + 1 < end && source[i + 1] == marker) return -1;
                return i;
            }
        }
        return -1;
    }

    private static bool TryWikiLink(string source, int start, int end, out int closeEnd,
        out string target, out string label)
    {
        closeEnd = -1;
        target = "";
        label = "";
        for (var i = start + 2; i + 1 < end; i++)
        {
            if (source[i] == '[' || source[i] == '\n') return false;
            if (source[i] == ']' && source[i + 1] == ']')
            {
                var body = source[(start + 2)..i].Trim();
                if (body.Length == 0) return false;
                var pipe = body.IndexOf('|');
                if (pipe >= 0)
                {
                    target = body[..pipe].Trim();
                    label = body[(pipe + 1)..].Trim();
                    if (label.Length == 0) label = target;
                }
                else
                {
                    target = body;
                    label = body;
                }
                if (target.Length == 0) return false;
                closeEnd = i + 1;
                return true;
            }
            if (source[i] == ']') return false;
        }
        return false;
    }

    private static bool TryFootnoteRef(string source, int start, int end, out int closeEnd, out string id)
    {
        closeEnd = -1;
        id = "";
        for (var i = start + 2; i < end; i++)
        {
            var c = source[i];
            if (char.IsWhiteSpace(c) || c == '[') return false;
            if (c == ']')
            {
                if (i == start + 2) return false;
                if (i + 1 < end && source[i + 1] == ':') return false;
                id = source[(start + 2)..i];
                closeEnd = i;
                return true;
            }
        }
        return false;
    }

    private static string FormatFootnoteBadge(string id, MarkdownDocumentContext? context)
    {
        if (context?.Footnotes is { } map && map.TryGetValue(id, out var num))
            return "[" + ToSuperscriptDigits(num) + "]";
        if (int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return "[" + ToSuperscriptDigits(parsed) + "]";
        return "[" + (TryToSuperscript(id) ?? id) + "]";
    }

    internal static string ToSuperscriptDigits(int number)
    {
        var s = number.ToString(CultureInfo.InvariantCulture);
        return TryToSuperscript(s) ?? s;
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

        if (source[destinationStart] == '<')
        {
            var angleEnd = source.IndexOf('>', destinationStart + 1);
            if (angleEnd < 0 || angleEnd >= end) return false;
            var after = angleEnd + 1;
            var closeParen = FindLinkCloseParen(source, after, end);
            if (closeParen < 0) return false;
            target = source[(destinationStart + 1)..angleEnd].Trim();
            if (target.Length == 0) return false;
            labelEnd = close;
            linkEnd = closeParen;
            return true;
        }

        var depth = 0;
        var destEnd = -1;
        var parenEnd = -1;
        for (var i = destinationStart; i < end; i++)
        {
            var c = source[i];
            if (c == '\\' && i + 1 < end) { i++; continue; }
            if (c == '(') { depth++; continue; }
            if (c == ')')
            {
                if (depth == 0)
                {
                    if (destEnd < 0) destEnd = i;
                    parenEnd = i;
                    break;
                }
                depth--;
                continue;
            }
            if (char.IsWhiteSpace(c) && depth == 0)
            {
                destEnd = i;
                parenEnd = FindLinkCloseParen(source, i, end);
                break;
            }
        }
        if (destEnd <= destinationStart || parenEnd < 0) return false;
        target = source[destinationStart..destEnd].Trim();
        if (target.Length == 0) return false;
        labelEnd = close;
        linkEnd = parenEnd;
        return true;
    }

    private static int FindLinkCloseParen(string source, int pos, int end)
    {
        while (pos < end && char.IsWhiteSpace(source[pos])) pos++;
        if (pos < end && source[pos] == ')') return pos;
        if (pos >= end || source[pos] is not ('"' or '\'' or '(')) return -1;
        var closeQuote = source[pos] == '(' ? ')' : source[pos];
        pos++;
        while (pos < end)
        {
            if (source[pos] == '\\' && pos + 1 < end) { pos += 2; continue; }
            if (source[pos] == closeQuote) { pos++; break; }
            pos++;
        }
        while (pos < end && char.IsWhiteSpace(source[pos])) pos++;
        return pos < end && source[pos] == ')' ? pos : -1;
    }

    private static bool TryReferenceLink(string source, int start, int end,
        IReadOnlyDictionary<string, string> definitions,
        out int labelEnd, out int linkEnd, out string target)
    {
        labelEnd = -1;
        linkEnd = -1;
        target = "";
        var close = FindClosing(source, start + 1, end, '[', ']');
        if (close <= start + 1) return false;

        var label = source[(start + 1)..close];
        if (close + 1 < end && source[close + 1] == '[')
        {
            var refClose = FindClosing(source, close + 2, end, '[', ']');
            if (refClose >= close + 2)
            {
                var refId = source[(close + 2)..refClose];
                var key = NormalizeRefKey(refId.Length == 0 ? label : refId);
                if (key.Length > 0 && definitions.TryGetValue(key, out var resolved))
                {
                    labelEnd = close;
                    linkEnd = refClose;
                    target = resolved;
                    return true;
                }
            }
            return false;
        }

        // Shortcut reference link [id] (only when not followed by '(')
        if (close + 1 < end && source[close + 1] == '(') return false;
        var shortcutKey = NormalizeRefKey(label);
        if (shortcutKey.Length > 0 && definitions.TryGetValue(shortcutKey, out var shortcutTarget))
        {
            labelEnd = close;
            linkEnd = close;
            target = shortcutTarget;
            return true;
        }
        return false;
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

    private static bool TryBreakTag(string source, int start, int end, out int tagEnd)
    {
        tagEnd = -1;
        if (start + 3 >= end) return false;
        var close = source.IndexOf('>', start + 1);
        if (close < 0 || close >= end || close - start > 12) return false;
        var inner = source.AsSpan(start + 1, close - start - 1).Trim();
        if (inner.EndsWith("/", StringComparison.Ordinal))
            inner = inner[..^1].TrimEnd();
        if (inner.Equals("br", StringComparison.OrdinalIgnoreCase) ||
            inner.Equals("hr", StringComparison.OrdinalIgnoreCase))
        {
            tagEnd = close + 1;
            return true;
        }
        return false;
    }

    private static bool TrySemanticInlineTag(string source, int start, int end, out string tagName,
        out int innerStart, out int innerEnd, out int closeTagEnd)
    {
        tagName = "";
        innerStart = -1;
        innerEnd = -1;
        closeTagEnd = -1;

        var openClose = source.IndexOf('>', start + 1);
        if (openClose < 0 || openClose >= end) return false;
        var rawTag = source.AsSpan(start + 1, openClose - start - 1).Trim();
        if (rawTag.IsEmpty || rawTag[0] == '/' || rawTag[^1] == '/') return false;

        var nameEnd = 0;
        while (nameEnd < rawTag.Length && char.IsAsciiLetter(rawTag[nameEnd])) nameEnd++;
        if (nameEnd == 0 || (nameEnd < rawTag.Length && !char.IsWhiteSpace(rawTag[nameEnd]))) return false;
        var name = rawTag[..nameEnd].ToString().ToLowerInvariant();
        if (name is not ("kbd" or "sub" or "sup" or "mark" or "ins" or "del" or "s" or "b" or "strong" or "i" or "em" or "code"))
            return false;

        var closingToken = "</" + name + ">";
        var closePos = source.IndexOf(closingToken, openClose + 1, end - (openClose + 1), StringComparison.OrdinalIgnoreCase);
        if (closePos < 0) return false;

        tagName = name;
        innerStart = openClose + 1;
        innerEnd = closePos;
        closeTagEnd = closePos + closingToken.Length;
        return true;
    }

    private static bool TryFormattingTag(string source, int start, int end, out int tagEnd)
    {
        tagEnd = -1;
        var close = source.IndexOf('>', start + 1);
        if (close < 0 || close >= end) return false;
        var body = source.AsSpan(start + 1, close - start - 1).Trim();
        if (body.IsEmpty) return false;
        if (body[0] == '/') body = body[1..].TrimStart();
        var nameEnd = 0;
        while (nameEnd < body.Length && char.IsAsciiLetter(body[nameEnd])) nameEnd++;
        if (nameEnd == 0 || (nameEnd < body.Length && !char.IsWhiteSpace(body[nameEnd]) && body[nameEnd] != '/'))
            return false;
        var name = body[..nameEnd].ToString().ToLowerInvariant();
        if (name is "span" or "text" or "p" or "strong" or "b" or "em" or "i" or "code" or "del" or "s" or
            "ins" or "mark" or "sub" or "sup" or "kbd" or "center" or "blockquote")
        {
            tagEnd = close + 1;
            return true;
        }
        return false;
    }

    private static bool TryEmojiShortcode(string source, int start, int scopeStart, int end,
        out int closeColon, out string glyph)
    {
        closeColon = -1;
        glyph = "";
        if (start > scopeStart && char.IsLetterOrDigit(source[start - 1])) return false;
        if (start + 2 < end && source[start + 1] == '/' && source[start + 2] == '/') return false;
        var pos = start + 1;
        var limit = Math.Min(end, start + 50);
        while (pos < limit && MarkdownEmoji.IsShortcodeChar(source[pos])) pos++;
        if (pos == start + 1 || pos >= end || source[pos] != ':') return false;
        if (!MarkdownEmoji.TryResolve(source.AsSpan(start + 1, pos - start - 1), out glyph)) return false;
        closeColon = pos;
        return true;
    }

    private static (string Body, int FgRgb, int BgRgb) ResolveHighlight(string rawInner)
    {
        var lead = rawInner.AsSpan().TrimStart();
        if (lead.Length >= 4 && lead[0] is '{' or '[')
        {
            var closeChar = lead[0] == '{' ? '}' : ']';
            var closeIdx = lead.IndexOf(closeChar);
            if (closeIdx > 1)
            {
                var spec = lead[1..closeIdx].Trim();
                if (TryParseColorToken(spec, out var leadBg))
                {
                    var rest = lead[(closeIdx + 1)..].TrimStart().ToString();
                    if (rest.Length > 0)
                        return (rest, ContrastForegroundRgb(leadBg), leadBg);
                }
            }
        }

        var trimmed = rawInner.AsSpan().TrimEnd();
        var lastSpace = trimmed.LastIndexOf(' ');
        if (lastSpace > 0)
        {
            var token = trimmed[(lastSpace + 1)..];
            if (token.Length >= 3 && ((token[0] == '{' && token[^1] == '}') || (token[0] == '[' && token[^1] == ']')))
                token = token[1..^1].Trim();
            if (TryParseColorToken(token, out var bg))
            {
                var body = trimmed[..lastSpace].TrimEnd().ToString();
                if (body.Length > 0)
                    return (body, ContrastForegroundRgb(bg), bg);
            }
        }
        return (rawInner, DefaultHighlightFg, DefaultHighlightBg);
    }

    internal static bool TryParseColorToken(ReadOnlySpan<char> token, out int rgb)
    {
        rgb = 0;
        if (token.IsEmpty) return false;
        if (token[0] == '#')
        {
            if (token.Length is 4 or 7)
            {
                for (var i = 1; i < token.Length; i++)
                    if (!Uri.IsHexDigit(token[i])) return false;
                rgb = ParseHexRgb(token);
                return true;
            }
            return false;
        }
        return NamedHighlightColors.TryGetValue(token.ToString(), out rgb);
    }

    internal static int ParseHexRgb(ReadOnlySpan<char> hex)
    {
        var span = hex[0] == '#' ? hex[1..] : hex;
        if (span.Length == 3)
        {
            var r = HexVal(span[0]) * 17;
            var g = HexVal(span[1]) * 17;
            var b = HexVal(span[2]) * 17;
            return (r << 16) | (g << 8) | b;
        }
        var red = (HexVal(span[0]) << 4) | HexVal(span[1]);
        var green = (HexVal(span[2]) << 4) | HexVal(span[3]);
        var blue = (HexVal(span[4]) << 4) | HexVal(span[5]);
        return (red << 16) | (green << 8) | blue;
    }

    internal static int ContrastForegroundRgb(int bgRgb)
    {
        var r = (bgRgb >> 16) & 0xFF;
        var g = (bgRgb >> 8) & 0xFF;
        var b = bgRgb & 0xFF;
        // Same ITU-R BT.601 luma threshold as OMP inline.ts swatch().
        var light = (299 * r + 587 * g + 114 * b) > 127500;
        return light ? 0x000000 : 0xFFFFFF;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => 0
    };

    private static bool IsInsideUrlFragment(string text, int hashIndex)
    {
        var scan = hashIndex - 1;
        while (scan >= 0 && !char.IsWhiteSpace(text[scan]) && text[scan] is not ('(' or '[' or '<' or '"' or '\''))
            scan--;
        var token = text.AsSpan(scan + 1, hashIndex - (scan + 1));
        return token.Contains("://", StringComparison.Ordinal) ||
               token.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWordBoundary(string text, int index, int length)
    {
        if (index > 0 && IsAsciiWordChar(text[index - 1])) return false;
        var end = index + length;
        if (end < text.Length && IsAsciiWordChar(text[end])) return false;
        return true;
    }

    private static bool IsAsciiWordChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';

    internal static string ApplyTypographer(string text)
    {
        if (text.Length < 2) return text;
        // Avoid mutating URLs embedded in the prose run.
        if (MarkdownLinks.MayContainUrl(text))
        {
            var sb = new StringBuilder(text.Length);
            var pos = 0;
            while (pos < text.Length)
            {
                var ws = pos;
                while (ws < text.Length && char.IsWhiteSpace(text[ws])) ws++;
                if (ws > pos) { sb.Append(text, pos, ws - pos); pos = ws; }
                var end = pos;
                while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
                var token = text[pos..end];
                sb.Append(MarkdownLinks.MayContainUrl(token) ? token : ApplyTypographerSegment(token));
                pos = end;
            }
            return sb.ToString();
        }
        return ApplyTypographerSegment(text);
    }

    private static string ApplyTypographerSegment(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var span = text.AsSpan(i);
            if (span.StartsWith("(tm)", StringComparison.OrdinalIgnoreCase)) { sb.Append('™'); i += 3; continue; }
            if (span.StartsWith("(c)", StringComparison.OrdinalIgnoreCase)) { sb.Append('©'); i += 2; continue; }
            if (span.StartsWith("(r)", StringComparison.OrdinalIgnoreCase)) { sb.Append('®'); i += 2; continue; }
            if (span.StartsWith("(p)", StringComparison.OrdinalIgnoreCase)) { sb.Append('§'); i += 2; continue; }
            if (span.StartsWith("+-", StringComparison.Ordinal)) { sb.Append('±'); i += 1; continue; }
            if (span.StartsWith("---", StringComparison.Ordinal)) { sb.Append('—'); i += 2; continue; }
            if (span.StartsWith("--", StringComparison.Ordinal)) { sb.Append('–'); i += 1; continue; }
            if (span.StartsWith("...", StringComparison.Ordinal)) { sb.Append('…'); i += 2; continue; }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    internal static string? TryToSuperscript(string value)
    {
        if (value.Length == 0) return null;
        Span<char> buf = value.Length <= 64 ? stackalloc char[value.Length] : new char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var mapped = value[i] switch
            {
                '0' => '⁰', '1' => '¹', '2' => '²', '3' => '³', '4' => '⁴',
                '5' => '⁵', '6' => '⁶', '7' => '⁷', '8' => '⁸', '9' => '⁹',
                '+' => '⁺', '-' => '⁻', '=' => '⁼', '(' => '⁽', ')' => '⁾',
                'a' => 'ᵃ', 'b' => 'ᵇ', 'c' => 'ᶜ', 'd' => 'ᵈ', 'e' => 'ᵉ',
                'f' => 'ᶠ', 'g' => 'ᵍ', 'h' => 'ʰ', 'i' => 'ⁱ', 'j' => 'ʲ',
                'k' => 'ᵏ', 'l' => 'ˡ', 'm' => 'ᵐ', 'n' => 'ⁿ', 'o' => 'ᵒ',
                'p' => 'ᵖ', 'r' => 'ʳ', 's' => 'ˢ', 't' => 'ᵗ', 'u' => 'ᵘ',
                'v' => 'ᵛ', 'w' => 'ʷ', 'x' => 'ˣ', 'y' => 'ʸ', 'z' => 'ᶻ',
                _ => '\0'
            };
            if (mapped == '\0') return null;
            buf[i] = mapped;
        }
        return new string(buf);
    }

    internal static string? TryToSubscript(string value)
    {
        if (value.Length == 0) return null;
        Span<char> buf = value.Length <= 64 ? stackalloc char[value.Length] : new char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var mapped = value[i] switch
            {
                '0' => '₀', '1' => '₁', '2' => '₂', '3' => '₃', '4' => '₄',
                '5' => '₅', '6' => '₆', '7' => '₇', '8' => '₈', '9' => '₉',
                '+' => '₊', '-' => '₋', '=' => '₌', '(' => '₍', ')' => '₎',
                'a' => 'ₐ', 'e' => 'ₑ', 'h' => 'ₕ', 'i' => 'ᵢ', 'j' => 'ⱼ',
                'k' => 'ₖ', 'l' => 'ₗ', 'm' => 'ₘ', 'n' => 'ₙ', 'o' => 'ₒ',
                'p' => 'ₚ', 'r' => 'ᵣ', 's' => 'ₛ', 't' => 'ₜ', 'u' => 'ᵤ',
                'v' => 'ᵥ', 'x' => 'ₓ',
                _ => '\0'
            };
            if (mapped == '\0') return null;
            buf[i] = mapped;
        }
        return new string(buf);
    }

    private static bool IsEscaped(string text, int index)
    {
        var count = 0;
        while (index > 0 && text[--index] == '\\') count++;
        return (count & 1) != 0;
    }

    private static bool IsMarkdownEscape(char value) =>
        value is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or
            '#' or '+' or '-' or '.' or '!' or '|' or '>' or '<' or '~' or '=' or '^' or ':';

    private static void Fill(IReadOnlyList<StyledSpan> spans, Ink[] styles, string?[] targets,
        int?[] fgRgbs, int?[] bgRgbs)
    {
        var offset = 0;
        foreach (var span in spans)
        {
            for (var i = 0; i < span.Text.Length && offset + i < styles.Length; i++)
            {
                styles[offset + i] = span.Ink;
                if (span.Link is not null) targets[offset + i] = span.Link;
                fgRgbs[offset + i] = span.FgRgb;
                bgRgbs[offset + i] = span.BgRgb;
            }
            offset += span.Text.Length;
        }
    }

    private static void FillLinks(IReadOnlyList<StyledSpan> spans, Ink[] styles, string?[] targets,
        int?[] fgRgbs, int?[] bgRgbs)
    {
        var offset = 0;
        foreach (var span in spans)
        {
            for (var i = 0; i < span.Text.Length && offset + i < styles.Length; i++)
            {
                if (styles[offset + i] != Ink.Code && targets[offset + i] is null && span.Link is not null)
                {
                    targets[offset + i] = span.Link;
                    styles[offset + i] = Ink.Link;
                    fgRgbs[offset + i] = null;
                    bgRgbs[offset + i] = null;
                }
            }
            offset += span.Text.Length;
        }
    }

    private static List<StyledSpan> Merge(string visible, Ink[] styles, string?[] targets,
        int?[] fgRgbs, int?[] bgRgbs)
    {
        var result = new List<StyledSpan>();
        for (var i = 0; i < visible.Length;)
        {
            var start = i;
            var style = styles[i];
            var target = targets[i];
            var fg = fgRgbs[i];
            var bg = bgRgbs[i];
            while (i < visible.Length && styles[i] == style && targets[i] == target &&
                   fgRgbs[i] == fg && bgRgbs[i] == bg) i++;
            result.Add(new(visible[start..i], style, target, fg, bg));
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
