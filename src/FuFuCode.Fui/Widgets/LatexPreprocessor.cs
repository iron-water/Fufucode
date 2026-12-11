using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FuFuCode.Fui;

// Preprocesses LaTeX formulas & mixed text+math documents before CSharpMath rendering:
// - Normalizes \textcolor, \color, \colorbox, \fcolorbox with rich xcolor palette + dark/light contrast auto-lift
// - Optional Semantic Math Coloring mode (operators, Greek, functions, numbers, brackets)
// - Rewrites AMS environments (align/gather/equation/split/eqnarray/dcases) & macros (\dfrac/\tfrac/\operatorname/\implies)
// - Compiles C2 chemistry (\ce{...} mhchem subset: formulas, ions, charges, bonds, gas/precipitate, equilibria)
// - Detects composite Skia-drawn constructs (\boxed, \cancel, \xrightarrow, \overbrace/\underbrace, \overset/\underset, array rules)
internal static partial class LatexPreprocessor
{
    private static readonly Dictionary<string, int> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        // Classic xcolor / LaTeX base palette (tuned for crisp vivid display)
        ["red"] = 0xF87171,
        ["green"] = 0x4ADE80,
        ["blue"] = 0x60A5FA,
        ["cyan"] = 0x22D3EE,
        ["magenta"] = 0xE879F9,
        ["yellow"] = 0xFACC15,
        ["black"] = 0x111827,
        ["white"] = 0xF8FAFC,
        ["gray"] = 0x94A3B8,
        ["grey"] = 0x94A3B8,
        ["darkgray"] = 0x475569,
        ["darkgrey"] = 0x475569,
        ["lightgray"] = 0xCBD5E1,
        ["lightgrey"] = 0xCBD5E1,
        ["brown"] = 0xD97706,
        ["lime"] = 0xA3E635,
        ["olive"] = 0x84CC16,
        ["orange"] = 0xFB923C,
        ["pink"] = 0xF472B6,
        ["purple"] = 0xC084FC,
        ["teal"] = 0x2DD4BF,
        ["violet"] = 0xA78BFA,
        // Extended Tailwind / modern scientific palette
        ["sky"] = 0x38BDF8,
        ["emerald"] = 0x34D399,
        ["amber"] = 0xFBBF24,
        ["indigo"] = 0x818CF8,
        ["slate"] = 0x94A3B8,
        ["gold"] = 0xF59E0B,
        ["rose"] = 0xFB7185,
        ["crimson"] = 0xF43F5E,
        ["coral"] = 0xFB7185,
        ["turquoise"] = 0x2DD4BF,
        ["aqua"] = 0x22D3EE,
        ["navy"] = 0x1E3A8A,
        ["darkblue"] = 0x1D4ED8,
        ["darkgreen"] = 0x15803D,
        ["darkred"] = 0xB91C1C,
        ["maroon"] = 0x991B1B,
        ["lavender"] = 0xC4B5FD,
        ["mint"] = 0x6EE7B7,
        ["peach"] = 0xFDBA74,
        ["silver"] = 0xCBD5E1,
        ["ivory"] = 0xFEF9C3,
        ["fuchsia"] = 0xE879F9,
        ["plum"] = 0xC084FC,
        ["salmon"] = 0xFCA5A5,
        ["khaki"] = 0xFDE047,
        ["royalblue"] = 0x3B82F6,
        ["forestgreen"] = 0x22C55E,
        ["steelblue"] = 0x38BDF8,
        ["chocolate"] = 0xEA580C
    };

    private static readonly Dictionary<string, int> LightThemeNamedOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = 0xDC2626,
        ["green"] = 0x16A34A,
        ["blue"] = 0x2563EB,
        ["cyan"] = 0x0891B2,
        ["magenta"] = 0xC026D3,
        ["yellow"] = 0xCA8A04,
        ["orange"] = 0xEA580C,
        ["teal"] = 0x0D9488,
        ["violet"] = 0x7C3AED,
        ["purple"] = 0x9333EA,
        ["sky"] = 0x0284C7,
        ["emerald"] = 0x059669,
        ["amber"] = 0xD97706,
        ["pink"] = 0xDB2777,
        ["lime"] = 0x65A30D,
        ["indigo"] = 0x4F46E5,
        ["gold"] = 0xB45309
    };

    private static readonly HashSet<string> SemanticOperators = new(StringComparer.Ordinal)
    {
        "sum", "prod", "coprod", "int", "iint", "iiint", "iiiint", "oint",
        "lim", "limsup", "liminf", "bigcup", "bigcap", "bigoplus", "bigotimes",
        "nabla", "partial"
    };

    private static readonly HashSet<string> SemanticFunctions = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "cot", "sec", "csc",
        "arcsin", "arccos", "arctan", "sinh", "cosh", "tanh", "coth",
        "log", "ln", "lg", "exp", "det", "max", "min", "sup", "inf",
        "gcd", "lcm", "arg", "dim", "ker", "deg", "hom", "Pr", "tr", "sgn"
    };

    private static readonly HashSet<string> SemanticGreek = new(StringComparer.Ordinal)
    {
        "alpha", "beta", "gamma", "delta", "epsilon", "varepsilon", "zeta", "eta",
        "theta", "vartheta", "iota", "kappa", "varkappa", "lambda", "mu", "nu", "xi",
        "pi", "varpi", "rho", "varrho", "sigma", "varsigma", "tau", "upsilon",
        "phi", "varphi", "chi", "psi", "omega",
        "Gamma", "Delta", "Theta", "Lambda", "Xi", "Pi", "Sigma", "Upsilon", "Phi", "Psi", "Omega"
    };

    private static readonly HashSet<string> CompositeMacros = new(StringComparer.Ordinal)
    {
        "boxed", "fbox", "fcolorbox", "cancel", "bcancel", "xcancel",
        "xrightarrow", "xleftarrow", "xrightleftharpoons", "xleftrightarrow", "xRightarrow", "xLeftarrow",
        "overbrace", "underbrace", "overset", "underset", "stackrel"
    };

    [GeneratedRegex(@"\\(begin|end)\{(align|align\*|eqnarray|eqnarray\*|flalign|flalign\*|split|gather|gather\*|gathered|multline|multline\*|equation|equation\*|displaymath|dcases|smallmatrix)\}")]
    private static partial Regex AmsEnvRegex();

    [GeneratedRegex(@"\\begin\{alignat\*?\}\{[^}]*\}")]
    private static partial Regex AlignatBeginRegex();

    [GeneratedRegex(@"\\end\{alignat\*?\}")]
    private static partial Regex AlignatEndRegex();

    internal static string PreprocessMath(string latex, FormulaRenderOptions options)
    {
        if (string.IsNullOrWhiteSpace(latex)) return "";
        var s = latex.Trim();

        // 0. Expand user macro definitions (\def, \gdef, \newcommand, \renewcommand, \DeclareMathOperator).
        s = ExpandMacros(s);

        // 0.5. Strip any remaining LaTeX font-size declarations & \scalebox wrappers so CSharpMath never chokes.
        s = StripFontSizeDeclarations(s);

        // 1. Expand C2 chemistry \ce{...} first so generated LaTeX passes through macro & color passes.
        if (s.Contains(@"\ce", StringComparison.Ordinal))
            s = ExpandChemistry(s);

        // 2. Rewrite AMS environments & macros into CSharpMath-compatible forms.
        s = RewriteAmsAndMacros(s);

        // 3. Rewrite \textcolor, \color, \colorbox, \fcolorbox with named xcolor palette & contrast auto-lift.
        var hadExplicitColor = ContainsExplicitColor(s);
        s = RewriteColorCommands(s, options.IsDark);

        // 4. Optional semantic math coloring when enabled and user did not specify explicit colors.
        if (!hadExplicitColor &&
            string.Equals(options.ColorMode, "semantic", StringComparison.OrdinalIgnoreCase))
        {
            s = ApplySemanticColoring(s, options.IsDark);
        }

        return s.Trim();
    }

    internal static bool NeedsCompositeRendering(string preprocessedLatex)
    {
        if (string.IsNullOrEmpty(preprocessedLatex)) return false;
        foreach (var macro in CompositeMacros)
        {
            if (ContainsCommand(preprocessedLatex, macro))
                return true;
        }
        // Check \begin{array}{...} with \hline or vertical rule '|'
        var idx = preprocessedLatex.IndexOf(@"\begin{array}", StringComparison.Ordinal);
        if (idx >= 0)
        {
            if (preprocessedLatex.Contains(@"\hline", StringComparison.Ordinal)) return true;
            var specStart = idx + @"\begin{array}".Length;
            while (specStart < preprocessedLatex.Length && preprocessedLatex[specStart] == ' ') specStart++;
            if (specStart < preprocessedLatex.Length && preprocessedLatex[specStart] == '{')
            {
                var specEnd = UnicodeMath.FindMatchingBrace(preprocessedLatex, specStart);
                if (specEnd > specStart && preprocessedLatex.AsSpan(specStart + 1, specEnd - specStart - 1).Contains('|'))
                    return true;
            }
        }
        return false;
    }

    internal static bool IsMixedLatexDocument(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        source = ExpandMacros(source);
        if (source.Contains(@"\begin{tikzpicture}", StringComparison.Ordinal)) return false;
        // Explicit text-mode commands or paragraph breaks
        if (ContainsCommand(source, "textbf") || ContainsCommand(source, "textit") ||
            ContainsCommand(source, "emph") || ContainsCommand(source, "par") ||
            ContainsCommand(source, "section") || ContainsCommand(source, "subsection") ||
            source.Contains(@"\begin{theorem}", StringComparison.OrdinalIgnoreCase) ||
            source.Contains(@"\begin{lemma}", StringComparison.OrdinalIgnoreCase) ||
            source.Contains(@"\begin{proof}", StringComparison.OrdinalIgnoreCase) ||
            source.Contains(@"\begin{definition}", StringComparison.OrdinalIgnoreCase) ||
            source.Contains(@"\begin{remark}", StringComparison.OrdinalIgnoreCase))
            return true;

        // Contains embedded $...$ or $$...$$ alongside prose words outside math
        if (source.Contains('$'))
        {
            var outsideMath = StripDollarMath(source);
            if (outsideMath.Any(char.IsLetter)) return true;
        }
        return false;
    }

    internal static string PrepareForTextPainter(string source, bool isDark)
    {
        var s = ExpandMacros(source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim());

        // Normalize theorem-like environments into styled paragraphs for TextPainter.
        s = RewriteTextEnvironment(s, "theorem", "Theorem.");
        s = RewriteTextEnvironment(s, "lemma", "Lemma.");
        s = RewriteTextEnvironment(s, "proposition", "Proposition.");
        s = RewriteTextEnvironment(s, "corollary", "Corollary.");
        s = RewriteTextEnvironment(s, "definition", "Definition.");
        s = RewriteTextEnvironment(s, "remark", "Remark.");
        s = RewriteTextEnvironment(s, "example", "Example.");
        s = RewriteTextEnvironment(s, "proof", "Proof.", suffix: @" $\blacksquare$");

        // Section headings -> bold paragraph headers
        s = RewriteSingleArgMacro(s, "section*", arg => @"\textbf{" + arg + @"}\par ");
        s = RewriteSingleArgMacro(s, "section", arg => @"\textbf{" + arg + @"}\par ");
        s = RewriteSingleArgMacro(s, "subsection*", arg => @"\textbf{" + arg + @"}\par ");
        s = RewriteSingleArgMacro(s, "subsection", arg => @"\textbf{" + arg + @"}\par ");
        s = RewriteSingleArgMacro(s, "emph", arg => @"\textit{" + arg + "}");

        // Blank lines -> \par
        s = Regex.Replace(s, @"\n\s*\n+", @"\par ");

        // Expand \ce{...} and rewrite colors and AMS macros inside $...$ / $$...$$ segments as well as text-level colors.
        if (s.Contains(@"\ce", StringComparison.Ordinal))
            s = ExpandChemistry(s);
        s = RewriteColorCommands(s, isDark);
        s = RewriteMathInsideText(s);

        return s;
    }

    // ─── Color Resolution & Auto-Lift ────────────────────────────────────────

    internal static int? ResolveColorRgb(string colorSpec, string? model = null, bool isDark = true, bool isBackground = false)
    {
        if (string.IsNullOrWhiteSpace(colorSpec)) return null;
        var val = colorSpec.Trim();
        int? raw = ResolveRawColorRgb(val, model?.Trim(), isDark);
        if (raw is not { } rgb) return null;
        if (isBackground) return rgb;
        return EnsureContrast(rgb, isDark);
    }

    internal static string FormatHex(int rgb) => $"#{(rgb >> 16) & 255:X2}{(rgb >> 8) & 255:X2}{rgb & 255:X2}";

    private static int? ResolveRawColorRgb(string val, string? model, bool isDark)
    {
        switch (model)
        {
            case "HTML":
                return TryParseHex(val, out var htmlRgb) ? htmlRgb : null;
            case "RGB":
            {
                var parts = val.Split(',');
                if (parts.Length == 3 &&
                    double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) &&
                    double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var g) &&
                    double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
                    return PackRgb(r, g, b);
                return null;
            }
            case "rgb":
            {
                var parts = val.Split(',');
                if (parts.Length == 3 &&
                    double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) &&
                    double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var g) &&
                    double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
                    return PackRgb(r * 255, g * 255, b * 255);
                return null;
            }
            case "gray":
                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var gv))
                    return PackRgb(gv * 255, gv * 255, gv * 255);
                return null;
            case "cmyk":
            {
                var parts = val.Split(',');
                if (parts.Length == 4 &&
                    double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var c) &&
                    double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) &&
                    double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                    double.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var k))
                    return PackRgb(255 * (1 - c) * (1 - k), 255 * (1 - m) * (1 - k), 255 * (1 - y) * (1 - k));
                return null;
            }
        }

        if (val.StartsWith('#'))
            return TryParseHex(val[1..], out var hexRgb) ? hexRgb : null;

        // xcolor mix syntax: e.g. "red!60!blue" or "teal!50"
        if (val.Contains('!'))
        {
            var parts = val.Split('!');
            var current = LookupNamed(parts[0].Trim(), isDark);
            if (current is null) return null;
            double r = (current.Value >> 16) & 255;
            double g = (current.Value >> 8) & 255;
            double b = current.Value & 255;
            for (var i = 1; i < parts.Length; i += 2)
            {
                if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                    return null;
                var p = Math.Clamp(pct, 0, 100) / 100.0;
                var other = i + 1 < parts.Length && !string.IsNullOrWhiteSpace(parts[i + 1])
                    ? LookupNamed(parts[i + 1].Trim(), isDark)
                    : 0xFFFFFF;
                if (other is null) return null;
                var or = (other.Value >> 16) & 255;
                var og = (other.Value >> 8) & 255;
                var ob = other.Value & 255;
                r = r * p + or * (1 - p);
                g = g * p + og * (1 - p);
                b = b * p + ob * (1 - p);
            }
            return PackRgb(r, g, b);
        }

        var named = LookupNamed(val, isDark);
        if (named is not null) return named;

        // Bare 6-digit hex without '#'
        if (val.Length == 6 && TryParseHex(val, out var bareHex)) return bareHex;
        return null;
    }

    private static int? LookupNamed(string name, bool isDark)
    {
        if (!isDark && LightThemeNamedOverrides.TryGetValue(name, out var lightRgb))
            return lightRgb;
        if (NamedColors.TryGetValue(name, out var rgb))
            return rgb;
        if (name.StartsWith('#') && TryParseHex(name[1..], out var hex))
            return hex;
        return null;
    }

    internal static int EnsureContrast(int rgb, bool isDark)
    {
        var r = (rgb >> 16) & 255;
        var g = (rgb >> 8) & 255;
        var b = rgb & 255;
        var luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;

        if (isDark && luma < 95)
        {
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var spread = max - min;
            if (spread < 24 || (max < 48 && spread < 32))
            {
                // Dark neutral (black, darkgray, #111, #0F172A) -> crisp bright chalk on dark terminals
                return 0xE2E8F0;
            }
            // Lift chromatic dark colors (navy, darkblue, darkgreen, darkred, pure #0000FF) preserving hue!
            var scale = 235.0 / Math.Max(1, max);
            var lr = Math.Min(255.0, r * scale);
            var lg = Math.Min(255.0, g * scale);
            var lb = Math.Min(255.0, b * scale);
            // Mix gently with bright pastel white if still dark (e.g. pure blue has low perceptual luminance)
            var liftedLuma = 0.2126 * lr + 0.7152 * lg + 0.0722 * lb;
            if (liftedLuma < 135)
            {
                var t = Math.Clamp((135.0 - liftedLuma) / (255.0 - liftedLuma), 0.15, 0.58);
                lr = lr + (255 - lr) * t;
                lg = lg + (255 - lg) * t;
                lb = lb + (255 - lb) * t;
            }
            return PackRgb(lr, lg, lb);
        }

        if (!isDark && luma > 215)
        {
            var spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            if (spread < 18) return 0x1E293B;
            return PackRgb(r * 0.62, g * 0.58, b * 0.50);
        }

        return rgb;
    }

    private static bool TryParseHex(string hex, out int rgb)
    {
        rgb = 0;
        if (hex.Length == 3)
        {
            if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var shortVal))
            {
                var r = ((shortVal >> 8) & 0xF) * 17;
                var g = ((shortVal >> 4) & 0xF) * 17;
                var b = (shortVal & 0xF) * 17;
                rgb = (r << 16) | (g << 8) | b;
                return true;
            }
            return false;
        }
        if (hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var val))
        {
            rgb = val & 0xFFFFFF;
            return true;
        }
        return false;
    }

    private static int PackRgb(double r, double g, double b) =>
        (Math.Clamp((int)Math.Round(r), 0, 255) << 16) |
        (Math.Clamp((int)Math.Round(g), 0, 255) << 8) |
        Math.Clamp((int)Math.Round(b), 0, 255);

    private static double RelativeLuminance(int rgb) =>
        0.2126 * ((rgb >> 16) & 255) + 0.7152 * ((rgb >> 8) & 255) + 0.0722 * (rgb & 255);

    // ─── Color Command Rewriting ─────────────────────────────────────────────

    private static bool ContainsExplicitColor(string s) =>
        ContainsCommand(s, "color") || ContainsCommand(s, "textcolor") ||
        ContainsCommand(s, "colorbox") || ContainsCommand(s, "fcolorbox");

    private static string RewriteColorCommands(string src, bool isDark)
    {
        var sb = new StringBuilder(src.Length + 32);
        var i = 0;
        while (i < src.Length)
        {
            if (src[i] == '\\')
            {
                var cmdStart = i;
                var cmd = ReadAlphaCommand(src, ref i);
                if (cmd is "textcolor" or "color")
                {
                    var model = TryReadBracketArg(src, ref i);
                    if (TryReadBraceArg(src, ref i, out var colorSpec))
                    {
                        var rgb = ResolveColorRgb(colorSpec, model, isDark, isBackground: false);
                        var hex = rgb is { } c ? FormatHex(c) : colorSpec;
                        SkipSpaces(src, ref i);
                        if (i < src.Length && src[i] == '{')
                        {
                            TryReadBraceArg(src, ref i, out var body);
                            sb.Append(@"\color{").Append(hex).Append("}{").Append(RewriteColorCommands(body, isDark)).Append('}');
                        }
                        else
                        {
                            // Switch-style \color{red} x + y until end of current group/string
                            var restStart = i;
                            var depth = 0;
                            while (i < src.Length)
                            {
                                if (src[i] == '\\') { i += Math.Min(2, src.Length - i); continue; }
                                if (src[i] == '{') depth++;
                                else if (src[i] == '}')
                                {
                                    if (depth == 0) break;
                                    depth--;
                                }
                                i++;
                            }
                            var body = src[restStart..i];
                            sb.Append(@"\color{").Append(hex).Append("}{").Append(RewriteColorCommands(body, isDark)).Append('}');
                        }
                        continue;
                    }
                    sb.Append(src, cmdStart, i - cmdStart);
                    continue;
                }
                if (cmd == "colorbox")
                {
                    var model = TryReadBracketArg(src, ref i);
                    if (TryReadBraceArg(src, ref i, out var bgSpec) &&
                        TryReadBraceArg(src, ref i, out var body))
                    {
                        var bgRgb = ResolveColorRgb(bgSpec, model, isDark, isBackground: true);
                        var bgHex = bgRgb is { } bc ? FormatHex(bc) : bgSpec;
                        var processedBody = RewriteColorCommands(body, isDark);
                        // Ensure readable foreground ink if a bright colorbox is drawn on a dark terminal
                        if (bgRgb is { } bgVal && !ContainsExplicitColor(processedBody))
                        {
                            var bgLuma = RelativeLuminance(bgVal);
                            if (bgLuma > 155 && isDark)
                                processedBody = @"\color{#0F172A}{" + processedBody + "}";
                            else if (bgLuma < 100 && !isDark)
                                processedBody = @"\color{#F8FAFC}{" + processedBody + "}";
                        }
                        sb.Append(@"\colorbox{").Append(bgHex).Append("}{").Append(processedBody).Append('}');
                        continue;
                    }
                    sb.Append(src, cmdStart, i - cmdStart);
                    continue;
                }
                if (cmd == "fcolorbox")
                {
                    var borderModel = TryReadBracketArg(src, ref i);
                    if (TryReadBraceArg(src, ref i, out var borderSpec))
                    {
                        var bgModel = TryReadBracketArg(src, ref i);
                        if (TryReadBraceArg(src, ref i, out var bgSpec) &&
                            TryReadBraceArg(src, ref i, out var body))
                        {
                            var borderRgb = ResolveColorRgb(borderSpec, borderModel, isDark, isBackground: false);
                            var bgRgb = ResolveColorRgb(bgSpec, bgModel, isDark, isBackground: true);
                            var borderHex = borderRgb is { } bdc ? FormatHex(bdc) : borderSpec;
                            var bgHex = bgRgb is { } bgc ? FormatHex(bgc) : bgSpec;
                            var processedBody = RewriteColorCommands(body, isDark);
                            if (bgRgb is { } bgVal && !ContainsExplicitColor(processedBody))
                            {
                                var bgLuma = RelativeLuminance(bgVal);
                                if (bgLuma > 155 && isDark)
                                    processedBody = @"\color{#0F172A}{" + processedBody + "}";
                                else if (bgLuma < 100 && !isDark)
                                    processedBody = @"\color{#F8FAFC}{" + processedBody + "}";
                            }
                            sb.Append(@"\fcolorbox{").Append(borderHex).Append("}{").Append(bgHex).Append("}{").Append(processedBody).Append('}');
                            continue;
                        }
                    }
                    sb.Append(src, cmdStart, i - cmdStart);
                    continue;
                }

                sb.Append(src, cmdStart, i - cmdStart);
                continue;
            }
            sb.Append(src[i++]);
        }
        return sb.ToString();
    }

    // ─── Bounded Cycle-Safe Macro Expansion (\def / \newcommand / \DeclareMathOperator) ─

    private const int MaxMacroDefinitions = 16;
    private const int MaxMacroPasses = 8;
    private const int MaxMacroOutputLength = 8192;

    private sealed record LatexMacro(int ArgCount, string? DefaultOptional, string Body);

    internal static string ExpandMacros(string src)
    {
        if (string.IsNullOrEmpty(src) || !src.Contains('\\')) return src;
        if (!src.Contains(@"\def", StringComparison.Ordinal) &&
            !src.Contains(@"\gdef", StringComparison.Ordinal) &&
            !src.Contains(@"\newcommand", StringComparison.Ordinal) &&
            !src.Contains(@"\renewcommand", StringComparison.Ordinal) &&
            !src.Contains(@"\providecommand", StringComparison.Ordinal) &&
            !src.Contains(@"\DeclareMathOperator", StringComparison.Ordinal))
        {
            return src;
        }

        var (macros, current) = ExtractMacroDefinitions(src);
        if (macros.Count == 0) return current;

        for (var pass = 0; pass < MaxMacroPasses; pass++)
        {
            var sb = new StringBuilder(Math.Min(MaxMacroOutputLength, current.Length + 64));
            var changed = false;
            var aborted = false;
            var i = 0;

            while (i < current.Length)
            {
                if (current[i] == '\\')
                {
                    if (i + 1 < current.Length && current[i + 1] == '\\')
                    {
                        if (sb.Length + 2 > MaxMacroOutputLength) { aborted = true; break; }
                        sb.Append(@"\\");
                        i += 2;
                        continue;
                    }

                    var cmdStart = i;
                    var pos = i;
                    var cmd = ReadAlphaCommand(current, ref pos);
                    if (cmd.Length > 0 && macros.TryGetValue(cmd, out var macro) &&
                        TrySubstituteMacro(current, ref pos, macro, out var expanded))
                    {
                        if (sb.Length + expanded.Length > MaxMacroOutputLength) { aborted = true; break; }
                        sb.Append(expanded);
                        changed = true;
                        i = pos;
                        continue;
                    }

                    var tokenLen = pos - cmdStart;
                    if (sb.Length + tokenLen > MaxMacroOutputLength) { aborted = true; break; }
                    sb.Append(current, cmdStart, tokenLen);
                    i = pos;
                    continue;
                }

                if (sb.Length + 1 > MaxMacroOutputLength) { aborted = true; break; }
                sb.Append(current[i++]);
            }

            if (aborted || !changed) break;
            current = sb.ToString();
        }

        return current;
    }

    private static readonly (string Command, float Factor)[] FontSizeCommands =
    [
        ("tiny", 0.60f),
        ("scriptsize", 0.70f),
        ("footnotesize", 0.80f),
        ("small", 0.88f),
        ("normalsize", 1.00f),
        ("large", 1.15f),
        ("Large", 1.30f),
        ("LARGE", 1.50f),
        ("huge", 1.75f),
        ("Huge", 2.00f)
    ];

    internal static float ExtractLeadingSizeScale(string latex, out string stripped)
    {
        if (string.IsNullOrWhiteSpace(latex))
        {
            stripped = "";
            return 1.0f;
        }

        var s = latex.Trim();
        var scale = 1.0f;
        for (var iter = 0; iter < 16; iter++)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '{' && UnicodeMath.FindMatchingBrace(s, 0) == s.Length - 1)
            {
                var inner = s[1..^1].Trim();
                if (StartsWithLeadingSizeDirective(inner))
                {
                    s = inner;
                    continue;
                }
            }

            if (TryPeelScalebox(s, out var sbFactor, out var sbBody))
            {
                scale *= sbFactor;
                s = sbBody;
                continue;
            }

            if (s.StartsWith('\\'))
            {
                var pos = 0;
                var cmd = ReadAlphaCommand(s, ref pos);
                var matched = false;
                foreach (var (name, factor) in FontSizeCommands)
                {
                    if (string.Equals(cmd, name, StringComparison.Ordinal))
                    {
                        scale *= factor;
                        s = s[pos..];
                        matched = true;
                        break;
                    }
                }
                if (matched) continue;
            }

            break;
        }

        stripped = s.Trim();
        if (stripped.Length == 0) stripped = latex.Trim();
        return Math.Clamp(scale, 0.35f, 2.5f);
    }

    private static bool StartsWithLeadingSizeDirective(string s)
    {
        var probe = s.TrimStart();
        while (probe.Length >= 2 && probe[0] == '{' && UnicodeMath.FindMatchingBrace(probe, 0) == probe.Length - 1)
            probe = probe[1..^1].TrimStart();
        if (!probe.StartsWith('\\')) return false;
        var pos = 0;
        var cmd = ReadAlphaCommand(probe, ref pos);
        if (string.Equals(cmd, "scalebox", StringComparison.Ordinal)) return true;
        foreach (var (name, _) in FontSizeCommands)
        {
            if (string.Equals(cmd, name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool TryPeelScalebox(string s, out float factor, out string body)
    {
        factor = 1.0f;
        body = s;
        if (!s.StartsWith('\\')) return false;
        var pos = 0;
        var cmd = ReadAlphaCommand(s, ref pos);
        if (!string.Equals(cmd, "scalebox", StringComparison.Ordinal)) return false;

        if (!TryReadBraceArg(s, ref pos, out var factorText)) return false;
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        if (pos < s.Length && s[pos] == '[')
        {
            var closeBracket = s.IndexOf(']', pos + 1);
            if (closeBracket > pos) pos = closeBracket + 1;
        }
        if (!TryReadBraceArg(s, ref pos, out var innerBody)) return false;
        if (pos < s.Length && !string.IsNullOrWhiteSpace(s[pos..])) return false;

        if (!float.TryParse(factorText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
            !float.IsFinite(parsed) || parsed <= 0f)
            return false;

        factor = parsed;
        body = innerBody;
        return true;
    }

    private static string StripFontSizeDeclarations(string src)
    {
        var s = src;
        foreach (var (name, _) in FontSizeCommands)
            s = ReplaceCommandToken(s, name, "");

        // Also unwrap any remaining inline \scalebox{factor}{body} so CSharpMath never rejects it.
        const string needle = @"\scalebox";
        if (!s.Contains(needle, StringComparison.Ordinal)) return s;
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var found = s.IndexOf(needle, i, StringComparison.Ordinal);
            if (found < 0) { sb.Append(s, i, s.Length - i); break; }
            var after = found + needle.Length;
            if (after < s.Length && char.IsAsciiLetter(s[after]))
            {
                sb.Append(s, i, after - i);
                i = after;
                continue;
            }
            var parsePos = after;
            if (TryReadBraceArg(s, ref parsePos, out _))
            {
                while (parsePos < s.Length && char.IsWhiteSpace(s[parsePos])) parsePos++;
                if (parsePos < s.Length && s[parsePos] == '[')
                {
                    var closeBracket = s.IndexOf(']', parsePos + 1);
                    if (closeBracket > parsePos) parsePos = closeBracket + 1;
                }
                if (TryReadBraceArg(s, ref parsePos, out var body))
                {
                    sb.Append(s, i, found - i);
                    sb.Append('{').Append(body).Append('}');
                    i = parsePos;
                    continue;
                }
            }
            sb.Append(s, i, after - i);
            i = after;
        }
        return sb.ToString();
    }

    private static (Dictionary<string, LatexMacro> Macros, string Stripped) ExtractMacroDefinitions(string src)
    {
        var macros = new Dictionary<string, LatexMacro>(StringComparer.Ordinal);
        var sb = new StringBuilder(src.Length);
        var i = 0;

        while (i < src.Length)
        {
            if (src[i] == '\\')
            {
                if (i + 1 < src.Length && src[i + 1] == '\\')
                {
                    sb.Append(@"\\");
                    i += 2;
                    continue;
                }

                var cmdStart = i;
                var pos = i;
                var cmd = ReadAlphaCommand(src, ref pos);
                if (cmd is "def" or "gdef")
                {
                    if (TryParseDefDirective(src, ref pos, out var name, out var def))
                    {
                        RegisterMacro(macros, name, def, overwrite: true);
                        i = ConsumeRemovedDirectiveTrailer(src, pos, sb);
                        continue;
                    }
                }
                else if (cmd is "newcommand" or "renewcommand" or "providecommand")
                {
                    if (TryParseNewCommandDirective(src, ref pos, out var name, out var def))
                    {
                        RegisterMacro(macros, name, def, overwrite: cmd == "renewcommand");
                        i = ConsumeRemovedDirectiveTrailer(src, pos, sb);
                        continue;
                    }
                }
                else if (cmd == "DeclareMathOperator")
                {
                    if (TryParseDeclareMathOperatorDirective(src, ref pos, out var name, out var def))
                    {
                        RegisterMacro(macros, name, def, overwrite: true);
                        i = ConsumeRemovedDirectiveTrailer(src, pos, sb);
                        continue;
                    }
                }

                sb.Append(src, cmdStart, pos - cmdStart);
                i = pos;
                continue;
            }

            sb.Append(src[i++]);
        }

        return (macros, sb.ToString());
    }

    private static void RegisterMacro(Dictionary<string, LatexMacro> macros, string name, LatexMacro def, bool overwrite)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (macros.ContainsKey(name))
        {
            if (overwrite) macros[name] = def;
            return;
        }
        if (macros.Count < MaxMacroDefinitions)
            macros[name] = def;
    }

    private static bool TryParseDefDirective(string src, ref int pos, out string name, out LatexMacro def)
    {
        name = "";
        def = default!;
        var p = pos;
        SkipMacroWhitespace(src, ref p);
        if (!TryReadMacroNameToken(src, ref p, out name)) return false;

        var argCount = 0;
        SkipSpaces(src, ref p);
        while (p < src.Length && src[p] == '#')
        {
            if (p + 1 >= src.Length || src[p + 1] < '1' || src[p + 1] > '9') return false;
            var expected = '1' + argCount;
            if (src[p + 1] != expected) return false;
            argCount++;
            p += 2;
            SkipSpaces(src, ref p);
        }

        if (!TryReadBraceArgAllowNewlines(src, ref p, out var body)) return false;
        def = new LatexMacro(argCount, null, body);
        pos = p;
        return true;
    }

    private static bool TryParseNewCommandDirective(string src, ref int pos, out string name, out LatexMacro def)
    {
        name = "";
        def = default!;
        var p = pos;
        if (p < src.Length && src[p] == '*') p++;
        SkipMacroWhitespace(src, ref p);

        if (p < src.Length && src[p] == '{')
        {
            if (!TryReadBraceArgAllowNewlines(src, ref p, out var rawName)) return false;
            var trimmed = rawName.Trim();
            var np = 0;
            if (!TryReadMacroNameToken(trimmed, ref np, out name) || np != trimmed.Length) return false;
        }
        else if (!TryReadMacroNameToken(src, ref p, out name))
        {
            return false;
        }

        SkipMacroWhitespace(src, ref p);
        var argCount = 0;
        if (TryReadBracketArg(src, ref p) is { } countText)
        {
            if (!int.TryParse(countText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out argCount) ||
                argCount is < 0 or > 9)
                return false;
        }

        string? defaultOpt = null;
        if (argCount >= 1)
        {
            SkipMacroWhitespace(src, ref p);
            defaultOpt = TryReadBracketArg(src, ref p);
        }

        SkipMacroWhitespace(src, ref p);
        if (!TryReadBraceArgAllowNewlines(src, ref p, out var body)) return false;
        def = new LatexMacro(argCount, defaultOpt, body);
        pos = p;
        return true;
    }

    private static bool TryParseDeclareMathOperatorDirective(string src, ref int pos, out string name, out LatexMacro def)
    {
        name = "";
        def = default!;
        var p = pos;
        var starred = false;
        if (p < src.Length && src[p] == '*')
        {
            starred = true;
            p++;
        }
        SkipMacroWhitespace(src, ref p);

        if (p < src.Length && src[p] == '{')
        {
            if (!TryReadBraceArgAllowNewlines(src, ref p, out var rawName)) return false;
            var trimmed = rawName.Trim();
            var np = 0;
            if (!TryReadMacroNameToken(trimmed, ref np, out name) || np != trimmed.Length) return false;
        }
        else if (!TryReadMacroNameToken(src, ref p, out name))
        {
            return false;
        }

        SkipMacroWhitespace(src, ref p);
        if (!TryReadBraceArgAllowNewlines(src, ref p, out var op)) return false;
        var body = starred ? @"\operatorname*{" + op + "}" : @"\operatorname{" + op + "}";
        def = new LatexMacro(0, null, body);
        pos = p;
        return true;
    }

    private static bool TrySubstituteMacro(string src, ref int pos, LatexMacro macro, out string expanded)
    {
        expanded = "";
        if (macro.ArgCount == 0)
        {
            expanded = macro.Body;
            return true;
        }

        var args = new string[macro.ArgCount];
        var idx = 0;
        var p = pos;
        if (macro.DefaultOptional is not null)
        {
            var opt = TryReadBracketArg(src, ref p);
            args[0] = opt ?? macro.DefaultOptional;
            idx = 1;
        }

        for (; idx < macro.ArgCount; idx++)
        {
            if (!TryReadMacroCallArg(src, ref p, out args[idx]))
                return false;
        }

        var body = macro.Body;
        var sb = new StringBuilder(body.Length + 16);
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '#' && i + 1 < body.Length && body[i + 1] >= '1' && body[i + 1] <= '9')
            {
                var argIdx = body[i + 1] - '1';
                if ((uint)argIdx < (uint)args.Length)
                {
                    sb.Append(args[argIdx]);
                    i++;
                    continue;
                }
            }
            sb.Append(body[i]);
        }

        expanded = sb.ToString();
        pos = p;
        return true;
    }

    private static bool TryReadMacroCallArg(string src, ref int pos, out string arg)
    {
        arg = "";
        var p = pos;
        SkipMacroWhitespace(src, ref p);
        if (p >= src.Length) return false;
        if (src[p] == '{')
        {
            if (!TryReadBraceArg(src, ref p, out arg)) return false;
            pos = p;
            return true;
        }
        if (src[p] == '\\')
        {
            var start = p;
            ReadAlphaCommand(src, ref p);
            arg = src[start..p];
            pos = p;
            return true;
        }
        arg = src[p++].ToString();
        pos = p;
        return true;
    }

    private static bool TryReadMacroNameToken(string src, ref int pos, out string name)
    {
        name = "";
        if (pos >= src.Length || src[pos] != '\\') return false;
        var p = pos + 1;
        if (p >= src.Length || !char.IsAsciiLetter(src[p])) return false;
        var start = p;
        while (p < src.Length && char.IsAsciiLetter(src[p])) p++;
        name = src[start..p];
        pos = p;
        return true;
    }

    private static bool TryReadBraceArgAllowNewlines(string src, ref int pos, out string content)
    {
        content = "";
        var save = pos;
        SkipMacroWhitespace(src, ref pos);
        if (pos >= src.Length || src[pos] != '{') { pos = save; return false; }
        var end = UnicodeMath.FindMatchingBrace(src, pos);
        if (end < 0) { pos = save; return false; }
        content = src[(pos + 1)..end];
        pos = end + 1;
        return true;
    }

    private static int ConsumeRemovedDirectiveTrailer(string src, int pos, StringBuilder alreadyEmitted)
    {
        var p = pos;
        while (p < src.Length && src[p] is ' ' or '\t') p++;
        if (p < src.Length && src[p] == '\r') p++;
        if (p < src.Length && src[p] == '\n' &&
            (alreadyEmitted.Length == 0 || alreadyEmitted[^1] == '\n'))
        {
            p++;
        }
        return p;
    }

    private static void SkipMacroWhitespace(string src, ref int pos)
    {
        while (pos < src.Length && src[pos] is ' ' or '\t' or '\r' or '\n') pos++;
    }

    // ─── AMS Environment & Macro Rewriting ───────────────────────────────────

    private static string RewriteAmsAndMacros(string s)
    {
        // alignat / alignat* take a column-count brace argument before the body
        s = AlignatBeginRegex().Replace(s, @"\begin{aligned}");
        s = AlignatEndRegex().Replace(s, @"\end{aligned}");

        // Normalize eqnarray '&=&' -> '&= ' before rewriting env name
        if (s.Contains("eqnarray", StringComparison.Ordinal))
            s = Regex.Replace(s, @"&\s*([=<>≤≥≠≈≡]|\\[a-zA-Z]+)\s*&", "&$1 ");

        // Map unsupported AMS environments to CSharpMath-native equivalents
        s = AmsEnvRegex().Replace(s, m =>
        {
            var kind = m.Groups[1].Value; // begin or end
            var env = m.Groups[2].Value;
            return env switch
            {
                "align" or "align*" or "eqnarray" or "eqnarray*" or "flalign" or "flalign*" or "split" =>
                    $@"\{kind}{{aligned}}",
                "gather" or "gather*" or "gathered" or "multline" or "multline*" =>
                    $@"\{kind}{{matrix}}",
                "equation" or "equation*" or "displaymath" => "",
                "dcases" => $@"\{kind}{{cases}}",
                "smallmatrix" => $@"\{kind}{{matrix}}",
                _ => m.Value
            };
        });

        // Strip equation metadata commands unsupported in CSharpMath
        s = StripSingleArgMacro(s, "label");
        s = ReplaceCommandToken(s, "nonumber", "");
        s = ReplaceCommandToken(s, "notag", "");

        // Macro aliases
        s = ReplaceCommandToken(s, "dfrac", @"\displaystyle\frac");
        s = ReplaceCommandToken(s, "tfrac", @"\textstyle\frac");
        s = ReplaceCommandToken(s, "cfrac", @"\displaystyle\frac");
        s = ReplaceCommandToken(s, "dbinom", @"\displaystyle\binom");
        s = ReplaceCommandToken(s, "tbinom", @"\textstyle\binom");
        s = ReplaceCommandToken(s, "implies", @"\Longrightarrow");
        s = ReplaceCommandToken(s, "impliedby", @"\Longleftarrow");
        s = ReplaceCommandToken(s, "iff", @"\Longleftrightarrow");
        s = ReplaceCommandToken(s, "Bbb", @"\mathbb");
        s = ReplaceCommandToken(s, "bm", @"\mathbf");
        s = ReplaceCommandToken(s, "boldsymbol", @"\mathbf");
        s = ReplaceCommandToken(s, "pmb", @"\mathbf");
        s = ReplaceCommandToken(s, "textbf", @"\mathbf");
        s = ReplaceCommandToken(s, "textit", @"\mathit");
        s = ReplaceCommandToken(s, "textrm", @"\mathrm");
        s = ReplaceCommandToken(s, "textnormal", @"\mathrm");
        s = ReplaceCommandToken(s, "mbox", @"\text");
        s = ReplaceCommandToken(s, "hbox", @"\text");
        s = ReplaceCommandToken(s, "varnothing", @"\emptyset");
        s = ReplaceCommandToken(s, "dots", @"\ldots");
        s = ReplaceCommandToken(s, "dotsc", @"\ldots");
        s = ReplaceCommandToken(s, "dotsb", @"\cdots");
        s = ReplaceCommandToken(s, "dotsm", @"\cdots");
        s = ReplaceCommandToken(s, "dotsi", @"\cdots");
        s = ReplaceCommandToken(s, "lvert", "|");
        s = ReplaceCommandToken(s, "rvert", "|");
        s = ReplaceCommandToken(s, "lVert", @"\|");
        s = ReplaceCommandToken(s, "rVert", @"\|");
        s = ReplaceCommandToken(s, "Vert", @"\|");
        s = ReplaceCommandToken(s, "vert", "|");
        s = ReplaceCommandToken(s, "land", @"\wedge");
        s = ReplaceCommandToken(s, "lor", @"\vee");
        s = ReplaceCommandToken(s, "lnot", @"\neg");
        s = ReplaceCommandToken(s, "gets", @"\leftarrow");
        s = ReplaceCommandToken(s, "coloneqq", ":=");
        s = ReplaceCommandToken(s, "eqqcolon", "=:");
        s = ReplaceCommandToken(s, "triangleq", @"\overset{\triangle}{=}");
        s = ReplaceCommandToken(s, "leqslant", @"\leq");
        s = ReplaceCommandToken(s, "geqslant", @"\geq");
        s = ReplaceCommandToken(s, "slashed", @"\cancel");

        // \operatorname*{foo} and \operatorname{foo} -> \mathrm{foo}
        s = RewriteSingleArgMacro(s, "operatorname*", arg => @"\mathrm{" + arg + "}");
        s = RewriteSingleArgMacro(s, "operatorname", arg => @"\mathrm{" + arg + "}");

        // \not= -> \neq, \not\in -> \notin
        s = s.Replace(@"\not=", @"\neq", StringComparison.Ordinal)
             .Replace(@"\not =", @"\neq", StringComparison.Ordinal)
             .Replace(@"\not\in", @"\notin", StringComparison.Ordinal)
             .Replace(@"\not\equiv", @"\neq", StringComparison.Ordinal);

        return s;
    }

    // ─── C2 Chemistry (\ce{...} mhchem subset) ───────────────────────────────

    internal static string ExpandChemistry(string src)
    {
        if (!src.Contains(@"\ce", StringComparison.Ordinal)) return src;
        var sb = new StringBuilder(src.Length + 32);
        var i = 0;
        while (i < src.Length)
        {
            if (src[i] == '\\' && i + 3 <= src.Length && src.AsSpan(i, 3).SequenceEqual(@"\ce") &&
                (i + 3 == src.Length || !char.IsAsciiLetter(src[i + 3])))
            {
                var after = i + 3;
                if (TryReadBraceArg(src, ref after, out var chemBody))
                {
                    sb.Append(CompileMhchem(chemBody));
                    i = after;
                    continue;
                }
            }
            sb.Append(src[i++]);
        }
        return sb.ToString();
    }

    internal static string CompileMhchem(string chem)
    {
        if (string.IsNullOrWhiteSpace(chem)) return "";
        var sb = new StringBuilder(chem.Length * 2);
        var i = 0;
        var n = chem.Length;
        var atSpeciesStart = true;

        while (i < n)
        {
            var ch = chem[i];

            // Skip/preserve whitespace
            if (char.IsWhiteSpace(ch))
            {
                while (i < n && char.IsWhiteSpace(chem[i])) i++;
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                atSpeciesStart = true;
                continue;
            }

            // Embedded math mode $...$ inside \ce{...}
            if (ch == '$')
            {
                var close = chem.IndexOf('$', i + 1);
                if (close > i)
                {
                    sb.Append(chem, i + 1, close - i - 1);
                    i = close + 1;
                    atSpeciesStart = false;
                    continue;
                }
            }

            // Reaction arrows: <=>>, <<=>, <=>, <->, ->, <-
            if (TryCompileChemArrow(chem, ref i, out var arrowLatex))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                sb.Append(arrowLatex).Append(' ');
                atSpeciesStart = true;
                continue;
            }

            // Standalone gas (^) or precipitate (v) tokens after whitespace
            if (atSpeciesStart && ch == 'v' && (i + 1 == n || char.IsWhiteSpace(chem[i + 1]) || chem[i + 1] is ',' or ';'))
            {
                sb.Append(@"\downarrow");
                i++;
                continue;
            }
            if (atSpeciesStart && ch == '^' && (i + 1 == n || char.IsWhiteSpace(chem[i + 1]) || chem[i + 1] is ',' or ';'))
            {
                sb.Append(@"\uparrow");
                i++;
                continue;
            }
            if (atSpeciesStart && i + 3 <= n && chem.AsSpan(i, 3).SequenceEqual("(v)"))
            {
                sb.Append(@"\downarrow");
                i += 3;
                continue;
            }
            if (atSpeciesStart && i + 3 <= n && chem.AsSpan(i, 3).SequenceEqual("(^)"))
            {
                sb.Append(@"\uparrow");
                i += 3;
                continue;
            }

            // Standalone reaction '+' separator (surrounded by spaces)
            if (atSpeciesStart && ch == '+' && (i + 1 == n || char.IsWhiteSpace(chem[i + 1])))
            {
                sb.Append('+');
                i++;
                atSpeciesStart = true;
                continue;
            }

            // Stoichiometric coefficient at start of species (e.g. 2H2O, 3H2, 1/2 O2, 2.5O2)
            if (atSpeciesStart && char.IsAsciiDigit(ch))
            {
                var numStart = i;
                while (i < n && (char.IsAsciiDigit(chem[i]) || chem[i] is '.' or '/')) i++;
                var numStr = chem[numStart..i];
                if (numStr.Contains('/'))
                {
                    var parts = numStr.Split('/', 2);
                    sb.Append(@"\frac{").Append(parts[0]).Append("}{").Append(parts[1]).Append('}');
                }
                else
                {
                    sb.Append(numStr);
                }
                if (i < n && !char.IsWhiteSpace(chem[i])) sb.Append(@"\,");
                atSpeciesStart = false;
                continue;
            }

            // Isotope prefix at species start: ^235_92U or ^{235}_{92}U
            if (atSpeciesStart && ch == '^' && i + 1 < n && (char.IsAsciiDigit(chem[i + 1]) || chem[i + 1] == '{'))
            {
                i++;
                var mass = ReadChemScriptArg(chem, ref i);
                var atomic = "";
                if (i < n && chem[i] == '_')
                {
                    i++;
                    atomic = ReadChemScriptArg(chem, ref i);
                }
                sb.Append("{}^{").Append(mass).Append('}');
                if (atomic.Length > 0) sb.Append("_{").Append(atomic).Append('}');
                atSpeciesStart = false;
                continue;
            }

            // Explicit LaTeX command inside \ce (e.g. \text{...}, \Delta, \cdot)
            if (ch == '\\')
            {
                var cmdStart = i;
                var cmd = ReadAlphaCommand(chem, ref i);
                sb.Append(chem, cmdStart, i - cmdStart);
                if (i < n && chem[i] == '{' && TryReadBraceArg(chem, ref i, out var arg))
                    sb.Append('{').Append(arg).Append('}');
                atSpeciesStart = false;
                continue;
            }

            // Hydrate dot '.' or '*' between species parts (e.g. CuSO4.5H2O)
            if (ch is '.' or '*' && !atSpeciesStart)
            {
                sb.Append(@"\cdot ");
                i++;
                atSpeciesStart = true;
                continue;
            }

            // Explicit superscript charge: ^2+, ^2-, ^{3+}, ^+, ^-
            if (ch == '^')
            {
                i++;
                var sup = ReadChemChargeOrScript(chem, ref i);
                sb.Append("^{").Append(sup).Append('}');
                atSpeciesStart = false;
                continue;
            }

            // Explicit subscript: _{...} or _2
            if (ch == '_')
            {
                i++;
                var sub = ReadChemScriptArg(chem, ref i);
                sb.Append("_{").Append(sub).Append('}');
                atSpeciesStart = false;
                continue;
            }

            // Chemical bonds inside a formula: single '-', double '=', triple '#'
            if (!atSpeciesStart && ch == '#')
            {
                sb.Append(@"\equiv ");
                i++;
                continue;
            }
            if (!atSpeciesStart && ch == '=' && i + 1 < n && !char.IsWhiteSpace(chem[i + 1]))
            {
                sb.Append('=');
                i++;
                continue;
            }
            if (!atSpeciesStart && ch == '-' && i + 1 < n && !char.IsWhiteSpace(chem[i + 1]) &&
                chem[i + 1] != '>' && !IsEndOfIon(chem, i + 1))
            {
                // Single bond between atoms (e.g. CH3-CH2-OH or H-C#C-H)
                sb.Append(@"\text{-}");
                i++;
                continue;
            }

            // Trailing ion charge '+' or '-' at end of species (e.g. Na+, OH-, NH4+, e-, Cl-)
            if (!atSpeciesStart && ch is '+' or '-' && IsEndOfIon(chem, i + 1))
            {
                sb.Append("^{").Append(ch).Append('}');
                i++;
                continue;
            }

            // State symbols (s), (l), (g), (aq)
            if (ch == '(' && TryReadStateSymbol(chem, i, out var stateSym, out var afterState))
            {
                sb.Append(@"(\mathrm{").Append(stateSym).Append("})");
                i = afterState;
                atSpeciesStart = false;
                continue;
            }

            // Grouping parens/brackets: (OH)2, [Fe(CN)6]^4-
            if (ch is '(' or ')' or '[' or ']')
            {
                sb.Append(ch);
                i++;
                atSpeciesStart = false;
                continue;
            }

            // Element / letter run (upright roman in chemistry: H, SO, Fe, OH, Ba, NH)
            if (char.IsAsciiLetter(ch))
            {
                var start = i;
                while (i < n && char.IsAsciiLetter(chem[i])) i++;
                sb.Append(@"\mathrm{").Append(chem, start, i - start).Append('}');
                atSpeciesStart = false;
                continue;
            }

            // Subscript digits inside a formula (after an element, ')', or ']', e.g. H2SO4, Fe(OH)2)
            if (!atSpeciesStart && char.IsAsciiDigit(ch))
            {
                var start = i;
                while (i < n && char.IsAsciiDigit(chem[i])) i++;
                sb.Append("_{").Append(chem, start, i - start).Append('}');
                continue;
            }

            // Fallback literal
            sb.Append(ch);
            i++;
            atSpeciesStart = false;
        }

        return sb.ToString().Trim();
    }

    private static bool TryCompileChemArrow(string chem, ref int i, out string latex)
    {
        latex = "";
        string? arrowCmd = null;
        string? plainArrow = null;
        var len = 0;

        if (MatchesAt(chem, i, "<=>>") || MatchesAt(chem, i, "<<=>") || MatchesAt(chem, i, "<=>"))
        {
            len = MatchesAt(chem, i, "<=>") ? 3 : 4;
            arrowCmd = @"\xrightleftharpoons";
            plainArrow = @"\rightleftharpoons";
        }
        else if (MatchesAt(chem, i, "<->"))
        {
            len = 3;
            arrowCmd = @"\xleftrightarrow";
            plainArrow = @"\longleftrightarrow";
        }
        else if (MatchesAt(chem, i, "->"))
        {
            len = 2;
            arrowCmd = @"\xrightarrow";
            plainArrow = @"\longrightarrow";
        }
        else if (MatchesAt(chem, i, "<-"))
        {
            len = 2;
            arrowCmd = @"\xleftarrow";
            plainArrow = @"\longleftarrow";
        }
        else return false;

        i += len;
        var above = TryReadBracketArg(chem, ref i);
        var below = above is not null ? TryReadBracketArg(chem, ref i) : null;

        if (above is null && below is null)
        {
            latex = plainArrow!;
            return true;
        }

        var aboveCompiled = CompileArrowAnnotation(above ?? "");
        var belowCompiled = below is not null ? CompileArrowAnnotation(below) : null;
        latex = belowCompiled is not null
            ? $"{arrowCmd}[{belowCompiled}]{{{aboveCompiled}}}"
            : $"{arrowCmd}{{{aboveCompiled}}}";
        return true;
    }

    private static string CompileArrowAnnotation(string raw)
    {
        var t = raw.Trim();
        if (t.Length == 0) return "";
        // If user already wrote LaTeX commands (\text{...}, \Delta, etc.), preserve them directly.
        if (t.Contains('\\') || t.Contains('$')) return t.Trim('$');
        // Plain text like "heat" or "Pt" or "300 C" -> upright text
        return @"\text{" + t + "}";
    }

    private static string ReadChemChargeOrScript(string s, ref int i)
    {
        if (i >= s.Length) return "";
        if (s[i] == '{' && TryReadBraceArg(s, ref i, out var braced)) return braced;
        var start = i;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        if (i < s.Length && s[i] is '+' or '-') i++;
        else if (i == start && i < s.Length) i++;
        return s[start..i];
    }

    private static string ReadChemScriptArg(string s, ref int i)
    {
        if (i >= s.Length) return "";
        if (s[i] == '{' && TryReadBraceArg(s, ref i, out var braced)) return braced;
        var start = i;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        if (i == start && i < s.Length) i++;
        return s[start..i];
    }

    private static bool IsEndOfIon(string s, int nextIndex) =>
        nextIndex >= s.Length || char.IsWhiteSpace(s[nextIndex]) || s[nextIndex] is ',' or ';' or ')' or ']';

    private static bool TryReadStateSymbol(string s, int openIdx, out string sym, out int afterIdx)
    {
        sym = "";
        afterIdx = openIdx;
        var close = s.IndexOf(')', openIdx + 1);
        if (close < 0 || close - openIdx > 4) return false;
        var inside = s[(openIdx + 1)..close];
        if (inside is "s" or "l" or "g" or "aq")
        {
            sym = inside;
            afterIdx = close + 1;
            return true;
        }
        return false;
    }

    // ─── Semantic Math Coloring ──────────────────────────────────────────────

    private static string ApplySemanticColoring(string src, bool isDark)
    {
        var opColor = isDark ? "#FBBF24" : "#B45309";
        var fnColor = isDark ? "#38BDF8" : "#0369A1";
        var greekColor = isDark ? "#C084FC" : "#7E22CE";
        var numColor = isDark ? "#34D399" : "#047857";
        var bracketColor = isDark ? "#94A3B8" : "#475569";

        var sb = new StringBuilder(src.Length * 2);
        var i = 0;
        var afterLeftOrRight = false;

        while (i < src.Length)
        {
            var ch = src[i];

            if (ch == '\\')
            {
                var cmdStart = i;
                var cmd = ReadAlphaCommand(src, ref i);

                // Skip command arguments that must never receive \color wrappers
                if (cmd is "begin" or "end")
                {
                    sb.Append(src, cmdStart, i - cmdStart);
                    if (TryReadBraceArg(src, ref i, out var envName))
                    {
                        sb.Append('{').Append(envName).Append('}');
                        if (cmd == "begin" && envName == "array" && TryReadBraceArg(src, ref i, out var spec))
                            sb.Append('{').Append(spec).Append('}');
                    }
                    afterLeftOrRight = false;
                    continue;
                }
                if (cmd is "text" or "mathrm" or "mathbb" or "mathcal" or "mathfrak" or "mathbf" or "mathit" or "color" or "colorbox")
                {
                    sb.Append(src, cmdStart, i - cmdStart);
                    if (TryReadBraceArg(src, ref i, out var arg))
                        sb.Append('{').Append(arg).Append('}');
                    afterLeftOrRight = false;
                    continue;
                }
                if (cmd is "sqrt" or "\\" or "xrightarrow" or "xleftarrow" or "xrightleftharpoons" or "xleftrightarrow" or "xRightarrow" or "xLeftarrow")
                {
                    sb.Append(src, cmdStart, i - cmdStart);
                    var opt = TryReadBracketArg(src, ref i);
                    if (opt is not null) sb.Append('[').Append(opt).Append(']');
                    afterLeftOrRight = false;
                    continue;
                }
                if (cmd is "left" or "right" or "middle" or "big" or "Big" or "bigg" or "Bigg" or "bigl" or "bigr" or "Bigl" or "Bigr")
                {
                    sb.Append(src, cmdStart, i - cmdStart);
                    afterLeftOrRight = true;
                    continue;
                }
                if (SemanticOperators.Contains(cmd))
                {
                    sb.Append(@"{\color{").Append(opColor).Append("}{\\").Append(cmd).Append("}}");
                    afterLeftOrRight = false;
                    continue;
                }
                if (SemanticFunctions.Contains(cmd))
                {
                    sb.Append(@"{\color{").Append(fnColor).Append("}{\\").Append(cmd).Append("}}");
                    afterLeftOrRight = false;
                    continue;
                }
                if (SemanticGreek.Contains(cmd))
                {
                    sb.Append(@"{\color{").Append(greekColor).Append("}{\\").Append(cmd).Append("}}");
                    afterLeftOrRight = false;
                    continue;
                }

                sb.Append(src, cmdStart, i - cmdStart);
                afterLeftOrRight = false;
                continue;
            }

            // Never wrap a single token directly following ^ or _ unless braced, so wrap in {...} safely.
            if (ch is '^' or '_')
            {
                sb.Append(ch);
                i++;
                while (i < src.Length && src[i] == ' ') { sb.Append(' '); i++; }
                if (i < src.Length && char.IsAsciiDigit(src[i]))
                {
                    sb.Append(@"{\color{").Append(numColor).Append("}{").Append(src[i++]).Append("}}");
                }
                afterLeftOrRight = false;
                continue;
            }

            if (char.IsAsciiDigit(ch))
            {
                var start = i;
                while (i < src.Length && (char.IsAsciiDigit(src[i]) || (src[i] == '.' && i + 1 < src.Length && char.IsAsciiDigit(src[i + 1]))))
                    i++;
                sb.Append(@"{\color{").Append(numColor).Append("}{").Append(src, start, i - start).Append("}}");
                afterLeftOrRight = false;
                continue;
            }

            if (!afterLeftOrRight && ch is '(' or ')' or '[' or ']')
            {
                sb.Append(@"{\color{").Append(bracketColor).Append("}{").Append(ch).Append("}}");
                i++;
                continue;
            }

            sb.Append(ch);
            if (!char.IsWhiteSpace(ch)) afterLeftOrRight = false;
            i++;
        }

        return sb.ToString();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static string RewriteTextEnvironment(string s, string envName, string title, string suffix = "")
    {
        var openTag = $@"\begin{{{envName}}}";
        var closeTag = $@"\end{{{envName}}}";
        var idx = 0;
        while ((idx = s.IndexOf(openTag, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var afterOpen = idx + openTag.Length;
            var optTitle = TryReadBracketArg(s, ref afterOpen);
            var endIdx = s.IndexOf(closeTag, afterOpen, StringComparison.OrdinalIgnoreCase);
            if (endIdx < 0) break;
            var body = s[afterOpen..endIdx].Trim();
            var heading = string.IsNullOrWhiteSpace(optTitle) ? title : $"{title.TrimEnd('.')} ({optTitle}).";
            var replacement = $@"\textbf{{{heading}}} {body}{suffix}\par ";
            s = s[..idx] + replacement + s[(endIdx + closeTag.Length)..];
            idx += replacement.Length;
        }
        return s;
    }

    private static string RewriteMathInsideText(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                sb.Append(s[i]).Append(s[i + 1]);
                i += 2;
                continue;
            }
            if (s[i] == '$')
            {
                var isDisplay = i + 1 < s.Length && s[i + 1] == '$';
                var delim = isDisplay ? "$$" : "$";
                var start = i + delim.Length;
                var close = s.IndexOf(delim, start, StringComparison.Ordinal);
                if (close > start)
                {
                    var inner = RewriteAmsAndMacros(s[start..close]);
                    sb.Append(delim).Append(inner).Append(delim);
                    i = close + delim.Length;
                    continue;
                }
            }
            sb.Append(s[i++]);
        }
        return sb.ToString();
    }

    private static string StripDollarMath(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { i += 2; continue; }
            if (s[i] == '$')
            {
                var isDisplay = i + 1 < s.Length && s[i + 1] == '$';
                var delim = isDisplay ? "$$" : "$";
                var close = s.IndexOf(delim, i + delim.Length, StringComparison.Ordinal);
                if (close >= 0) { i = close + delim.Length; continue; }
            }
            sb.Append(s[i++]);
        }
        return sb.ToString();
    }

    internal static bool ContainsCommand(string src, string commandName)
    {
        var needle = "\\" + commandName;
        var pos = 0;
        while ((pos = src.IndexOf(needle, pos, StringComparison.Ordinal)) >= 0)
        {
            var after = pos + needle.Length;
            if (after == src.Length || !char.IsAsciiLetter(src[after])) return true;
            pos = after;
        }
        return false;
    }

    private static string ReplaceCommandToken(string src, string commandName, string replacement)
    {
        if (!ContainsCommand(src, commandName)) return src;
        var needle = "\\" + commandName;
        var sb = new StringBuilder(src.Length);
        var i = 0;
        while (i < src.Length)
        {
            var found = src.IndexOf(needle, i, StringComparison.Ordinal);
            if (found < 0) { sb.Append(src, i, src.Length - i); break; }
            var after = found + needle.Length;
            if (after < src.Length && char.IsAsciiLetter(src[after]))
            {
                sb.Append(src, i, after - i);
                i = after;
                continue;
            }
            sb.Append(src, i, found - i);
            sb.Append(replacement);
            if (replacement.Length > 0 && replacement[^1] != '}' && after < src.Length && char.IsAsciiLetter(src[after]))
                sb.Append(' ');
            i = after;
        }
        return sb.ToString();
    }

    private static string StripSingleArgMacro(string src, string macroName) =>
        RewriteSingleArgMacro(src, macroName, _ => "");

    private static string RewriteSingleArgMacro(string src, string macroName, Func<string, string> transform)
    {
        var needle = "\\" + macroName;
        if (!src.Contains(needle, StringComparison.Ordinal)) return src;
        var sb = new StringBuilder(src.Length);
        var i = 0;
        while (i < src.Length)
        {
            var found = src.IndexOf(needle, i, StringComparison.Ordinal);
            if (found < 0) { sb.Append(src, i, src.Length - i); break; }
            var after = found + needle.Length;
            if (!macroName.EndsWith('*') && after < src.Length && (char.IsAsciiLetter(src[after]) || src[after] == '*'))
            {
                sb.Append(src, i, after - i);
                i = after;
                continue;
            }
            var parsePos = after;
            if (TryReadBraceArg(src, ref parsePos, out var arg))
            {
                sb.Append(src, i, found - i);
                sb.Append(transform(arg));
                i = parsePos;
                continue;
            }
            sb.Append(src, i, after - i);
            i = after;
        }
        return sb.ToString();
    }

    private static string ReadAlphaCommand(string src, ref int pos)
    {
        if (pos >= src.Length || src[pos] != '\\') return "";
        pos++;
        var start = pos;
        if (pos < src.Length && char.IsAsciiLetter(src[pos]))
        {
            while (pos < src.Length && char.IsAsciiLetter(src[pos])) pos++;
        }
        else if (pos < src.Length)
        {
            pos++;
        }
        return src[start..pos];
    }

    internal static bool TryReadBraceArg(string src, ref int pos, out string content)
    {
        content = "";
        var save = pos;
        SkipSpaces(src, ref pos);
        if (pos >= src.Length || src[pos] != '{') { pos = save; return false; }
        var end = UnicodeMath.FindMatchingBrace(src, pos);
        if (end < 0) { pos = save; return false; }
        content = src[(pos + 1)..end];
        pos = end + 1;
        return true;
    }

    internal static string? TryReadBracketArg(string src, ref int pos)
    {
        var save = pos;
        SkipSpaces(src, ref pos);
        if (pos >= src.Length || src[pos] != '[') { pos = save; return null; }
        var depth = 0;
        for (var i = pos; i < src.Length; i++)
        {
            if (src[i] == '\\') { i++; continue; }
            if (src[i] == '[') depth++;
            else if (src[i] == ']' && --depth == 0)
            {
                var content = src[(pos + 1)..i];
                pos = i + 1;
                return content;
            }
        }
        pos = save;
        return null;
    }

    private static void SkipSpaces(string src, ref int pos)
    {
        while (pos < src.Length && src[pos] == ' ') pos++;
    }

    private static bool MatchesAt(string s, int idx, string literal) =>
        idx + literal.Length <= s.Length && s.AsSpan(idx, literal.Length).SequenceEqual(literal);
}
