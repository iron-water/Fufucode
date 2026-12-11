using System.Text.RegularExpressions;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class MarkdownUpgradeTests
{
    private static readonly Regex ColorSgr = new(
        @"\x1b\[(?:[0-9]+;)*(?:3[0-9]|4[0-9]|9[0-7]|10[0-7]|38|48|39|49)(?:;[0-9]+)*m",
        RegexOptions.CultureInvariant);

    internal static void Run()
    {
        EmphasisAndFlanking();
        BreaksAndHardLineBreaks();
        LinksDedupReferenceAndCodeUrls();
        DynamicRgbAndHexSwatches();
        HtmlEntitiesAndMultiStyleRules();
        XiaoShuJiangInlineSyntax();
        HeadingHierarchyAndNumbering();
        ListsHangingIndentAndAutoIncrement();
        AlertsAndBlockquotes();
        TableColspanRowspanMultiHeader();
        CodeMetadataHighlightAndLineNumbers();
        DefinitionListsFootnotesTocAndAlignment();
        SemanticHtmlAndYamlFrontMatter();
        ImageSizeDirectivesAndFormatSpans();
    }

    private static void EmphasisAndFlanking()
    {
        var dark = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        Require(dark.Style(Ink.MarkdownStrongEmphasis).Contains("[1;3;", StringComparison.Ordinal),
            "MarkdownStrongEmphasis emits bold+italic SGR 1;3");

        var bi1 = MarkdownInline.Format("***bold italic***", Ink.Plain);
        Eq("bold italic", bi1.Text, "***bold italic*** strips markers");
        Require(bi1.Spans is { Count: 1 } && bi1.Spans[0].Ink == Ink.MarkdownStrongEmphasis,
            "***bold italic*** uses MarkdownStrongEmphasis");

        var bi2 = MarkdownInline.Format("___under bi___", Ink.Plain);
        Eq("under bi", bi2.Text, "___under bi___ strips markers");
        Require(bi2.Spans is { Count: 1 } && bi2.Spans[0].Ink == Ink.MarkdownStrongEmphasis,
            "___under bi___ uses MarkdownStrongEmphasis");

        var nested = MarkdownInline.Format("**a *b* c**", Ink.Plain);
        Eq("a b c", nested.Text, "nested **a *b* c** text");
        Require(nested.Spans is { Count: 3 } &&
                nested.Spans[0].Ink == Ink.MarkdownStrong && nested.Spans[0].Text == "a " &&
                nested.Spans[1].Ink == Ink.MarkdownStrongEmphasis && nested.Spans[1].Text == "b" &&
                nested.Spans[2].Ink == Ink.MarkdownStrong && nested.Spans[2].Text == " c",
            "nested **a *b* c** composes Strong + Emphasis instead of overwriting");

        var nestedRev = MarkdownInline.Format("*a **b** c*", Ink.Plain);
        Eq("a b c", nestedRev.Text, "nested *a **b** c* text");
        Require(nestedRev.Spans is { Count: 3 } &&
                nestedRev.Spans[0].Ink == Ink.MarkdownEmphasis &&
                nestedRev.Spans[1].Ink == Ink.MarkdownStrongEmphasis &&
                nestedRev.Spans[2].Ink == Ink.MarkdownEmphasis,
            "nested *a **b** c* composes Emphasis + Strong");

        var snake = MarkdownInline.Format("foo_bar_baz and my__var__name", Ink.Plain);
        Eq("foo_bar_baz and my__var__name", snake.Text, "word-internal underscores stay literal");
        Require(snake.Spans is null, "word-internal underscores emit no emphasis spans");

        var flanked = MarkdownInline.Format("(_ok_)", Ink.Plain);
        Eq("(ok)", flanked.Text, "punctuation-flanked underscore italicizes");
        Require(flanked.Spans is { Count: 3 } && flanked.Spans[1].Ink == Ink.MarkdownEmphasis,
            "punctuation-flanked underscore emits MarkdownEmphasis");
    }

    private static void BreaksAndHardLineBreaks()
    {
        var br = MarkdownInline.Format("line1<br/>line2", Ink.Plain);
        Eq("line1\nline2", br.Text, "<br/> skips 5 chars with no leaked '>'");

        var brSpaced = MarkdownInline.Format("**bold**<br/>*italic*<br />plain", Ink.Plain);
        Eq("bold\nitalic\nplain", brSpaced.Text, "<br/> and <br /> emit explicit newlines");
        var wrapped = StyledText.Wrap(brSpaced.Spans!, 80);
        Eq(3, wrapped.Count, "StyledText.Wrap honors '\\n' as explicit line breaks");
        Eq("bold", wrapped[0].Text, "first break line");
        Eq("italic", wrapped[1].Text, "second break line");
        Eq("plain", wrapped[2].Text, "third break line");
        Eq(Ink.MarkdownStrong, wrapped[0].Spans[0].Ink, "first line retains bold");
        Eq(Ink.MarkdownEmphasis, wrapped[1].Spans[0].Ink, "second line retains italic");

        var mdRows = Render("top<br/>bottom", 80);
        Eq(2, mdRows.Length, "MarkdownLines splits <br/> onto two rows");
        Eq("top", mdRows[0].Text, "top row clean");
        Eq("bottom", mdRows[1].Text, "bottom row clean");

        Eq("clean", MarkdownInline.Format("clean\\", Ink.Plain).Text, "trailing backslash hard break stripped");
        Eq("keep\\", MarkdownInline.Format("keep\\\\", Ink.Plain).Text, "escaped trailing backslash preserved");
        Eq("trimmed", MarkdownInline.Format("trimmed   ", Ink.Plain).Text, "trailing 2+ spaces stripped");
    }

    private static void LinksDedupReferenceAndCodeUrls()
    {
        // Bare URL on line with other spans must receive BOTH Ink.Link AND Link target.
        var mixed = MarkdownInline.Format("**Visit** https://example.com/path", Ink.Plain);
        Require(mixed.Spans is not null, "mixed line produces spans");
        var urlSpan = mixed.Spans!.Single(s => s.Text == "https://example.com/path");
        Eq(Ink.Link, urlSpan.Ink, "bare URL on styled line gets Ink.Link");
        Eq("https://example.com/path", urlSpan.Link, "bare URL on styled line gets Link target");

        // Dedup [https://a.com](https://a.com)
        var dup = MarkdownInline.Format("[https://a.com](https://a.com)", Ink.Plain);
        Eq("https://a.com", dup.Text, "duplicate label/URL link is not printed twice");
        Require(dup.Spans is { Count: 1 } && dup.Spans[0].Ink == Ink.Link && dup.Spans[0].Link == "https://a.com",
            "dedup link preserves Ink.Link and target");

        // Non-duplicate keeps label (url)
        var named = MarkdownInline.Format("[Docs](https://a.com)", Ink.Plain);
        Eq("Docs (https://a.com)", named.Text, "named link retains destination hint");

        // Reference links [text][id] + [id]: url
        var refRows = Render("Read [Guide][g] and [g].\n\n[g]: https://guide.example/docs", 80);
        Eq(1, refRows.Length, "reference definition line is hidden");
        Eq("Read Guide (https://guide.example/docs) and g (https://guide.example/docs).", refRows[0].Text,
            "reference link resolves full and shortcut forms");
        Require(refRows[0].Spans!.Any(s => s.Link == "https://guide.example/docs"),
            "reference link carries OSC 8 target");

        // Bare URLs inside fenced code blocks get OSC 8 link metadata
        var codeRows = Render("```csharp\n// Docs: https://code.example/ref\n```", 80);
        var codeBody = codeRows.Single(r => r.Ink == Ink.Code);
        Require(codeBody.Spans is not null && codeBody.Spans.Any(s => s.Link == "https://code.example/ref"),
            "bare URL in fenced code block carries OSC 8 link target");
        var frame = new TerminalFrame(80, [new(codeBody.Text, codeBody.Ink, Spans: codeBody.Spans)], -1, 0, 1, 0);
        var painted = TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark", colorTerm: "truecolor"),
            TuiHyperlinkPolicy.FromEnabled(true));
        Require(painted.Contains("\x1b]8;;https://code.example/ref\x1b\\", StringComparison.Ordinal),
            "TerminalSurface emits OSC 8 for fenced code URL");
    }

    private static void DynamicRgbAndHexSwatches()
    {
        var prose = MarkdownInline.Format("Accent #7dd3fc and issue #123 and short #f0a", Ink.Plain);
        Eq("Accent ■ #7dd3fc and issue #123 and short ■ #f0a", prose.Text,
            "6-digit hex and alpha-bearing 3-digit hex render swatches while #123 stays plain");
        Require(prose.Spans!.Any(s => s.Text == "■" && s.FgRgb == 0x7DD3FC && s.BgRgb is null),
            "swatch glyph carries FgRgb");
        Require(prose.Spans!.Any(s => s.Text == "#7dd3fc" && s.BgRgb == 0x7DD3FC && s.FgRgb == 0x000000),
            "light swatch chip uses dark contrast fg and hex bg");

        var codeSwatch = MarkdownInline.Format("`#112233`", Ink.Plain);
        Eq("■ #112233", codeSwatch.Text, "hex codespan renders color swatch");
        Require(codeSwatch.Spans!.Any(s => s.Text == "#112233" && s.BgRgb == 0x112233 && s.FgRgb == 0xFFFFFF),
            "dark swatch chip uses white contrast fg");

        var frame = new TerminalFrame(60, [new(prose.Text, Ink.Plain, Spans: prose.Spans)], -1, 0, 1, 0);
        var tc = TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark", colorTerm: "truecolor"));
        var c256 = TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark", term: "xterm-256color"));
        var c16 = TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark", term: "vt100"));
        var mono = TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark", noColor: true, colorTerm: "truecolor"));

        Require(tc.Contains("38;2;125;211;252", StringComparison.Ordinal) &&
                tc.Contains("48;2;125;211;252", StringComparison.Ordinal),
            "TrueColor emits 24-bit fg/bg SGR");
        Require(c256.Contains("38;5;", StringComparison.Ordinal) && c256.Contains("48;5;", StringComparison.Ordinal),
            "Ansi256 quantizes dynamic RGB to 256-color fg/bg SGR");
        Require(!c16.Contains("38;2;", StringComparison.Ordinal) && !c16.Contains("48;5;", StringComparison.Ordinal),
            "Ansi16 avoids 24-bit and 256-color SGR");
        Require(!ColorSgr.IsMatch(mono), "NO_COLOR emits zero color SGR even for RGB spans");
    }

    private static void HtmlEntitiesAndMultiStyleRules()
    {
        var ent = MarkdownInline.Format("&#128512; &#x1F600; A&nbsp;B &copy; &#27;", Ink.Plain);
        Eq("😀 😀 A B © &#27;", ent.Text, "decodes numeric, hex, and named entities while blocking ESC control");

        var rules = Render("---\n***\n___\n───\n━━━\n═══\n===\n<hr>\n<hr/>", 40);
        Eq(9, rules.Length, "all 9 horizontal rule variants render");
        Require(rules[0].Text.All(c => c == '─') && rules[0].Text.Length == 40, "--- renders ─");
        Require(rules[4].Text.All(c => c == '━'), "━━━ preserves heavy rule");
        Require(rules[5].Text.All(c => c == '═'), "═══ preserves double rule");
        Require(rules[6].Text.All(c => c == '='), "=== preserves equals rule");
        Require(rules[7].Text.All(c => c == '─') && rules[8].Text.All(c => c == '─'), "<hr>/<hr/> render ─");

        var wideRule = Render("━━━", 120);
        Eq(80, wideRule[0].Text.Length, "horizontal rule capped cleanly at 80");
    }

    private static void XiaoShuJiangInlineSyntax()
    {
        var dark = TuiTheme.Resolve("dark", colorTerm: "truecolor");

        // A3: ++underline++
        var ul = MarkdownInline.Format("++underlined++ and c++ or g++", Ink.Plain);
        Eq("underlined and c++ or g++", ul.Text, "++underline++ formats without breaking c++");
        Eq(Ink.MarkdownUnderline, ul.Spans![0].Ink, "++ emits MarkdownUnderline");
        Require(dark.Style(Ink.MarkdownUnderline).Contains(";4;", StringComparison.Ordinal) ||
                dark.Style(Ink.MarkdownUnderline).Contains("[4;", StringComparison.Ordinal),
            "MarkdownUnderline emits SGR 4");
        Require(dark.Style(Ink.MarkdownUnderline) != dark.Style(Ink.Link),
            "MarkdownUnderline color is distinct from Link");

        // A4: ==highlight== and colored ==text #ff6b6b== / ==text red==
        var hl = MarkdownInline.Format("==note== ==alert #ff6b6b== ==warn red==", Ink.Plain);
        Eq("note alert warn", hl.Text, "highlight strips markers and color token");
        Require(hl.Spans!.Any(s => s.Text == "note" && s.Ink == Ink.MarkdownHighlight && s.BgRgb is not null),
            "default highlight sets Ink.MarkdownHighlight and BgRgb");
        Require(hl.Spans!.Any(s => s.Text == "alert" && s.BgRgb == 0xFF6B6B),
            "hex highlight sets exact BgRgb");
        Require(hl.Spans!.Any(s => s.Text == "warn" && s.BgRgb == 0xEF4444),
            "named color highlight sets red BgRgb");

        // A5: ^sup^, ~sub~, ~~strike~~
        var scripts = MarkdownInline.Format("E=mc^2^ H~2~O ~~old~~ ^中文^", Ink.Plain);
        Eq("E=mc² H₂O old 中文", scripts.Text, "superscript, subscript, strike, and fallback");
        Require(scripts.Spans!.Any(s => s.Text == "²" && s.Ink == Ink.MarkdownScript), "sup styled");
        Require(scripts.Spans!.Any(s => s.Text == "₂" && s.Ink == Ink.MarkdownScript), "sub styled");
        Require(scripts.Spans!.Any(s => s.Text == "old" && s.Ink == Ink.MarkdownStrike), "~~ strictly strike");
        Require(scripts.Spans!.Any(s => s.Text == "中文" && s.Ink == Ink.MarkdownScript), "non-Unicode sup fallback styled");

        // A6: :shortcode: Emoji
        Require(MarkdownEmoji.Count >= 150, $"MarkdownEmoji registry has >= 150 shortcodes (got {MarkdownEmoji.Count})");
        var emoji = MarkdownInline.Format(":rocket: :test_tube: :check: :warning: :fire: :sparkles: :bug: :tada: :heart: `:rocket:`", Ink.Plain);
        Eq("🚀 🧪 ✅ ⚠️ 🔥 ✨ 🐛 🎉 ❤️ :rocket:", emoji.Text, "shortcodes expand outside inline code");

        // A7: Typographer gated by option (default false)
        const string typoSrc = "(c) (r) (tm) (p) +- --- ...";
        Eq(typoSrc, Render(typoSrc, 80)[0].Text, "typographer off by default");
        var typoOn = Render(typoSrc, 80, new MarkdownRenderOptions(Typographer: true));
        Eq("© ® ™ § ± — …", typoOn[0].Text, "typographer transforms symbols when enabled");

        // A10: Abbreviations
        var abbrRows = Render("The HTML spec uses HTML.\n\n*[HTML]: Hyper Text Markup Language", 80);
        Eq(1, abbrRows.Length, "abbreviation definition line hidden");
        Require(abbrRows[0].Text.Contains("HTML (Hyper Text Markup Language)", StringComparison.Ordinal),
            "first mention expands abbreviation");
        Require(abbrRows[0].Spans!.Any(s => s.Text == "HTML" && s.Ink == Ink.MarkdownAbbr),
            "abbreviation carries Ink.MarkdownAbbr");

        // A11: Wiki links
        var wiki = MarkdownInline.Format("See [[DesignDoc]] and [[DesignDoc|Design]].", Ink.Plain);
        Eq("See DesignDoc and Design.", wiki.Text, "wiki links render label cleanly");
        Require(wiki.Spans!.Count(s => s.Ink == Ink.Link) == 2, "wiki links styled with Ink.Link");

        // A12: <kbd>
        var kbd = MarkdownInline.Format("Press <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>P</kbd>", Ink.Plain);
        Eq("Press [Ctrl]+[Shift]+[P]", kbd.Text, "<kbd> renders keycap chip");
        Require(kbd.Spans!.Count(s => s.Ink == Ink.MarkdownKbd) == 3, "<kbd> spans use Ink.MarkdownKbd");
    }

    private static void HeadingHierarchyAndNumbering()
    {
        var dark = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        Require(dark.Style(Ink.Heading1).Contains("1;4;", StringComparison.Ordinal), "H1 is bold+underline");
        Require(dark.Style(Ink.Heading1) != dark.Style(Ink.Heading2) &&
                dark.Style(Ink.Heading2) != dark.Style(Ink.Heading3) &&
                dark.Style(Ink.Heading3) != dark.Style(Ink.Heading4) &&
                dark.Style(Ink.Heading4) != dark.Style(Ink.Heading5) &&
                dark.Style(Ink.Heading5) != dark.Style(Ink.Heading6),
            "H1..H6 all have distinct visual styles");

        var rows = Render("# One\n## Two\n### Three\n#### Four\n##### Five\n###### Six", 80);
        Eq(6, rows.Length, "6 headings emitted");
        Require(rows.All(r => r.Ink == Ink.Heading), "row-level Ink.Heading preserved");
        Eq(Ink.Heading1, rows[0].Spans![0].Ink, "H1 span ink");
        Eq(Ink.Heading2, rows[1].Spans![0].Ink, "H2 span ink");
        Eq(Ink.Heading3, rows[2].Spans![0].Ink, "H3 span ink");
        Eq(Ink.Heading4, rows[3].Spans![0].Ink, "H4 span ink");
        Eq(Ink.Heading5, rows[4].Spans![0].Ink, "H5 span ink");
        Eq(Ink.Heading6, rows[5].Spans![0].Ink, "H6 span ink");

        var numbered = Render("# Intro\n## Setup\n### Steps\n# End", 80,
            new MarkdownRenderOptions(NumberedHeadings: true));
        Eq("1. Intro", numbered[0].Text, "numbered H1");
        Eq("1.1 Setup", numbered[1].Text, "numbered H2");
        Eq("1.1.1 Steps", numbered[2].Text, "numbered H3");
        Eq("2. End", numbered[3].Text, "numbered second H1 resets sub-counters");

        // Headings that already carry an explicit number must NOT get a duplicate prefix (e.g. "1. 1. ...")
        const string prenumberedMd =
            "### 1. 正文是 7 种行类型\n" +
            "### 2. ★ 隐式结构化信息卡\n" +
            "### 3. 工具卡的更多细节\n" +
            "## 五、表格：合并单元格\n" +
            "## 1.2 配置说明\n" +
            "## 第一章 架构\n" +
            "## (1) 概述\n" +
            "## I. Overview\n" +
            "## 2026 Roadmap\n" +
            "## 10x Speed\n" +
            "## I Love Markdown";
        var opts = new MarkdownRenderOptions(NumberedHeadings: true);
        var prenumbered = Render(prenumberedMd, 80, opts);
        Eq("1. 正文是 7 种行类型", prenumbered[0].Text, "explicit Arabic heading keeps single number");
        Eq("2. ★ 隐式结构化信息卡", prenumbered[1].Text, "explicit Arabic heading with star keeps single number");
        Eq("3. 工具卡的更多细节", prenumbered[2].Text, "explicit third Arabic heading keeps single number");
        Eq("五、表格：合并单元格", prenumbered[3].Text, "Chinese numeral heading keeps single number");
        Eq("1.2 配置说明", prenumbered[4].Text, "multi-segment heading keeps single number");
        Eq("第一章 架构", prenumbered[5].Text, "Chinese chapter heading keeps single number");
        Eq("(1) 概述", prenumbered[6].Text, "parenthesized heading keeps single number");
        Eq("I. Overview", prenumbered[7].Text, "Roman numeral heading keeps single number");
        Require(prenumbered[8].Text.EndsWith("2026 Roadmap", StringComparison.Ordinal) &&
                prenumbered[8].Text != "2026 Roadmap", "4-digit year heading still gets auto number");
        Require(prenumbered[9].Text.EndsWith("10x Speed", StringComparison.Ordinal) &&
                prenumbered[9].Text != "10x Speed", "10x heading still gets auto number");
        Require(prenumbered[10].Text.EndsWith("I Love Markdown", StringComparison.Ordinal) &&
                prenumbered[10].Text != "I Love Markdown", "pronoun I heading still gets auto number");

        var rich = new RichRows();
        rich.Project(prenumberedMd, 80, cell: null, allowMarkdown: true, allowMath: false,
            resolveImage: null, markdownOptions: opts);
        var richPrenumbered = rich.Rows;
        Eq("1. 正文是 7 种行类型", richPrenumbered[0].Text, "RichRows explicit Arabic heading keeps single number");
        Eq("2. ★ 隐式结构化信息卡", richPrenumbered[1].Text, "RichRows explicit second heading keeps single number");
        Eq("五、表格：合并单元格", richPrenumbered[3].Text, "RichRows Chinese numeral heading keeps single number");
    }

    private static void ListsHangingIndentAndAutoIncrement()
    {
        var wrapped = Render("- This is a long bullet item that must wrap cleanly with hanging indent", 24);
        Require(wrapped.Length >= 3, "long bullet wraps");
        Require(wrapped[0].Text.StartsWith("• ", StringComparison.Ordinal), "first line has bullet");
        Require(wrapped[1].Text.StartsWith("  ", StringComparison.Ordinal) &&
                !wrapped[1].Text.StartsWith("• ", StringComparison.Ordinal),
            "wrapped continuation line uses hanging indent");

        var ordered = Render("1. First\n1. Second\n1. Third", 80);
        Eq("1. First", ordered[0].Text, "ordered 1");
        Eq("2. Second", ordered[1].Text, "ordered auto-increments to 2");
        Eq("3. Third", ordered[2].Text, "ordered auto-increments to 3");
    }

    private static void AlertsAndBlockquotes()
    {
        const string src = """
            > [!NOTE]
            > Keep this in mind.

            > [!TIP] Pro Tip
            > Use shortcuts.

            > [!IMPORTANT]
            > Critical info.

            > [!WARNING]
            > Watch out.

            > [!CAUTION]
            > Danger zone.
            """;
        var rows = Render(src, 60);
        Require(rows.Any(r => r.Ink == Ink.AlertNote && r.Text.Contains("NOTE", StringComparison.Ordinal) && r.Text.StartsWith("┃ ", StringComparison.Ordinal)), "NOTE alert header");
        Require(rows.Any(r => r.Ink == Ink.AlertTip && r.Text.Contains("Pro Tip", StringComparison.Ordinal)), "TIP custom title");
        Require(rows.Any(r => r.Ink == Ink.AlertImportant && r.Text.Contains("IMPORTANT", StringComparison.Ordinal)), "IMPORTANT alert");
        Require(rows.Any(r => r.Ink == Ink.AlertWarning && r.Text.Contains("WARNING", StringComparison.Ordinal)), "WARNING alert");
        Require(rows.Any(r => r.Ink == Ink.AlertCaution && r.Text.Contains("CAUTION", StringComparison.Ordinal)), "CAUTION alert");
        var alertBody = rows.Single(r => r.Text.Contains("Danger zone.", StringComparison.Ordinal));
        Eq(Ink.AlertCaution, alertBody.Spans![0].Ink, "alert body rail matches alert color");
    }

    private static void TableColspanRowspanMultiHeader()
    {
        const string md = """
            | Overview ||
            | Name | Value |
            | --- | --- |
            | Group | A |
            | ^^ | B |
            """;
        var rows = Render(md, 60);
        var w = TerminalText.Width(rows[0].Text);
        Require(rows.All(r => TerminalText.Width(r.Text) == w), "colspan/rowspan/multi-header table has uniform width");
        Require(rows.Any(r => r.Text.Contains("Overview", StringComparison.Ordinal) && r.Ink == Ink.Heading),
            "first multi-header row rendered");
        Require(rows.Any(r => r.Text.Contains("Name", StringComparison.Ordinal) && r.Text.Contains("Value", StringComparison.Ordinal) && r.Ink == Ink.Heading),
            "second multi-header row rendered");
        Require(!rows.Any(r => r.Text.Contains("^^", StringComparison.Ordinal)),
            "rowspan marker ^^ is hidden");
        Require(rows.Any(r => r.Text.StartsWith("│ ", StringComparison.Ordinal) && r.Text.Contains("├", StringComparison.Ordinal)),
            "rowspan separator opens merged vertical cell");

        // Regression: header containing `||` over 4-column delimiter (`| 区域 || 指标 | Q1 | Q2 |`)
        // must clamp excess colspan instead of rejecting the whole table.
        const string overSpanTable = """
            | 区域 || 指标 | Q1 | Q2 |
            | :- | :- | -: | -: |
            | 华东 | **销量** | 120 | 150 |
            | ^^ | 收入 | $1200$ | $1320$ |
            | 华南 | 销量 | `#22c55e` 98 | 105 |
            | ^^ | 收入 | `980` | `1010` |
            """;
        var fixedRows = Render(overSpanTable, 80);
        Require(fixedRows.Any(r => r.Text.StartsWith("┌", StringComparison.Ordinal) && r.Text.EndsWith("┐", StringComparison.Ordinal)),
            "over-spanned || header renders as full boxed table instead of falling back to raw pipes");
        Require(fixedRows.Any(r => r.Text.Contains("区域", StringComparison.Ordinal) && r.Text.Contains("指标", StringComparison.Ordinal) && r.Text.Contains("Q2", StringComparison.Ordinal)),
            "all four columns survive excess colspan clamping");
        Require(!fixedRows.Any(r => r.Text.Contains("^^", StringComparison.Ordinal)),
            "rowspan ^^ merges cleanly inside clamped table");
    }

    private static void CodeMetadataHighlightAndLineNumbers()
    {
        const string src = """
            ```csharp title="Program.cs" {1,3-4}
            var a = 1;
            var b = 2;
            var c = 3;
            var d = 4;
            ```
            """;
        var rows = Render(src, 60);
        Require(rows[0].Ink == Ink.CodeFence && rows[0].Text.Contains("Program.cs", StringComparison.Ordinal),
            "code title header bar rendered");
        var codeRows = rows.Where(r => r.Ink == Ink.Code).ToArray();
        Eq(4, codeRows.Length, "4 code lines");
        Require(codeRows[0].Spans![0].Ink == Ink.CodeHighlight && codeRows[0].Text.StartsWith("▎ ", StringComparison.Ordinal) &&
                !codeRows[0].Text.Contains("1 ▎", StringComparison.Ordinal),
            "line 1 highlighted without copy-breaking line number");
        Require(!codeRows[1].Text.Contains("2 ▏", StringComparison.Ordinal) && codeRows[1].Text == "var b = 2;",
            "line 2 renders pure copyable code without line number gutter");
        Require(codeRows[2].Spans![0].Ink == Ink.CodeHighlight && codeRows[2].Text.StartsWith("▎ ", StringComparison.Ordinal),
            "line 3 highlighted in range without line number");
        Require(codeRows[3].Spans![0].Ink == Ink.CodeHighlight && codeRows[3].Text.StartsWith("▎ ", StringComparison.Ordinal),
            "line 4 highlighted in range without line number");

        const string psCmd = """
            ```powershell
            takeown /f "C:\tmp\demo" /a
            Remove-Item "C:\tmp\demo" -Force
            ```
            """;
        var psRows = Render(psCmd, 80).Where(r => r.Ink == Ink.Code).ToArray();
        Eq(2, psRows.Length, "2 powershell command lines");
        Eq("takeown /f \"C:\\tmp\\demo\" /a", psRows[0].Text, "powershell command line 1 has zero line-number prefix");
        Eq("Remove-Item \"C:\\tmp\\demo\" -Force", psRows[1].Text, "powershell command line 2 has zero line-number prefix");
    }

    private static void DefinitionListsFootnotesTocAndAlignment()
    {
        // B7: Definition lists
        var def = Render("Term\n: First definition\n: Second definition", 60);
        Eq(3, def.Length, "definition list emits term + 2 definitions");
        Eq(Ink.MarkdownStrong, def[0].Ink, "definition term bold");
        Require(def[1].Text.StartsWith("  ▸ First definition", StringComparison.Ordinal), "first definition formatted");
        Require(def[2].Text.StartsWith("  ▸ Second definition", StringComparison.Ordinal), "second definition formatted");

        // B8: Footnotes
        var fn = Render("Claim[^1].\n\n[^1]: Supporting evidence.", 60);
        Require(fn[0].Text == "Claim[¹].", "inline footnote superscript");
        Require(fn.Any(r => r.Text.StartsWith("[¹] Supporting evidence.", StringComparison.Ordinal)),
            "footnote block rendered at bottom");

        // B9: [TOC]
        var toc = Render("[TOC]\n\n# Alpha\n## Beta\n# Gamma", 60);
        Require(toc.Any(r => r.Text == "• Alpha"), "TOC includes top-level Alpha");
        Require(toc.Any(r => r.Text == "  • Beta"), "TOC indents subheading Beta");
        Require(toc.Any(r => r.Text == "• Gamma"), "TOC includes Gamma");

        // B10: Paragraph alignment
        var center = Render("->Hi<-", 20);
        Eq("         Hi", center[0].Text, "->center<- pads left");
        var right = Render("->Hi<:", 20);
        Eq("                  Hi", right[0].Text, "->right<: aligns right");
        var left = Render(":>Hi<-", 20);
        Eq("Hi", left[0].Text, ":>left<- aligns left");
        var justify = Render(":>one two three<:", 21);
        Eq(21, TerminalText.Width(justify[0].Text), ":>justify<: fills target width");
    }

    private static void SemanticHtmlAndYamlFrontMatter()
    {
        // B11: Semantic HTML subset
        var inlineHtml = MarkdownInline.Format(
            "<b>B</b> <i>I</i> <ins>U</ins> <del>D</del> <s>S</s> <mark>M</mark> <sup>2</sup> <sub>3</sub> <code>C</code>",
            Ink.Plain);
        Eq("B I U D S M ² ₃ C", inlineHtml.Text, "semantic HTML inline tags render cleanly");
        var htmlInks = inlineHtml.Spans!.Select(s => s.Ink).ToHashSet();
        Require(htmlInks.Contains(Ink.MarkdownStrong) && htmlInks.Contains(Ink.MarkdownEmphasis) &&
                htmlInks.Contains(Ink.MarkdownUnderline) && htmlInks.Contains(Ink.MarkdownStrike) &&
                htmlInks.Contains(Ink.MarkdownHighlight) && htmlInks.Contains(Ink.MarkdownScript) &&
                htmlInks.Contains(Ink.Code),
            "semantic HTML inline tags emit semantic inks");

        var blocks = Render(
            "<center>Mid</center>\n<blockquote>Quoted</blockquote>\n<details><summary>More</summary>\nHidden body\n</details>\n<ul><li>One</li><li>Two</li></ul>\n<ol start=\"3\"><li>Third</li></ol>",
            40);
        Require(blocks.Any(r => r.Text.Trim() == "Mid" && r.Text.StartsWith("  ", StringComparison.Ordinal)), "<center> centers text");
        Require(blocks.Any(r => r.Text == "│ Quoted" && r.Ink == Ink.Quote), "<blockquote> renders quote rail");
        Require(blocks.Any(r => r.Text == "▾ More") && blocks.Any(r => r.Text == "  Hidden body"), "<details>/<summary> renders");
        Require(blocks.Any(r => r.Text == "• One") && blocks.Any(r => r.Text == "• Two"), "<ul>/<li> renders bullets");
        Require(blocks.Any(r => r.Text == "3. Third"), "<ol start=3>/<li> renders numbered list");

        // B12: YAML Front-Matter
        var fm = Render("---\ntitle: Spec\nauthor: Fumo\n---\n\nBody text", 60);
        Require(fm[0].Text.Contains("Metadata", StringComparison.Ordinal), "YAML front-matter renders metadata card header");
        Require(fm.Any(r => r.Text.Contains("title: Spec", StringComparison.Ordinal)), "front-matter displays title");
        Require(fm.Any(r => r.Text.Contains("author: Fumo", StringComparison.Ordinal)), "front-matter displays author");
        Require(fm.Any(r => r.Text == "Body text"), "body follows front-matter");
    }

    private static void ImageSizeDirectivesAndFormatSpans()
    {
        // E1: Image size directives
        var refs = MarkdownImages.Extract(
            "![hero =200x100](a.png) ![wide =320x](b.png) ![tall =x180](c.png) ![dest](d.png =400x200) <img src=\"e.png\" width=\"120\" height=\"80\"/>");
        Eq(5, refs.Count, "extracts all 5 sized images");
        Eq("hero", refs[0].Alt, "strips =200x100 from alt");
        Eq((int?)200, refs[0].WidthPx, "alt WidthPx");
        Eq((int?)100, refs[0].HeightPx, "alt HeightPx");
        Eq((int?)320, refs[1].WidthPx, "=320x WidthPx");
        Eq((int?)null, refs[1].HeightPx, "=320x HeightPx null");
        Eq((int?)null, refs[2].WidthPx, "=x180 WidthPx null");
        Eq((int?)180, refs[2].HeightPx, "=x180 HeightPx");
        Eq((int?)400, refs[3].WidthPx, "dest =400x200 WidthPx");
        Eq((int?)200, refs[3].HeightPx, "dest =400x200 HeightPx");
        Eq((int?)120, refs[4].WidthPx, "html width");
        Eq((int?)80, refs[4].HeightPx, "html height");

        // FormatSpans helper for RichRows.InlineMath
        var spans = MarkdownInline.FormatSpans("Let **x** = `1` ", Ink.Assistant);
        Require(spans.Any(s => s.Text == "x" && s.Ink == Ink.MarkdownStrong) &&
                spans.Any(s => s.Text == "1" && s.Ink == Ink.Code) &&
                spans[^1].Text.EndsWith(' '),
            "FormatSpans preserves inline styles and trailing space before inline math");
    }

    private static MarkdownLines.Row[] Render(string source, int width, MarkdownRenderOptions? options = null)
    {
        var md = new MarkdownLines();
        md.Project(source, width, options);
        return Enumerable.Range(0, md.Count).Select(i => md[i]).ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected [{expected}], got [{actual}]");
    }
}
