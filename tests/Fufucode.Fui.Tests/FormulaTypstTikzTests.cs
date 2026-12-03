using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Fufucode.Fui.Tests;

internal static class FormulaTypstTikzTests
{
    private static readonly ImageCells DarkCell = new(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);
    private static readonly ImageCells LightCell = new(10, 20, Foreground: 0x1E293B, Background: 0xF8FAFC);

    internal static void Run()
    {
        TestHdColorAndBrightness();
        TestExtendedLatexChemistryAndTextPainter();
        TestUnicodeMath();
        TestTikzT1AndPipeline();
        TestExternalTexGraceful();
        TestLiveTypstDocumentAndMath();
        TestCompactFormulaSizingAndModifiers();
        TestUltraSharpSsaaAndLinearSixel();
    }

    private static void TestHdColorAndBrightness()
    {
        // 1. Backward-compatible 4-arg Create produces crisp full-color SIXEL
        var basic = FormulaRaster.Create(@"E = mc^2 + \frac{1}{2}mv^2", true, 80, DarkCell);
        Check(basic is not null && basic.Strips.Count >= 1 && basic.Columns >= 4 && !basic.IsHalfBlock,
            "backward-compatible FormulaRaster.Create renders HD display formula");
        Check(basic!.Strips.Any(s => s.StartsWith("\x1bP0;1;0q", StringComparison.Ordinal) && s.EndsWith("\x1b\\", StringComparison.Ordinal)),
            "formula uses transparent P2=1 full-color SIXEL");

        // 2. Explicit colors (\color, \textcolor, \colorbox, xcolor palette & mixing) preserve real vivid RGB registers
        var colored = FormulaRaster.Create(
            @"\color{red}{a^2} + \textcolor{teal}{b^2} = \colorbox{amber}{c^2} + \textcolor{violet!70!sky}{\theta}",
            true, 90, DarkCell, new FormulaRenderOptions(IsDark: true));
        Check(colored is not null && colored.Strips.Count >= 1, "colored formula renders cleanly");
        var rgbPalette = ExtractSixelPaletteRgb(colored!.Strips);
        Check(rgbPalette.Any(c => c.R > c.G + 20 && c.R > c.B + 20), "SIXEL palette preserves vivid red channel");
        Check(rgbPalette.Any(c => c.G > c.R + 15 && c.B > c.R + 10), "SIXEL palette preserves vivid teal/cyan channel");
        Check(rgbPalette.Any(c => c.R > 65 && c.G > 50 && c.B < 45), "SIXEL palette preserves amber/gold channel");

        // 3. Dark-background contrast auto-lift & light-background auto-darken
        var darkBlack = LatexPreprocessor.ResolveColorRgb("black", isDark: true);
        var darkNavy = LatexPreprocessor.ResolveColorRgb("navy", isDark: true);
        var darkBlue = LatexPreprocessor.ResolveColorRgb("darkblue", isDark: true);
        Check(darkBlack is { } db && Luma(db) >= 180, "black auto-lifts to bright chalk on dark theme");
        Check(darkNavy is { } dn && Luma(dn) >= 120, "navy auto-lifts to legible luminance on dark theme");
        Check(darkBlue is { } dbl && Luma(dbl) >= 120, "darkblue auto-lifts to legible luminance on dark theme");
        var lightWhite = LatexPreprocessor.ResolveColorRgb("white", isDark: false);
        Check(lightWhite is { } lw && Luma(lw) < 80, "white auto-darkens on light theme");

        // Verify full named xcolor palette coverage
        foreach (var colorName in new[] { "orange", "teal", "violet", "sky", "emerald", "amber", "pink", "purple", "lime", "indigo", "slate", "gold" })
            Check(LatexPreprocessor.ResolveColorRgb(colorName, isDark: true) is not null, $"xcolor '{colorName}' resolves");

        // 4. Gamma-aware alpha coverage lift & brightness control
        var probeRgba = new byte[] { 200, 200, 200, 128 };
        FormulaRaster.ApplyAlphaCoverageLift(probeRgba, 1.15f);
        Check(probeRgba[3] > 180, $"gamma-aware alpha lift boosts mid-alpha 128 -> {probeRgba[3]}");

        var dim = FormulaRaster.Create(@"\int_0^\infty e^{-x^2}\,dx", true, 80, DarkCell,
            new FormulaRenderOptions(Brightness: 0.65f, IsDark: true));
        var bright = FormulaRaster.Create(@"\int_0^\infty e^{-x^2}\,dx", true, 80, DarkCell,
            new FormulaRenderOptions(Brightness: 1.35f, IsDark: true));
        Check(dim is not null && bright is not null, "dim and bright formulas render");
        var dimMaxLuma = ExtractSixelPaletteRgb(dim!.Strips).Max(c => c.R + c.G + c.B);
        var brightMaxLuma = ExtractSixelPaletteRgb(bright!.Strips).Max(c => c.R + c.G + c.B);
        Check(brightMaxLuma >= dimMaxLuma, $"higher Brightness yields >= palette brightness ({brightMaxLuma} vs {dimMaxLuma})");

        // 5. Semantic math coloring mode vs explicit mode
        var semOpt = new FormulaRenderOptions(ColorMode: "semantic", IsDark: true);
        var semLatex = LatexPreprocessor.PreprocessMath(@"\sum_{i=1}^n \sin(\alpha_i) + 42", semOpt);
        Check(semLatex.Contains("#FBBF24", StringComparison.Ordinal) &&
              semLatex.Contains("#38BDF8", StringComparison.Ordinal) &&
              semLatex.Contains("#C084FC", StringComparison.Ordinal) &&
              semLatex.Contains("#34D399", StringComparison.Ordinal),
            "semantic coloring tags operators, functions, Greek letters, and numbers");
        var semRaster = FormulaRaster.Create(@"\sum_{i=1}^n \sin(\alpha_i) + 42", true, 80, DarkCell, semOpt);
        Check(semRaster is not null && ExtractSixelPaletteRgb(semRaster.Strips).Count >= 8,
            "semantic-colored formula rasterizes cleanly to multi-color SIXEL");

        // Explicit \color prevents semantic auto-override
        var keepExplicit = LatexPreprocessor.PreprocessMath(@"\color{red}{\alpha + 1}", semOpt);
        Check(!keepExplicit.Contains("#C084FC", StringComparison.Ordinal), "explicit \\color disables semantic override");

        // 6. Scale multiplier & raised MaxSourceLength (4096)
        var normal = FormulaRaster.Create(@"x^2 + y^2 = r^2", true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        var large = FormulaRaster.Create(@"x^2 + y^2 = r^2", true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.6f));
        Check(normal is not null && large is not null && large.Columns >= normal.Columns,
            "MathScale enlarges rendered formula");

        var longSum = string.Join(" + ", Enumerable.Range(1, 55).Select(i => $@"a_{{{i}}}x^{{{i}}}"));
        Check(longSum.Length > 550 && longSum.Length < FormulaRaster.MaxSourceLength, "test formula exceeds legacy 512 limit");
        var longRaster = FormulaRaster.Create(longSum, true, 120, DarkCell);
        Check(longRaster is not null && longRaster.Strips.Count >= 1, "raised MaxSourceLength=4096 renders long formulas");

        // 7. TrueColor half-block fallback (cell == null and CreateHalfBlock / CreateHalfBlockRows)
        var hb = FormulaRaster.CreateHalfBlock(@"\frac{-b \pm \sqrt{b^2-4ac}}{2a}", true, 64, new FormulaRenderOptions(IsDark: true));
        Check(hb is not null && hb.IsHalfBlock && hb.Strips.Count >= 1 &&
              hb.Strips.All(s => s.Contains('▀') && !s.Contains("\x1bP", StringComparison.Ordinal)),
            "CreateHalfBlock renders TrueColor half-block rows without SIXEL escapes");

        var nullCellFallback = FormulaRaster.Create(@"E = mc^2", true, 60, cell: null, options: new FormulaRenderOptions(IsDark: false));
        Check(nullCellFallback is not null && nullCellFallback.IsHalfBlock && nullCellFallback.Strips.Any(s => s.Contains('▀')),
            "FormulaRaster.Create with null cell automatically uses TrueColor half-block fallback");

        var hbRows = FormulaRaster.CreateHalfBlockRows(@"\alpha^2 + \beta^2 = 1", true, 60);
        Check(hbRows.Length >= 1 && hbRows.All(r => r.Images is { Count: 1 }),
            "CreateHalfBlockRows produces ScreenRow[] ready for terminal layout");
    }

    private static void TestExtendedLatexChemistryAndTextPainter()
    {
        var opt = new FormulaRenderOptions(IsDark: true);

        // 1. AMS environments & macros
        string[] amsSamples =
        [
            @"\begin{align} f(x) &= x^2 + 1 \\ f'(x) &= 2x \end{align}",
            @"\begin{align*} a &\implies b \\ b &\iff c \end{align*}",
            @"\begin{gather*} \dfrac{1}{2} + \tfrac{3}{4} = \dfrac{5}{4} \\ \operatorname{softmax}(z)_i = \frac{e^{z_i}}{\sum_j e^{z_j}} \end{gather*}",
            @"\begin{equation} \begin{split} S &= \sum_{k=1}^n k \\ &= \frac{n(n+1)}{2} \end{split} \end{equation}",
            @"\begin{eqnarray} y &=& mx + b \end{eqnarray}",
            @"\mathbb{R}^n \to \mathbb{C}, \quad \operatorname*{arg\,max}_{x \in \mathbb{R}} f(x)"
        ];
        foreach (var sample in amsSamples)
        {
            var r = FormulaRaster.Create(sample, true, 90, DarkCell, opt);
            Check(r is not null && r.Strips.Count >= 1, "AMS formula renders: " + sample[..Math.Min(42, sample.Length)]);
        }

        // 2. C2 Chemistry (\ce{...} mhchem subset)
        var h2so4 = LatexPreprocessor.ExpandChemistry(@"\ce{H2SO4}");
        Check(h2so4.Contains(@"\mathrm{H}_{2}", StringComparison.Ordinal) && h2so4.Contains(@"\mathrm{SO}_{4}", StringComparison.Ordinal),
            "\\ce{H2SO4} compiles to upright elements and subscripts");

        var feoh2 = LatexPreprocessor.ExpandChemistry(@"\ce{Fe(OH)2}");
        Check(feoh2.Contains(@"(\mathrm{OH})_{2}", StringComparison.Ordinal), "\\ce{Fe(OH)2} preserves parenthesized group subscript");

        var precip = LatexPreprocessor.ExpandChemistry(@"\ce{Ba^2+ + SO4^2- -> BaSO4 v}");
        Check(precip.Contains("^{2+}", StringComparison.Ordinal) && precip.Contains("^{2-}", StringComparison.Ordinal) &&
              precip.Contains(@"\longrightarrow", StringComparison.Ordinal) && precip.Contains(@"\downarrow", StringComparison.Ordinal),
            "\\ce precipitate reaction compiles charges, arrow, and precipitate down-arrow");

        var haber = LatexPreprocessor.ExpandChemistry(@"\ce{N2 + 3H2 <=>[\text{高温}] 2NH3}");
        Check(haber.Contains(@"\xrightleftharpoons{\text{高温}}", StringComparison.Ordinal),
            "\\ce equilibrium compiles annotated harpoons");

        var gasAndBonds = LatexPreprocessor.ExpandChemistry(@"\ce{CaCO3 -> CaO + CO2 ^} \quad \ce{H-C#C-H}");
        Check(gasAndBonds.Contains(@"\uparrow", StringComparison.Ordinal) && gasAndBonds.Contains(@"\equiv", StringComparison.Ordinal),
            "\\ce gas up-arrow and triple bond compile cleanly");

        foreach (var chem in new[]
        {
            @"\ce{H2SO4}",
            @"\ce{Fe(OH)2}",
            @"\ce{Ba^2+ + SO4^2- -> BaSO4 v}",
            @"\ce{N2 + 3H2 <=>[\text{高温}] 2NH3}",
            @"\ce{H-C#C-H}"
        })
        {
            var r = FormulaRaster.Create(chem, true, 90, DarkCell, opt);
            Check(r is not null && r.Strips.Count >= 1, "chemistry renders to SIXEL: " + chem);
        }

        // 3. Skia Composite Rendering Layer (\boxed, \fcolorbox, \cancel/\bcancel/\xcancel, \xrightarrow/\xleftarrow, \overbrace/\underbrace, \overset/\underset, array rules)
        string[] composites =
        [
            @"\boxed{E = mc^2}",
            @"\fcolorbox{sky}{slate}{a^2 + b^2 = c^2}",
            @"\frac{\cancel{x}(x+1)}{\cancel{x}} + \bcancel{y} + \xcancel{z}",
            @"A \xrightarrow[\text{cat}]{\Delta} B \xleftarrow{g} C",
            @"\overbrace{x + x + \cdots + x}^{n\text{ times}} = \underbrace{n \cdot x}_{\text{product}}",
            @"a \overset{?}{=} b \quad \underset{x \to 0}{\lim} \frac{\sin x}{x} = 1",
            @"\begin{array}{c|cc} x & y & z \\ \hline 1 & 2 & 3 \\ 4 & 5 & 6 \end{array}"
        ];
        foreach (var comp in composites)
        {
            var pre = LatexPreprocessor.PreprocessMath(comp, opt);
            Check(LatexPreprocessor.NeedsCompositeRendering(pre), "composite detected for: " + comp[..Math.Min(36, comp.Length)]);
            var r = FormulaRaster.Create(comp, true, 90, DarkCell, opt);
            Check(r is not null && r.Strips.Count >= 1, "composite renders cleanly to SIXEL: " + comp[..Math.Min(36, comp.Length)]);
        }

        // 4. Mixed LaTeX text+math via CSharpMath.SkiaSharp.TextPainter
        var mixedDoc = """
            \begin{theorem}[Pythagoras]
            For a right triangle with legs $a, b$ and hypotenuse $c$, we have \color{sky}{$a^2 + b^2 = c^2$}.
            \end{theorem}
            \textbf{Corollary.} Setting $a=3, b=4$ gives \textit{exact integer} $$c = \sqrt{3^2 + 4^2} = 5$$
            \begin{proof}
            Immediate from area decomposition.
            \end{proof}
            """;
        Check(LatexPreprocessor.IsMixedLatexDocument(mixedDoc), "mixed LaTeX text+math detected");
        var textRaster = FormulaRaster.RenderTextBlock(mixedDoc, 80, DarkCell, opt);
        Check(textRaster is not null && textRaster.Strips.Count >= 2, "TextPainter renders mixed LaTeX document to SIXEL");
        var unifiedMixed = FormulaRaster.RenderUnified(mixedDoc, true, 80, DarkCell, opt, languageHint: "latex");
        Check(unifiedMixed is not null && unifiedMixed.Strips.Count >= 2, "RenderUnified routes mixed latex block to TextPainter");
    }

    private static void TestUnicodeMath()
    {
        // Simple inline formulas -> crisp Unicode + CanRenderCrispInline == true
        Check(UnicodeMath.Format("a^2+b^2=c^2") == "a²+b²=c²", "Pythagoras superscripts");
        Check(UnicodeMath.Format(@"\alpha + \beta \le \gamma") == "α + β ≤ γ", "Greek + relation");
        Check(UnicodeMath.Format(@"x_i \in \mathbb{R}") == "xᵢ ∈ ℝ", "subscript + blackboard bold R");
        Check(UnicodeMath.Format(@"\forall x \in \mathbb{N}, x \ge 0") == "∀ x ∈ ℕ, x ≥ 0", "quantifier + N");
        Check(UnicodeMath.Format(@"\ce{H2SO4}") == "H₂SO₄", "UnicodeMath handles \\ce chemistry");

        Check(UnicodeMath.CanRenderCrispInline("a^2+b^2=c^2"), "simple polynomial qualifies for crisp Unicode inline");
        Check(UnicodeMath.CanRenderCrispInline(@"\alpha + \beta \le \gamma"), "Greek inequality qualifies for crisp Unicode inline");
        Check(UnicodeMath.CanRenderCrispInline(@"x_i \in \mathbb{R}"), "subscript + R qualifies for crisp Unicode inline");

        // Complex/tall constructs -> CanRenderCrispInline == false (upgrade to HD SIXEL in InlineMode == "auto")
        Check(!UnicodeMath.CanRenderCrispInline(@"\frac{a+b}{c+d}"), "fraction routes to HD SIXEL");
        Check(!UnicodeMath.CanRenderCrispInline(@"\begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix}"), "matrix routes to HD SIXEL");
        Check(!UnicodeMath.CanRenderCrispInline(@"\int_0^\infty e^{-x^2}\,dx"), "integral routes to HD SIXEL");
        Check(!UnicodeMath.CanRenderCrispInline(@"\sum_{i=1}^n i^2"), "summation routes to HD SIXEL");
        Check(!UnicodeMath.CanRenderCrispInline(@"\boxed{x=1}"), "boxed routes to HD SIXEL");
        Check(!UnicodeMath.CanRenderCrispInline(@"\color{red}{x}"), "colored math routes to HD SIXEL");

        // Styled spans & TrueColor ANSI serialization
        var spans = UnicodeMath.FormatSpans(@"\textcolor{red}{\alpha} + \textbf{x}");
        Check(spans.Count >= 2 && spans.Any(s => s.Text.Contains('α') && s.Ink == Ink.Error) &&
              spans.Any(s => s.Ink == Ink.MarkdownStrong), "FormatSpans preserves color and bold spans");
        var ansi = UnicodeMath.FormatAnsi(@"\textcolor{sky}{\alpha} + \beta");
        Check(ansi.Contains("\x1b[38;2;", StringComparison.Ordinal) && ansi.Contains('α'),
            "FormatAnsi emits TrueColor 24-bit SGR escapes");

        // Typst-math -> Unicode fallback formatter
        var typstUni = UnicodeMath.FormatTypstFallback(@"$ sum_(i=1)^n i^2 <= oo, x_i in RR $");
        Check(typstUni.Contains('∑') && typstUni.Contains('²') && typstUni.Contains('≤') &&
              typstUni.Contains('∞') && typstUni.Contains('∈') && typstUni.Contains('ℝ'),
            $"Typst Unicode fallback formats cleanly (got: {typstUni})");
        var typstFrac = UnicodeMath.FormatTypstFallback("frac(1, 2) + sqrt(x) + alpha -> beta");
        Check(typstFrac.Contains('½') && typstFrac.Contains('√') && typstFrac.Contains('α') && typstFrac.Contains('→'),
            $"Typst fallback handles frac/sqrt/symbols (got: {typstFrac})");
    }

    private static void TestTikzT1AndPipeline()
    {
        var tikzDiagram = """
            \begin{tikzpicture}[scale=1.2, >=stealth]
              % Coordinate grid and axes
              \draw[slate, dotted, step=1] (0,0) grid (4,3);
              \draw[->, thick, sky] (0,0) -- (4.4,0) node[right] {$x$};
              \draw[->, thick, sky] (0,0) -- (0,3.4) node[above] {$y$};
              % Filled circle & Bezier curve
              \filldraw[fill=teal, fill opacity=0.35, draw=emerald, very thick] (2,1.5) circle (0.8);
              \draw[amber, dashed, thick] (0,0) .. controls (1,2.8) and (3,0.4) .. (4,2.6);
              % Foreach loop with coordinate math & math node labels
              \foreach \i in {0, 1, 2} {
                \node[circle, draw=violet, fill=indigo, fill opacity=0.4, inner sep=3pt] (P\i) at (\i*1.5+0.5, 0.7) {$v_\i$};
              }
              \draw[<->, rose, thick] (P0) -- node[above, midway] {$\alpha$} (P1);
              \draw[orange, ultra thick] (3.1, 2.0) rectangle (3.9, 2.8);
              \draw[pink, thick] (2,1.5) arc (0:120:1.1);
            \end{tikzpicture}
            """;

        Check(TikzRaster.IsTikzSource(tikzDiagram), "TikZ source detected");

        // T1 builtin SIXEL rendering
        var t1Sixel = TikzRaster.RenderWithFallback(tikzDiagram, 80, DarkCell,
            new FormulaRenderOptions(TikzMode: "builtin", IsDark: true), out var engineUsed);
        Check(t1Sixel is not null && !t1Sixel.IsHalfBlock && t1Sixel.Strips.Count >= 4 && engineUsed == "t1-builtin",
            $"TikZ T1 builtin renders rich diagram to SIXEL (engine={engineUsed}, strips={t1Sixel?.Strips.Count})");
        var palette = ExtractSixelPaletteRgb(t1Sixel!.Strips);
        Check(palette.Count >= 12, $"TikZ T1 preserves rich multi-color palette ({palette.Count} colors)");

        // T1 builtin half-block fallback (cell == null)
        var t1Hb = TikzRaster.RenderWithFallback(tikzDiagram, 64, cell: null,
            new FormulaRenderOptions(TikzMode: "builtin", IsDark: true));
        Check(t1Hb is not null && t1Hb.IsHalfBlock && t1Hb.Strips.Count >= 4 &&
              t1Hb.Strips.All(s => s.Contains('▀') && !s.Contains("\x1bP", StringComparison.Ordinal)),
            "TikZ T1 supports TrueColor half-block fallback when SIXEL unavailable");

        // Light theme rendering
        var t1Light = TikzRaster.RenderBuiltin(@"\draw[->, thick, blue] (0,0) -- (3,2) node[above] {$\vec{v}$};", 60, LightCell,
            new FormulaRenderOptions(IsDark: false));
        Check(t1Light is not null && t1Light.Strips.Count >= 1, "TikZ T1 renders cleanly on light theme");

        // Unified facade routing for TikZ
        var unified = FormulaRaster.RenderUnified(tikzDiagram, true, 80, DarkCell,
            new FormulaRenderOptions(TikzMode: "auto", IsDark: true), languageHint: "tikz");
        Check(unified is not null && unified.Strips.Count >= 4, "FormulaRaster.RenderUnified routes tikz blocks");

        // TikzMode == "tex" gracefully falls back to T1 if local TeX isn't installed (never crashes!)
        var texMode = TikzRaster.RenderWithFallback(@"\draw[->, thick] (0,0) -- (2,1);", 60, DarkCell,
            new FormulaRenderOptions(TikzMode: "tex", IsDark: true), out var texEngine);
        Check(texMode is not null && (texEngine == "t2-tex" || texEngine.StartsWith("t1-builtin", StringComparison.Ordinal)),
            $"TikzMode=tex succeeds via T2 or falls back cleanly to T1 ({texEngine})");
    }

    private static void TestExternalTexGraceful()
    {
        // Toolchain detection never throws
        var tc = ExternalTexRaster.DetectToolchain();
        var summary = ExternalTexRaster.GetDiagnosticSummary();
        Check(!string.IsNullOrWhiteSpace(summary), $"ExternalTex diagnostic summary non-empty: {summary}");

        // Security check: refuses \write18 / file I/O primitives
        Check(ExternalTexRaster.ContainsUnsafeTexPrimitive(@"\immediate\write18{calc}"), "blocks \\write18");
        Check(ExternalTexRaster.ContainsUnsafeTexPrimitive(@"\openout\file=pwn.txt"), "blocks \\openout");
        Check(ExternalTexRaster.ContainsUnsafeTexPrimitive(@"\input{/etc/passwd}"), "blocks absolute \\input");
        var blocked = ExternalTexRaster.RenderStandaloneLatex(@"\write18{echo hi}", 60, DarkCell, null, out var secDiag);
        Check(blocked is null && secDiag.Contains("安全", StringComparison.Ordinal), "unsafe TeX rejected with diagnostic");

        // Wrapper builds valid standalone template with theme color
        var wrapped = ExternalTexRaster.WrapTikzDocument(@"\draw (0,0) -- (1,1);", isDark: true);
        Check(wrapped.Contains(@"\documentclass[border=4pt]{standalone}", StringComparison.Ordinal) &&
              wrapped.Contains(@"\begin{tikzpicture}", StringComparison.Ordinal) &&
              wrapped.Contains("F4F8FF", StringComparison.Ordinal),
            "ExternalTex wrapper emits standalone TikZ template with dark-theme foreground");

        // Graceful behavior when TeX toolchain is absent
        if (!tc.IsAvailable)
        {
            var missing = ExternalTexRaster.RenderTikz(@"\draw (0,0) -- (2,1);", 60, DarkCell, null, out var diag);
            Check(missing is null && !string.IsNullOrWhiteSpace(diag),
                $"ExternalTex reports clean diagnostic when TeX binaries missing ({diag})");
        }
    }

    private static void TestLiveTypstDocumentAndMath()
    {
        TypstRaster.BinaryOverrideForTests = null;
        TypstRaster.ClearCache();

        var typstBin = TypstRaster.DetectBinary(forceRefresh: true);
        Check(typstBin is not null && File.Exists(typstBin),
            $"live typst binary detected (expected C:\\Users\\mio\\.cargo\\bin\\typst.exe, got: {typstBin ?? "<null>"})");

        // 1. Live full ```typst document (heading + table + colored box + equation)
        var typstDoc = """
            = Typst Engine Check
            #table(
              columns: 2,
              [*Method*], [*Complexity*],
              [FFT], [$O(n log n)$],
              [SSAA], [$O(4 w h)$],
            )
            #rect(stroke: rgb("#38BDF8"), inset: 6pt)[
              $ integral_0^oo e^(-x^2) dif x = sqrt(pi) / 2 $
            ]
            """;
        var docRaster = TypstRaster.RenderDocument(typstDoc, 80, DarkCell, new FormulaRenderOptions(IsDark: true), out var docDiag);
        Check(docRaster is not null && docRaster.Strips.Count >= 3 && !docRaster.IsHalfBlock,
            $"live Typst document compiled & rasterized to SIXEL (diag={docDiag}, strips={docRaster?.Strips.Count})");

        // Also half-block mode (cell == null) for Typst document
        var docHb = TypstRaster.RenderDocument(typstDoc, 64, cell: null, new FormulaRenderOptions(IsDark: true));
        Check(docHb is not null && docHb.IsHalfBlock && docHb.Strips.All(s => s.Contains('▀') && !s.Contains("\x1bP", StringComparison.Ordinal)),
            "live Typst document renders TrueColor half-block rows when SIXEL is unavailable");

        // 2. Live first-class Typst Math syntax (display + inline)
        var mathExpr = "$ sum_(i=1)^n i^2 = (n(n+1)(2n+1)) / 6 $";
        var okDisplay = TypstRaster.TryRenderMath(mathExpr, display: true, 80, DarkCell,
            new FormulaRenderOptions(IsDark: true), out var displayRaster, out var displayUnicode, out var mathDiag);
        Check(okDisplay && displayRaster is not null && displayRaster.Strips.Count >= 1 &&
              displayRaster.Strips[0].StartsWith("\x1bP0;1;0q", StringComparison.Ordinal),
            $"live Typst display math compiled to SIXEL (diag={mathDiag})");
        Check(displayUnicode.Contains('∑') && displayUnicode.Contains('²'),
            "Typst math also populates Unicode fallback string");

        var okInline = TypstRaster.TryRenderMath("alpha^2 + beta^2 = gamma^2", display: false, 80, DarkCell,
            new FormulaRenderOptions(IsDark: true), out var inlineRaster, out _, out var inlineDiag);
        Check(okInline && inlineRaster is not null && inlineRaster.Strips.Count >= 1,
            $"live Typst inline math compiled to SIXEL (diag={inlineDiag})");

        // 3. LRU Cache hit verification (second call must be instantaneous)
        var sw = Stopwatch.StartNew();
        var cached = TypstRaster.RenderMath(mathExpr, display: true, 80, DarkCell, new FormulaRenderOptions(IsDark: true));
        sw.Stop();
        Check(cached is not null && cached.Strips.Count == displayRaster!.Strips.Count && sw.ElapsedMilliseconds < 25,
            $"Typst LRU cache serves repeated frame instantly ({sw.ElapsedMilliseconds}ms)");

        // 4. Unified facade routing for Typst documents and Typst math syntax
        var uniDoc = FormulaRaster.RenderUnified(typstDoc, true, 80, DarkCell, new FormulaRenderOptions(IsDark: true), languageHint: "typst");
        Check(uniDoc is not null && uniDoc.Strips.Count >= 3, "RenderUnified routes languageHint='typst' to TypstRaster");

        var uniMath = FormulaRaster.RenderUnified("sum_(i=1)^n i^2", true, 80, DarkCell,
            new FormulaRenderOptions(MathSyntax: "typst", IsDark: true));
        Check(uniMath is not null && uniMath.Strips.Count >= 1, "RenderUnified routes MathSyntax='typst' to TypstRaster.RenderMath");

        // 5. Graceful fallback when `typst` binary is absent on another machine
        try
        {
            TypstRaster.BinaryOverrideForTests = "";
            Check(!TypstRaster.IsAvailable, "override simulates absent typst binary");

            var noDoc = TypstRaster.RenderDocument(typstDoc, 80, DarkCell, null, out var absentDocDiag);
            Check(noDoc is null && !string.IsNullOrWhiteSpace(absentDocDiag),
                "RenderDocument returns null + diagnostic gracefully when typst missing");

            var okFallback = TypstRaster.TryRenderMath("$ sum_(i=1)^n i^2 <= oo $", true, 80, DarkCell, null,
                out var fbRaster, out var fbUni, out var fbDiag);
            Check(!okFallback && fbRaster is not null && fbRaster.Strips.Count == 0 &&
                  !string.IsNullOrWhiteSpace(fbRaster.UnicodeFallback) &&
                  fbUni.Contains('∑') && fbUni.Contains('²') && fbUni.Contains('∞') &&
                  !string.IsNullOrWhiteSpace(fbDiag),
                $"Typst math gracefully falls back to UnicodeMath when typst missing (fallback='{fbUni}')");
            var fbRows = fbRaster!.ToScreenRows();
            Check(fbRows.Length == 1 && fbRows[0].Text == fbUni,
                "fallback FormulaRaster.ToScreenRows() emits crisp Unicode row");
        }
        finally
        {
            TypstRaster.BinaryOverrideForTests = null;
        }
    }

    private static void TestCompactFormulaSizingAndModifiers()
    {
        // 1. HiDPI compact default: $$E = mc^2$$ should fit comfortably in <= 2 terminal rows at 1.0x
        var hidpiCell = new ImageCells(14, 30, Foreground: 0xF2F1EE, Background: 0x10141A);
        var defaultEq = FormulaRaster.Create(@"E = mc^2", display: true, 80, hidpiCell, new FormulaRenderOptions(Scale: 1.0f));
        var shrunkEq = FormulaRaster.Create(@"E = mc^2", display: true, 80, hidpiCell, new FormulaRenderOptions(Scale: 0.5f));
        Check(defaultEq is not null && !defaultEq.IsHalfBlock && defaultEq.Strips.Count is >= 1 and <= 2,
            $"HiDPI E=mc^2 renders compactly in <= 2 rows at 1.0x (got {defaultEq?.Strips.Count})");
        Check(shrunkEq is not null, "HiDPI E=mc^2 renders at Scale=0.5f");
        var okDefPx = TryGetSixelPixels(defaultEq!.Strips, out var defW, out var defH);
        var okSmallPx = TryGetSixelPixels(shrunkEq!.Strips, out var smallW, out var smallH);
        Check(okDefPx && okSmallPx &&
              (shrunkEq.Columns < defaultEq.Columns || smallW < defW) &&
              smallH <= defH,
            $"Scale=0.5f shrinks HiDPI formula below 1.0x ({defW}x{defH} -> {smallW}x{smallH}, cols {defaultEq.Columns}->{shrunkEq.Columns})");

        // 2. ExtractLeadingSizeScale + CSharpMath compatibility for \tiny..\Huge & \scalebox
        Check(MathF.Abs(LatexPreprocessor.ExtractLeadingSizeScale(@"\tiny x^2", out var tinyBody) - 0.60f) < 0.01f && tinyBody == "x^2",
            "ExtractLeadingSizeScale peels \\tiny");
        Check(MathF.Abs(LatexPreprocessor.ExtractLeadingSizeScale(@"{\small x^2}", out var smallBody) - 0.88f) < 0.01f && smallBody == "x^2",
            "ExtractLeadingSizeScale unwraps outer brace group around \\small");
        Check(MathF.Abs(LatexPreprocessor.ExtractLeadingSizeScale(@"\scalebox{0.6}{x^2 + 1}", out var sbBody) - 0.60f) < 0.01f && sbBody == "x^2 + 1",
            "ExtractLeadingSizeScale peels outer \\scalebox");
        Check(MathF.Abs(LatexPreprocessor.ExtractLeadingSizeScale(@"{a + b}^2", out var unchangedBody) - 1.0f) < 0.01f && unchangedBody == "{a + b}^2",
            "ExtractLeadingSizeScale leaves non-directive braces untouched");

        const string sampleExpr = @"\frac{a^2 + b^2}{c + d}";
        var rBase = FormulaRaster.Create(sampleExpr, true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        var rTiny = FormulaRaster.Create(@"\tiny " + sampleExpr, true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        var rSmall = FormulaRaster.Create(@"\small " + sampleExpr, true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        var rLarge = FormulaRaster.Create(@"\Large " + sampleExpr, true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        var rScalebox = FormulaRaster.Create(@"\scalebox{0.6}{" + sampleExpr + "}", true, 90, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        Check(rBase is not null && rTiny is not null && rSmall is not null && rLarge is not null && rScalebox is not null,
            "all LaTeX size commands and \\scalebox render cleanly without CSharpMath errors");
        var okBase = TryGetSixelPixels(rBase!.Strips, out var bw, out var bh);
        var okTiny = TryGetSixelPixels(rTiny!.Strips, out var tw, out var th);
        var okSmall = TryGetSixelPixels(rSmall!.Strips, out var sw, out var sh);
        var okLarge = TryGetSixelPixels(rLarge!.Strips, out var lw, out var lh);
        var okSb = TryGetSixelPixels(rScalebox!.Strips, out var sbw, out var sbh);
        Check(okBase && okTiny && okSmall && okLarge && okSb &&
              tw < sw && sw < bw && bw < lw &&
              th <= sh && sh <= bh && bh <= lh &&
              sbw < bw && sbh < bh,
            $"size commands order pixels monotonically (tiny={tw}x{th}, small={sw}x{sh}, base={bw}x{bh}, Large={lw}x{lh}, scalebox={sbw}x{sbh})");

        // 3. Typst & TikZ scale down cleanly without double scaling
        var tikzNorm = TikzRaster.RenderBuiltin(@"\draw[thick, cyan] (0,0) rectangle (4,2);", 80, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
        var tikzSmall = TikzRaster.RenderBuiltin(@"\draw[thick, cyan] (0,0) rectangle (4,2);", 80, DarkCell, new FormulaRenderOptions(Scale: 0.6f));
        Check(tikzNorm is not null && tikzSmall is not null, "TikZ renders at 1.0x and 0.6x");
        var okTn = TryGetSixelPixels(tikzNorm!.Strips, out var tnw, out var tnh);
        var okTs = TryGetSixelPixels(tikzSmall!.Strips, out var tsw, out var tsh);
        Check(okTn && okTs && tsw < tnw && tsh < tnh,
            $"TikZ scales proportionally at 0.6x ({tnw}x{tnh} -> {tsw}x{tsh})");

        if (TypstRaster.IsAvailable)
        {
            var typNorm = TypstRaster.RenderMath(@"sum_(i=1)^n i^2 = (n(n+1)(2n+1)) / 6", true, 80, DarkCell, new FormulaRenderOptions(Scale: 1.0f));
            var typSmall = TypstRaster.RenderMath(@"sum_(i=1)^n i^2 = (n(n+1)(2n+1)) / 6", true, 80, DarkCell, new FormulaRenderOptions(Scale: 0.6f));
            Check(typNorm is not null && typSmall is not null, "Typst math renders at 1.0x and 0.6x");
            var okYn = TryGetSixelPixels(typNorm!.Strips, out var ynw, out var ynh);
            var okYs = TryGetSixelPixels(typSmall!.Strips, out var ysw, out var ysh);
            Check(okYn && okYs && ysw < ynw && ysh <= ynh,
                $"Typst math scales smoothly at 0.6x ({ynw}x{ynh} -> {ysw}x{ysh})");
        }
    }

    private static void TestUltraSharpSsaaAndLinearSixel()
    {
        // 1. Adaptive 4x/3x/2x SSAA factor selection
        Check(FormulaRaster.GetSsaaFactor(240, 48) == 4 &&
              FormulaRaster.GetSsaaFactor(1000, 600) == 3 &&
              FormulaRaster.GetSsaaFactor(1600, 1000) == 2,
            "FormulaRaster.GetSsaaFactor selects 4x for normal/compact formulas and steps down safely for huge canvases");

        // 2. Non-clipping coverage curve preserves upper-edge anti-aliasing gradation (128..255)
        var probe = new byte[] { 200, 200, 200, 128, 200, 200, 200, 200, 200, 200, 200, 230, 200, 200, 200, 255 };
        FormulaRaster.ApplyAlphaCoverageLift(probe, 1.15f);
        byte a128 = probe[3], a200 = probe[7], a230 = probe[11], a255 = probe[15];
        Check(a128 > 180 && a128 < a200 && a200 < a230 && a230 < a255 && a255 == 255,
            $"non-clipping coverage curve keeps smooth monotonic gradation ({a128} < {a200} < {a230} < {a255})");

        // 3. Linear-light blending yields physically accurate brighter mid-alpha vs naive sRGB lerp (~131)
        var blended = SixelImage.BlendChannelLinear(244, 18, 128);
        Check(blended > 165, $"SixelImage.BlendChannelLinear preserves linear luminance on stroke edges (got {blended})");

        // 4. Multi-color semantic formula (> 6 colors) + per-strip crisp SIXEL encoding without dithering
        var semComplex = FormulaRaster.Create(
            @"\sum_{k=1}^{n} \int_0^\infty \frac{\sin(\alpha_k x) + \cos(\beta_k y)}{e^{x^2 + y^2} + 42}\,dx",
            display: true, 90, DarkCell, new FormulaRenderOptions(ColorMode: "semantic", IsDark: true));
        Check(semComplex is not null && semComplex.Strips.Count >= 1 &&
              ExtractSixelPaletteRgb(semComplex.Strips).Count >= 10,
            "semantic multi-color formula renders cleanly at 4x SSAA via dither-free per-strip SIXEL");

        // Verify per-strip crisp mode handles > 254 unique colors without throwing or corrupting strips
        const int gradW = 300, gradH = 20;
        var gradRgba = new byte[gradW * gradH * 4];
        for (var y = 0; y < gradH; y++)
            for (var x = 0; x < gradW; x++)
            {
                var idx = (y * gradW + x) * 4;
                gradRgba[idx] = (byte)(x * 255 / gradW);
                gradRgba[idx + 1] = (byte)(y * 255 / gradH);
                gradRgba[idx + 2] = (byte)(((x + y) * 255) / (gradW + gradH));
                gradRgba[idx + 3] = 255;
            }
        var crispGrad = SixelImage.EncodeColorStrips(gradRgba, gradW, gradH, DarkCell, alphaCutoff: 8, allowDither: false);
        Check(crispGrad.Length == 1 && crispGrad[0].StartsWith("\x1bP0;1;0q\"1;1;300;20", StringComparison.Ordinal),
            "per-strip dither-free SIXEL handles > 254 gradient colors cleanly");
    }

    private static bool TryGetSixelPixels(IReadOnlyList<string> strips, out int maxWidth, out int totalHeight)
    {
        maxWidth = 0;
        totalHeight = 0;
        var rx = new Regex(@"""1;1;(\d+);(\d+)");
        foreach (var s in strips)
        {
            if (string.IsNullOrEmpty(s)) continue;
            var m = rx.Match(s);
            if (!m.Success) return false;
            maxWidth = Math.Max(maxWidth, int.Parse(m.Groups[1].Value));
            totalHeight += int.Parse(m.Groups[2].Value);
        }
        return maxWidth > 0 && totalHeight > 0;
    }

    private static List<(int R, int G, int B)> ExtractSixelPaletteRgb(IReadOnlyList<string> strips)
    {
        var colors = new List<(int, int, int)>();
        var rx = new Regex(@"#\d+;2;(\d+);(\d+);(\d+)");
        foreach (var s in strips)
        {
            foreach (Match m in rx.Matches(s))
                colors.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)));
        }
        return colors;
    }

    private static double Luma(int rgb) =>
        0.2126 * ((rgb >> 16) & 255) + 0.7152 * ((rgb >> 8) & 255) + 0.0722 * (rgb & 255);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FormulaTypstTikzTests failed: " + message);
    }
}
