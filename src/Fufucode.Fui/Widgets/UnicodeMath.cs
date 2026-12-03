using System.Globalization;
using System.Text;

namespace Fufucode.Fui;

// Pure-C# Unicode math formatter for crisp single-line inline LaTeX and graceful Typst-math fallback.
// Supports Greek/math symbols, Unicode superscripts/subscripts, math alphabets (\mathbb, \mathcal,
// \mathfrak, \mathbf, \mathit), accents, vulgar fractions, colors (both StyledSpan and TrueColor SGR),
// plus CanRenderCrispInline(latex) for auto-selecting Unicode vs HD SIXEL inline rendering.
internal static class UnicodeMath
{
    internal readonly record struct StyledMathRun(string Text, int? ForegroundRgb = null, int? BackgroundRgb = null,
        bool Bold = false, bool Italic = false);

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        // Greek lowercase
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ",
        ["epsilon"] = "ϵ", ["varepsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η",
        ["theta"] = "θ", ["vartheta"] = "ϑ", ["iota"] = "ι", ["kappa"] = "κ",
        ["varkappa"] = "ϰ", ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν",
        ["xi"] = "ξ", ["omicron"] = "ο", ["pi"] = "π", ["varpi"] = "ϖ",
        ["rho"] = "ρ", ["varrho"] = "ϱ", ["sigma"] = "σ", ["varsigma"] = "ς",
        ["tau"] = "τ", ["upsilon"] = "υ", ["phi"] = "ϕ", ["varphi"] = "φ",
        ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω", ["digamma"] = "ϝ",
        // Greek uppercase
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ",
        ["Xi"] = "Ξ", ["Pi"] = "Π", ["Sigma"] = "Σ", ["Upsilon"] = "Υ",
        ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
        ["varGamma"] = "Γ", ["varDelta"] = "Δ", ["varTheta"] = "Θ", ["varLambda"] = "Λ",
        ["varPi"] = "Π", ["varSigma"] = "Σ", ["varPhi"] = "Φ", ["varPsi"] = "Ψ", ["varOmega"] = "Ω",
        // Letter-like & logic
        ["aleph"] = "ℵ", ["beth"] = "ℶ", ["gimel"] = "ℷ", ["daleth"] = "ℸ",
        ["hbar"] = "ℏ", ["hslash"] = "ℏ", ["ell"] = "ℓ", ["wp"] = "℘",
        ["Re"] = "ℜ", ["Im"] = "ℑ", ["partial"] = "∂", ["nabla"] = "∇",
        ["infty"] = "∞", ["emptyset"] = "∅", ["varnothing"] = "∅",
        ["forall"] = "∀", ["exists"] = "∃", ["nexists"] = "∄",
        ["neg"] = "¬", ["lnot"] = "¬", ["imath"] = "ı", ["jmath"] = "ȷ",
        ["complement"] = "∁", ["eth"] = "ð",
        // Binary operators
        ["pm"] = "±", ["mp"] = "∓", ["times"] = "×", ["div"] = "÷",
        ["cdot"] = "·", ["centerdot"] = "·", ["cdotp"] = "·", ["ast"] = "∗", ["star"] = "⋆",
        ["circ"] = "∘", ["bullet"] = "∙", ["oplus"] = "⊕", ["ominus"] = "⊖",
        ["otimes"] = "⊗", ["oslash"] = "⊘", ["odot"] = "⊙",
        ["wedge"] = "∧", ["land"] = "∧", ["vee"] = "∨", ["lor"] = "∨",
        ["cap"] = "∩", ["cup"] = "∪", ["setminus"] = "∖", ["smallsetminus"] = "∖",
        ["uplus"] = "⊎", ["sqcap"] = "⊓", ["sqcup"] = "⊔",
        ["dagger"] = "†", ["ddagger"] = "‡", ["wr"] = "≀", ["diamond"] = "⋄",
        ["triangleleft"] = "◁", ["triangleright"] = "▷", ["ltimes"] = "⋉", ["rtimes"] = "⋊",
        ["boxplus"] = "⊞", ["boxminus"] = "⊟", ["boxtimes"] = "⊠",
        // Relations
        ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥", ["geq"] = "≥",
        ["leqq"] = "≦", ["geqq"] = "≧", ["leqslant"] = "⩽", ["geqslant"] = "⩾",
        ["ne"] = "≠", ["neq"] = "≠", ["equiv"] = "≡", ["approx"] = "≈", ["approxeq"] = "≊",
        ["sim"] = "∼", ["simeq"] = "≃", ["cong"] = "≅", ["propto"] = "∝", ["varpropto"] = "∝",
        ["ll"] = "≪", ["gg"] = "≫", ["lll"] = "⋘", ["ggg"] = "⋙",
        ["prec"] = "≺", ["succ"] = "≻", ["preceq"] = "⪯", ["succeq"] = "⪰",
        ["subset"] = "⊂", ["supset"] = "⊃", ["subseteq"] = "⊆", ["supseteq"] = "⊇",
        ["subsetneq"] = "⊊", ["supsetneq"] = "⊋", ["nsubseteq"] = "⊈", ["nsupseteq"] = "⊉",
        ["sqsubset"] = "⊏", ["sqsupset"] = "⊐", ["sqsubseteq"] = "⊑", ["sqsupseteq"] = "⊒",
        ["in"] = "∈", ["notin"] = "∉", ["ni"] = "∋", ["owns"] = "∋",
        ["perp"] = "⊥", ["parallel"] = "∥", ["nparallel"] = "∦", ["mid"] = "∣", ["nmid"] = "∤",
        ["vdash"] = "⊢", ["dashv"] = "⊣", ["models"] = "⊨", ["vDash"] = "⊨", ["Vdash"] = "⊩",
        ["asymp"] = "≍", ["doteq"] = "≐", ["bowtie"] = "⋈",
        ["coloneqq"] = "≔", ["eqqcolon"] = "≕", ["triangleq"] = "≜",
        ["lesssim"] = "≲", ["gtrsim"] = "≳", ["nless"] = "≮", ["ngtr"] = "≯",
        ["nleq"] = "≰", ["ngeq"] = "≱", ["nsim"] = "≁", ["ncong"] = "≇",
        // Arrows
        ["to"] = "→", ["rightarrow"] = "→", ["leftarrow"] = "←", ["gets"] = "←", ["leftrightarrow"] = "↔",
        ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["Leftrightarrow"] = "⇔",
        ["implies"] = "⟹", ["impliedby"] = "⟸", ["iff"] = "⟺",
        ["longrightarrow"] = "⟶", ["longleftarrow"] = "⟵", ["longleftrightarrow"] = "⟷",
        ["Longrightarrow"] = "⟹", ["Longleftarrow"] = "⟸", ["Longleftrightarrow"] = "⟺",
        ["mapsto"] = "↦", ["longmapsto"] = "⟼", ["hookrightarrow"] = "↪", ["hookleftarrow"] = "↩",
        ["uparrow"] = "↑", ["downarrow"] = "↓", ["updownarrow"] = "↕",
        ["Uparrow"] = "⇑", ["Downarrow"] = "⇓", ["Updownarrow"] = "⇕",
        ["nearrow"] = "↗", ["searrow"] = "↘", ["swarrow"] = "↙", ["nwarrow"] = "↖",
        ["leadsto"] = "⇝", ["rightsquigarrow"] = "⇝",
        ["rightharpoonup"] = "⇀", ["rightharpoondown"] = "⇁",
        ["leftharpoonup"] = "↼", ["leftharpoondown"] = "↽",
        ["rightleftharpoons"] = "⇌", ["leftrightharpoons"] = "⇋",
        ["twoheadrightarrow"] = "↠", ["twoheadleftarrow"] = "↞",
        ["nrightarrow"] = "↛", ["nleftarrow"] = "↚", ["nRightarrow"] = "⇏", ["nLeftarrow"] = "⇍", ["nLeftrightarrow"] = "⇎",
        // Big operators & integrals
        ["sum"] = "∑", ["prod"] = "∏", ["coprod"] = "∐",
        ["bigcup"] = "⋃", ["bigcap"] = "⋂", ["bigoplus"] = "⨁", ["bigotimes"] = "⨂",
        ["bigodot"] = "⨀", ["bigvee"] = "⋁", ["bigwedge"] = "⋀", ["biguplus"] = "⨄", ["bigsqcup"] = "⨆",
        ["int"] = "∫", ["iint"] = "∬", ["iiint"] = "∭", ["iiiint"] = "⨌",
        ["oint"] = "∮", ["oiint"] = "∯", ["oiiint"] = "∰", ["intop"] = "∫", ["smallint"] = "∫",
        // Delimiters & escapes
        ["langle"] = "⟨", ["rangle"] = "⟩", ["lfloor"] = "⌊", ["rfloor"] = "⌋",
        ["lceil"] = "⌈", ["rceil"] = "⌉", ["lbrace"] = "{", ["rbrace"] = "}",
        ["lbrack"] = "[", ["rbrack"] = "]", ["vert"] = "|", ["Vert"] = "‖",
        ["lvert"] = "|", ["rvert"] = "|", ["lVert"] = "‖", ["rVert"] = "‖",
        ["|"] = "‖", ["{"] = "{", ["}"] = "}", ["%"] = "%", ["$"] = "$",
        ["&"] = "&", ["#"] = "#", ["_"] = "_", ["backslash"] = "\\", ["textbackslash"] = "\\",
        // Dots & misc
        ["ldots"] = "…", ["dots"] = "…", ["dotsc"] = "…",
        ["dotsb"] = "⋯", ["dotsm"] = "⋯", ["dotsi"] = "⋯", ["cdots"] = "⋯",
        ["vdots"] = "⋮", ["ddots"] = "⋱", ["iddots"] = "⋰",
        ["prime"] = "′", ["degree"] = "°", ["angle"] = "∠", ["measuredangle"] = "∡",
        ["triangle"] = "△", ["square"] = "□", ["Box"] = "□", ["blacksquare"] = "■",
        ["Diamond"] = "◇", ["lozenge"] = "◊", ["bigstar"] = "★",
        ["top"] = "⊤", ["bot"] = "⊥", ["therefore"] = "∴", ["because"] = "∵",
        ["qed"] = "∎", ["checkmark"] = "✓", ["surd"] = "√",
        ["colon"] = ":", ["ldotp"] = ".", ["textendash"] = "–", ["textemdash"] = "—",
        ["textasciitilde"] = "~", ["textasciicircum"] = "^", ["textbar"] = "|",
        ["textless"] = "<", ["textgreater"] = ">", ["copyright"] = "©", ["euro"] = "€", ["yen"] = "¥"
    };

    private static readonly HashSet<string> Functions = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "cot", "sec", "csc",
        "arcsin", "arccos", "arctan", "sinh", "cosh", "tanh", "coth",
        "log", "ln", "lg", "exp", "lim", "limsup", "liminf",
        "max", "min", "sup", "inf", "det", "gcd", "lcm",
        "arg", "dim", "ker", "deg", "hom", "Pr", "tr", "sgn", "rank", "argmax", "argmin", "mod", "bmod"
    };

    private static readonly Dictionary<string, string> Spaces = new(StringComparer.Ordinal)
    {
        [","] = " ", [":"] = " ", [";"] = " ", [">"] = " ", [" "] = " ",
        ["!"] = "", ["quad"] = "  ", ["qquad"] = "    ",
        ["enspace"] = " ", ["thinspace"] = " ", ["medspace"] = " ", ["thickspace"] = " ", ["negthinspace"] = ""
    };

    private static readonly Dictionary<string, (string Mark, bool Each)> Accents = new(StringComparer.Ordinal)
    {
        ["hat"] = ("\u0302", false), ["widehat"] = ("\u0302", false),
        ["check"] = ("\u030C", false), ["tilde"] = ("\u0303", false), ["widetilde"] = ("\u0303", false),
        ["bar"] = ("\u0304", false), ["overline"] = ("\u0305", true), ["underline"] = ("\u0332", true),
        ["vec"] = ("\u20D7", false), ["overrightarrow"] = ("\u20D7", false), ["overleftarrow"] = ("\u20D6", false),
        ["dot"] = ("\u0307", false), ["ddot"] = ("\u0308", false), ["dddot"] = ("\u20DB", false),
        ["acute"] = ("\u0301", false), ["grave"] = ("\u0300", false),
        ["breve"] = ("\u0306", false), ["mathring"] = ("\u030A", false)
    };

    private static readonly Dictionary<char, string> Superscripts = new()
    {
        ['0'] = "⁰", ['1'] = "¹", ['2'] = "²", ['3'] = "³", ['4'] = "⁴",
        ['5'] = "⁵", ['6'] = "⁶", ['7'] = "⁷", ['8'] = "⁸", ['9'] = "⁹",
        ['+'] = "⁺", ['-'] = "⁻", ['−'] = "⁻", ['='] = "⁼", ['('] = "⁽", [')'] = "⁾",
        ['a'] = "ᵃ", ['b'] = "ᵇ", ['c'] = "ᶜ", ['d'] = "ᵈ", ['e'] = "ᵉ", ['f'] = "ᶠ",
        ['g'] = "ᵍ", ['h'] = "ʰ", ['i'] = "ⁱ", ['j'] = "ʲ", ['k'] = "ᵏ", ['l'] = "ˡ",
        ['m'] = "ᵐ", ['n'] = "ⁿ", ['o'] = "ᵒ", ['p'] = "ᵖ", ['r'] = "ʳ", ['s'] = "ˢ",
        ['t'] = "ᵗ", ['u'] = "ᵘ", ['v'] = "ᵛ", ['w'] = "ʷ", ['x'] = "ˣ", ['y'] = "ʸ", ['z'] = "ᶻ",
        ['A'] = "ᴬ", ['B'] = "ᴮ", ['D'] = "ᴰ", ['E'] = "ᴱ", ['G'] = "ᴳ", ['H'] = "ᴴ",
        ['I'] = "ᴵ", ['J'] = "ᴶ", ['K'] = "ᴷ", ['L'] = "ᴸ", ['M'] = "ᴹ", ['N'] = "ᴺ",
        ['O'] = "ᴼ", ['P'] = "ᴾ", ['R'] = "ᴿ", ['T'] = "ᵀ", ['U'] = "ᵁ", ['V'] = "ⱽ", ['W'] = "ᵂ",
        ['α'] = "ᵅ", ['β'] = "ᵝ", ['γ'] = "ᵞ", ['δ'] = "ᵟ", ['ε'] = "ᵋ", ['ϵ'] = "ᵋ",
        ['θ'] = "ᶿ", ['ι'] = "ᶥ", ['ϕ'] = "ᵠ", ['φ'] = "ᵠ", ['χ'] = "ᵡ",
        ['′'] = "′", ['″'] = "″", ['‴'] = "‴", ['∗'] = "*", ['*'] = "*", ['∘'] = "°"
    };

    private static readonly Dictionary<char, string> Subscripts = new()
    {
        ['0'] = "₀", ['1'] = "₁", ['2'] = "₂", ['3'] = "₃", ['4'] = "₄",
        ['5'] = "₅", ['6'] = "₆", ['7'] = "₇", ['8'] = "₈", ['9'] = "₉",
        ['+'] = "₊", ['-'] = "₋", ['−'] = "₋", ['='] = "₌", ['('] = "₍", [')'] = "₎",
        ['a'] = "ₐ", ['e'] = "ₑ", ['h'] = "ₕ", ['i'] = "ᵢ", ['j'] = "ⱼ", ['k'] = "ₖ",
        ['l'] = "ₗ", ['m'] = "ₘ", ['n'] = "ₙ", ['o'] = "ₒ", ['p'] = "ₚ", ['r'] = "ᵣ",
        ['s'] = "ₛ", ['t'] = "ₜ", ['u'] = "ᵤ", ['v'] = "ᵥ", ['x'] = "ₓ",
        ['β'] = "ᵦ", ['γ'] = "ᵧ", ['ρ'] = "ᵨ", ['ϕ'] = "ᵩ", ['φ'] = "ᵩ", ['χ'] = "ᵪ"
    };

    private static readonly Dictionary<string, string> VulgarFractions = new(StringComparer.Ordinal)
    {
        ["1/2"] = "½", ["1/3"] = "⅓", ["2/3"] = "⅔", ["1/4"] = "¼", ["3/4"] = "¾",
        ["1/5"] = "⅕", ["2/5"] = "⅖", ["3/5"] = "⅗", ["4/5"] = "⅘",
        ["1/6"] = "⅙", ["5/6"] = "⅚", ["1/7"] = "⅐", ["1/8"] = "⅛",
        ["3/8"] = "⅜", ["5/8"] = "⅝", ["7/8"] = "⅞", ["1/9"] = "⅑", ["1/10"] = "⅒", ["0/3"] = "↉"
    };

    private static readonly Dictionary<char, string> Negated = new()
    {
        ['='] = "≠", ['<'] = "≮", ['>'] = "≯", ['∈'] = "∉", ['∋'] = "∌",
        ['⊂'] = "⊄", ['⊃'] = "⊅", ['⊆'] = "⊈", ['⊇'] = "⊉", ['≤'] = "≰", ['≥'] = "≱",
        ['≡'] = "≢", ['∼'] = "≁", ['≈'] = "≉", ['≃'] = "≄", ['≅'] = "≇", ['∣'] = "∤", ['∥'] = "∦", ['∃'] = "∄"
    };

    private static readonly HashSet<string> TallOrComplexCommands = new(StringComparer.Ordinal)
    {
        "frac", "dfrac", "tfrac", "cfrac", "binom", "dbinom", "tbinom", "choose", "over",
        "begin", "end", "int", "iint", "iiint", "iiiint", "oint", "oiint", "oiiint",
        "sum", "prod", "coprod", "bigcup", "bigcap", "bigoplus", "bigotimes", "bigodot", "bigvee", "bigwedge",
        "lim", "limsup", "liminf", "boxed", "fbox", "cancel", "bcancel", "xcancel",
        "overbrace", "underbrace", "overset", "underset", "stackrel",
        "xrightarrow", "xleftarrow", "xRightarrow", "xLeftarrow", "xleftrightarrow", "xLeftrightarrow",
        "color", "textcolor", "colorbox", "fcolorbox", "sqrt", "ce", "matrix", "pmatrix", "bmatrix", "cases", "array"
    };

    private static readonly HashSet<string> SizeCommands = new(StringComparer.Ordinal)
    {
        "big", "Big", "bigg", "Bigg", "bigl", "bigr", "Bigl", "Bigr",
        "biggl", "biggr", "Biggl", "Biggr", "bigm", "Bigm"
    };

    private static readonly HashSet<string> IgnoredCommands = new(StringComparer.Ordinal)
    {
        "displaystyle", "textstyle", "scriptstyle", "scriptscriptstyle",
        "nonumber", "notag", "hline", "limits", "nolimits", "allowbreak",
        "centering", "mathstrut", "strut", "rm", "it", "bf", "cal"
    };

    private enum MathFont { Plain, Bb, Cal, Frak, Bold, Italic }

    private readonly record struct StyleState(int? FgRgb, int? BgRgb, bool Bold, bool Italic, MathFont Font)
    {
        public static readonly StyleState Default = new(null, null, false, false, MathFont.Plain);
    }

    // Returns true when inline LaTeX is simple, single-line, and converts to crisp Unicode with no fallback markers.
    // Used by InlineMode == "auto" to pick crisp Unicode for simple expressions and HD SIXEL for fractions,
    // matrices, integrals, sums, colored expressions, chemistry reactions, and stacked constructs.
    internal static bool CanRenderCrispInline(string latex)
    {
        if (string.IsNullOrWhiteSpace(latex) || latex.Length > 96) return false;
        if (latex.Contains('\n') || latex.Contains(@"\\", StringComparison.Ordinal)) return false;

        // Scan for tall/complex commands or nested scripts.
        var i = 0;
        while (i < latex.Length)
        {
            var ch = latex[i];
            if (ch == '\\')
            {
                i++;
                if (i >= latex.Length) return false;
                if (char.IsAsciiLetter(latex[i]))
                {
                    var start = i;
                    while (i < latex.Length && char.IsAsciiLetter(latex[i])) i++;
                    var cmd = latex[start..i];
                    if (TallOrComplexCommands.Contains(cmd)) return false;
                }
                else
                {
                    i++;
                }
                continue;
            }
            if (ch is '^' or '_')
            {
                // Reject nested scripts inside braced script groups (e.g. a^{b^c})
                var next = i + 1;
                while (next < latex.Length && latex[next] == ' ') next++;
                if (next < latex.Length && latex[next] == '{')
                {
                    var end = FindMatchingBrace(latex, next);
                    if (end < 0) return false;
                    var inner = latex.AsSpan(next + 1, end - next - 1);
                    if (inner.IndexOfAny('^', '_') >= 0) return false;
                }
            }
            i++;
        }

        var ctx = new FormatContext(isDark: true);
        var runs = FormatInternal(latex, ctx);
        if (ctx.HadScriptFallback || ctx.HadUnknownCommand) return false;
        var text = JoinPlain(runs);
        return text.Length > 0 && !text.Contains('\n');
    }

    // Format LaTeX math as crisp plain Unicode text (no ANSI escapes).
    internal static string Format(string latex, bool isDark = true)
    {
        if (string.IsNullOrWhiteSpace(latex)) return "";
        var runs = FormatRuns(latex, isDark);
        return JoinPlain(runs);
    }

    // Format LaTeX math into styled runs preserving explicit colors/bold/italic metadata.
    internal static List<StyledMathRun> FormatRuns(string latex, bool isDark = true)
    {
        if (string.IsNullOrWhiteSpace(latex)) return [];
        var ctx = new FormatContext(isDark);
        return TrimRuns(FormatInternal(latex, ctx));
    }

    // Format LaTeX math into FUI StyledSpans (for RichRows/StyledText.Wrap without raw ANSI bytes).
    internal static List<StyledSpan> FormatSpans(string latex, Ink defaultInk = Ink.Plain, bool isDark = true)
    {
        var runs = FormatRuns(latex, isDark);
        if (runs.Count == 0) return [];
        var spans = new List<StyledSpan>(runs.Count);
        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            var ink = defaultInk;
            if (run.Bold && run.Italic) ink = Ink.MarkdownStrongEmphasis;
            else if (run.Bold) ink = Ink.MarkdownStrong;
            else if (run.Italic) ink = Ink.MarkdownEmphasis;
            else if (run.ForegroundRgb is { } rgb) ink = MapRgbToInk(rgb, defaultInk);
            if (spans.Count > 0 && spans[^1].Ink == ink && spans[^1].FgRgb == run.ForegroundRgb && spans[^1].BgRgb == run.BackgroundRgb)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + run.Text };
            else
                spans.Add(new StyledSpan(run.Text, ink, FgRgb: run.ForegroundRgb, BgRgb: run.BackgroundRgb));
        }
        return spans;
    }

    // Format LaTeX math as a TrueColor 24-bit SGR ANSI string (preserving \color, \textcolor, \colorbox, \textbf, \textit).
    internal static string FormatAnsi(string latex, bool isDark = true)
    {
        var runs = FormatRuns(latex, isDark);
        if (runs.Count == 0) return "";
        var sb = new StringBuilder(latex.Length + 32);
        int? curFg = null, curBg = null;
        bool curBold = false, curItalic = false;

        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            if (curBold != run.Bold) { sb.Append(run.Bold ? "\x1b[1m" : "\x1b[22m"); curBold = run.Bold; }
            if (curItalic != run.Italic) { sb.Append(run.Italic ? "\x1b[3m" : "\x1b[23m"); curItalic = run.Italic; }
            if (curFg != run.ForegroundRgb)
            {
                if (run.ForegroundRgb is { } fg)
                    sb.Append("\x1b[38;2;").Append((fg >> 16) & 255).Append(';').Append((fg >> 8) & 255).Append(';').Append(fg & 255).Append('m');
                else
                    sb.Append("\x1b[39m");
                curFg = run.ForegroundRgb;
            }
            if (curBg != run.BackgroundRgb)
            {
                if (run.BackgroundRgb is { } bg)
                    sb.Append("\x1b[48;2;").Append((bg >> 16) & 255).Append(';').Append((bg >> 8) & 255).Append(';').Append(bg & 255).Append('m');
                else
                    sb.Append("\x1b[49m");
                curBg = run.BackgroundRgb;
            }
            sb.Append(run.Text);
        }
        if (curBold) sb.Append("\x1b[22m");
        if (curItalic) sb.Append("\x1b[23m");
        if (curFg is not null) sb.Append("\x1b[39m");
        if (curBg is not null) sb.Append("\x1b[49m");
        return sb.ToString();
    }

    // Lightweight pure-C# Typst-math -> Unicode fallback formatter (used when `typst` binary is unavailable).
    internal static string FormatTypstFallback(string typstMath)
    {
        if (string.IsNullOrWhiteSpace(typstMath)) return "";
        var s = typstMath.Trim();
        if (s.Length >= 2 && s[0] == '$' && s[^1] == '$')
            s = s[1..^1].Trim();
        if (s.Length == 0) return "";

        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var ch = s[i];
            if (ch == '"')
            {
                // Quoted literal text in Typst math
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[i + 1]); i += 2; }
                    else sb.Append(s[i++]);
                }
                if (i < s.Length && s[i] == '"') i++;
                continue;
            }

            // Multi-character Typst operators
            if (TryMatch(s, i, "<=>")) { sb.Append('⇔'); i += 3; continue; }
            if (TryMatch(s, i, "<->")) { sb.Append('↔'); i += 3; continue; }
            if (TryMatch(s, i, "|->")) { sb.Append('↦'); i += 3; continue; }
            if (TryMatch(s, i, "...")) { sb.Append('…'); i += 3; continue; }
            if (TryMatch(s, i, "->")) { sb.Append('→'); i += 2; continue; }
            if (TryMatch(s, i, "<-")) { sb.Append('←'); i += 2; continue; }
            if (TryMatch(s, i, "=>")) { sb.Append('⇒'); i += 2; continue; }
            if (TryMatch(s, i, "<=")) { sb.Append('≤'); i += 2; continue; }
            if (TryMatch(s, i, ">=")) { sb.Append('≥'); i += 2; continue; }
            if (TryMatch(s, i, "!=")) { sb.Append('≠'); i += 2; continue; }
            if (TryMatch(s, i, "==")) { sb.Append('≡'); i += 2; continue; }
            if (TryMatch(s, i, "+-")) { sb.Append('±'); i += 2; continue; }
            if (TryMatch(s, i, "-+")) { sb.Append('∓'); i += 2; continue; }
            if (TryMatch(s, i, "<<")) { sb.Append('≪'); i += 2; continue; }
            if (TryMatch(s, i, ">>")) { sb.Append('≫'); i += 2; continue; }

            // Scripts: ^(...) or ^x, _(...) or _x
            if (ch is '^' or '_')
            {
                var isSup = ch == '^';
                i++;
                string arg;
                if (i < s.Length && s[i] == '(')
                {
                    var close = FindMatchingParen(s, i);
                    if (close > i)
                    {
                        arg = FormatTypstFallback(s[(i + 1)..close]);
                        i = close + 1;
                    }
                    else
                    {
                        sb.Append(ch);
                        continue;
                    }
                }
                else
                {
                    var start = i;
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.')) i++;
                    arg = FormatTypstFallback(s[start..i]);
                }
                AppendScriptPlain(sb, arg, isSup);
                continue;
            }

            // Identifiers & Typst math functions/symbols
            if (char.IsAsciiLetter(ch))
            {
                var start = i;
                while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '.')) i++;
                var ident = s[start..i];

                // Check function call: ident(...)
                if (i < s.Length && s[i] == '(' && TryHandleTypstFunc(ident, s, i, out var rendered, out var afterParen))
                {
                    sb.Append(rendered);
                    i = afterParen;
                    continue;
                }

                if (TypstSymbols.TryGetValue(ident, out var sym))
                {
                    sb.Append(sym);
                    continue;
                }
                if (Symbols.TryGetValue(ident, out var latexSym))
                {
                    sb.Append(latexSym);
                    continue;
                }
                sb.Append(ident);
                continue;
            }

            // Line break / alignment markers
            if (ch == '\\' && i + 1 < s.Length)
            {
                if (s[i + 1] == '\n' || s[i + 1] == '\r' || s[i + 1] == ' ')
                {
                    sb.Append("; ");
                    i += 2;
                    continue;
                }
                sb.Append(s[i + 1]);
                i += 2;
                continue;
            }
            if (ch == '&') { i++; continue; }

            if (char.IsWhiteSpace(ch))
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }

            sb.Append(ch);
            i++;
        }

        return sb.ToString().Trim();
    }

    private static readonly Dictionary<string, string> TypstSymbols = new(StringComparer.Ordinal)
    {
        ["oo"] = "∞", ["infinity"] = "∞", ["integral"] = "∫", ["integral.double"] = "∬",
        ["integral.triple"] = "∭", ["integral.cont"] = "∮",
        ["sum"] = "∑", ["product"] = "∏", ["prod"] = "∏",
        ["diff"] = "∂", ["partial"] = "∂", ["nabla"] = "∇", ["grad"] = "∇",
        ["plus.minus"] = "±", ["minus.plus"] = "∓", ["times"] = "×", ["dot"] = "·", ["dot.op"] = "·", ["dot.c"] = "·",
        ["div"] = "÷", ["union"] = "∪", ["sect"] = "∩", ["inter"] = "∩",
        ["union.big"] = "⋃", ["sect.big"] = "⋂",
        ["in"] = "∈", ["in.not"] = "∉", ["subset"] = "⊂", ["subset.eq"] = "⊆",
        ["supset"] = "⊃", ["supset.eq"] = "⊇", ["emptyset"] = "∅",
        ["forall"] = "∀", ["exists"] = "∃", ["not"] = "¬", ["and"] = "∧", ["or"] = "∨",
        ["arrow.r"] = "→", ["arrow.l"] = "←", ["arrow.lr"] = "↔",
        ["arrow.r.double"] = "⇒", ["arrow.l.double"] = "⇐", ["arrow.lr.double"] = "⇔",
        ["arrow.r.long"] = "⟶", ["arrow.l.long"] = "⟵", ["arrow.t"] = "↑", ["arrow.b"] = "↓",
        ["harpoon.rt"] = "⇀", ["harpoons.rtlb"] = "⇌",
        ["dots"] = "…", ["dots.h"] = "…", ["dots.c"] = "⋯", ["dots.v"] = "⋮", ["dots.down"] = "⋱",
        ["eq.not"] = "≠", ["lt.eq"] = "≤", ["gt.eq"] = "≥", ["approx"] = "≈", ["equiv"] = "≡", ["tilde.op"] = "∼",
        ["prop"] = "∝", ["perp"] = "⊥", ["parallel"] = "∥", ["angle"] = "∠", ["degree"] = "°",
        ["RR"] = "ℝ", ["NN"] = "ℕ", ["ZZ"] = "ℤ", ["QQ"] = "ℚ", ["CC"] = "ℂ", ["HH"] = "ℍ", ["PP"] = "ℙ",
        ["planck.reduce"] = "ℏ", ["hbar"] = "ℏ", ["ell"] = "ℓ", ["Re"] = "ℜ", ["Im"] = "ℑ",
        ["therefore"] = "∴", ["because"] = "∵", ["qed"] = "∎",
        ["chevron.l"] = "⟨", ["chevron.r"] = "⟩", ["floor.l"] = "⌊", ["floor.r"] = "⌋", ["ceil.l"] = "⌈", ["ceil.r"] = "⌉"
    };

    private static bool TryHandleTypstFunc(string ident, string s, int openParen, out string rendered, out int afterParen)
    {
        rendered = "";
        afterParen = openParen;
        var close = FindMatchingParen(s, openParen);
        if (close < 0) return false;
        var inner = s[(openParen + 1)..close];
        afterParen = close + 1;

        switch (ident)
        {
            case "sqrt":
                var body = FormatTypstFallback(inner);
                rendered = body.Length > 1 ? $"√({body})" : $"√{body}";
                return true;
            case "root":
            {
                var args = SplitTopLevelArgs(inner, ',');
                if (args.Count == 2)
                {
                    var deg = FormatTypstFallback(args[0]);
                    var rad = FormatTypstFallback(args[1]);
                    var wrapped = rad.Length > 1 ? $"({rad})" : rad;
                    rendered = deg == "3" ? $"∛{wrapped}" : deg == "4" ? $"∜{wrapped}" : $"{ToSuperscriptOrRaw(deg)}√{wrapped}";
                    return true;
                }
                return false;
            }
            case "frac":
            {
                var args = SplitTopLevelArgs(inner, ',');
                if (args.Count == 2)
                {
                    var n = FormatTypstFallback(args[0]);
                    var d = FormatTypstFallback(args[1]);
                    if (VulgarFractions.TryGetValue($"{n}/{d}", out var vulgar)) { rendered = vulgar; return true; }
                    rendered = $"{WrapIfCompound(n)}/{WrapIfCompound(d)}";
                    return true;
                }
                return false;
            }
            case "binom":
            {
                var args = SplitTopLevelArgs(inner, ',');
                if (args.Count == 2)
                {
                    rendered = $"C({FormatTypstFallback(args[0])}, {FormatTypstFallback(args[1])})";
                    return true;
                }
                return false;
            }
            case "bb":
                rendered = ApplyFont(FormatTypstFallback(inner), MathFont.Bb);
                return true;
            case "cal":
                rendered = ApplyFont(FormatTypstFallback(inner), MathFont.Cal);
                return true;
            case "frak":
                rendered = ApplyFont(FormatTypstFallback(inner), MathFont.Frak);
                return true;
            case "bold":
                rendered = ApplyFont(FormatTypstFallback(inner), MathFont.Bold);
                return true;
            case "italic":
                rendered = ApplyFont(FormatTypstFallback(inner), MathFont.Italic);
                return true;
            case "upright" or "rm" or "op" or "text" or "dif":
                rendered = ident == "dif" ? "d" + FormatTypstFallback(inner) : FormatTypstFallback(inner);
                return true;
            case "hat":
                rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u0302", false);
                return true;
            case "tilde":
                rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u0303", false);
                return true;
            case "bar" or "overline":
                rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u0304", ident == "overline");
                return true;
            case "arrow" or "vec":
                if (ident == "vec" && inner.Contains(','))
                {
                    var items = SplitTopLevelArgs(inner, ',').Select(FormatTypstFallback);
                    rendered = "(" + string.Join(", ", items) + ")";
                }
                else
                {
                    rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u20D7", false);
                }
                return true;
            case "dot":
                rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u0307", false);
                return true;
            case "dot.double":
                rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u0308", false);
                return true;
            case "abs":
                rendered = "|" + FormatTypstFallback(inner) + "|";
                return true;
            case "norm":
                rendered = "‖" + FormatTypstFallback(inner) + "‖";
                return true;
            case "floor":
                rendered = "⌊" + FormatTypstFallback(inner) + "⌋";
                return true;
            case "ceil":
                rendered = "⌈" + FormatTypstFallback(inner) + "⌉";
                return true;
            case "mat":
            {
                var rows = SplitTopLevelArgs(inner, ';');
                rendered = "[" + string.Join("; ", rows.Select(r => string.Join(", ", SplitTopLevelArgs(r, ',').Select(FormatTypstFallback)))) + "]";
                return true;
            }
            case "cases":
            {
                var rows = SplitTopLevelArgs(inner, ',');
                rendered = "{ " + string.Join("; ", rows.Select(FormatTypstFallback)) + " }";
                return true;
            }
            case "cancel":
                rendered = ApplyCombiningMark(FormatTypstFallback(inner), "\u0336", true);
                return true;
            case "overbrace" or "underbrace":
            {
                var args = SplitTopLevelArgs(inner, ',');
                rendered = args.Count >= 2
                    ? $"{FormatTypstFallback(args[0])} [{FormatTypstFallback(args[1])}]"
                    : FormatTypstFallback(inner);
                return true;
            }
            default:
                return false;
        }
    }

    // ─── Core LaTeX -> Unicode Recursive-Descent Formatter ────────────────────

    private sealed class FormatContext(bool isDark)
    {
        public bool IsDark { get; } = isDark;
        public bool HadScriptFallback { get; set; }
        public bool HadUnknownCommand { get; set; }
    }

    private static List<StyledMathRun> FormatInternal(string source, FormatContext ctx)
    {
        var expanded = source.Contains(@"\ce{", StringComparison.Ordinal)
            ? LatexPreprocessor.ExpandChemistry(source)
            : source;
        var pos = 0;
        return ParseSequence(expanded, ref pos, StyleState.Default, ctx, stopAtBrace: false, stopAtBracket: false, stopAtEnv: false, stopAtRight: false);
    }

    private static List<StyledMathRun> ParseSequence(string src, ref int pos, StyleState state, FormatContext ctx,
        bool stopAtBrace, bool stopAtBracket, bool stopAtEnv, bool stopAtRight)
    {
        var runs = new List<StyledMathRun>();
        var bracketDepth = 0;

        while (pos < src.Length)
        {
            var ch = src[pos];
            if (ch == '%')
            {
                while (pos < src.Length && src[pos] != '\n') pos++;
                continue;
            }
            if (stopAtBrace && ch == '}') break;
            if (stopAtBracket)
            {
                if (ch == '[') bracketDepth++;
                else if (ch == ']')
                {
                    if (bracketDepth == 0) break;
                    bracketDepth--;
                }
            }
            if (stopAtEnv && ch == '&') break;
            if (ch == '\\')
            {
                var peekCmd = PeekCommandName(src, pos);
                if (stopAtEnv && peekCmd is "\\" or "end" or "cr") break;
                if (stopAtRight && peekCmd == "right") break;
            }

            if (char.IsWhiteSpace(ch))
            {
                while (pos < src.Length && char.IsWhiteSpace(src[pos])) pos++;
                AppendRun(runs, " ", state);
                continue;
            }
            if (ch == '~')
            {
                pos++;
                AppendRun(runs, " ", state);
                continue;
            }
            if (ch == '{')
            {
                pos++;
                var inner = ParseSequence(src, ref pos, state, ctx, stopAtBrace: true, stopAtBracket: false, stopAtEnv: false, stopAtRight: false);
                if (pos < src.Length && src[pos] == '}') pos++;
                runs.AddRange(inner);
                continue;
            }
            if (ch == '}')
            {
                pos++;
                continue;
            }
            if (ch is '^' or '_')
            {
                var isSup = ch == '^';
                pos++;
                var arg = ParseArgument(src, ref pos, state, ctx);
                AppendScriptRuns(runs, arg, state, isSup, ctx);
                continue;
            }
            if (ch == '\'')
            {
                var count = 0;
                while (pos < src.Length && src[pos] == '\'') { count++; pos++; }
                var prime = count switch { 1 => "′", 2 => "″", 3 => "‴", _ => new string('′', count) };
                AppendRun(runs, prime, state);
                continue;
            }
            if (ch == '\\')
            {
                var cmdRuns = ParseCommand(src, ref pos, state, ctx, stopAtBrace, stopAtBracket, stopAtEnv, stopAtRight);
                runs.AddRange(cmdRuns);
                continue;
            }

            pos++;
            AppendRun(runs, ApplyFont(ch.ToString(), state.Font), state);
        }

        return runs;
    }

    private static List<StyledMathRun> ParseArgument(string src, ref int pos, StyleState state, FormatContext ctx)
    {
        SkipSpaces(src, ref pos);
        if (pos >= src.Length) return [];
        if (src[pos] == '{')
        {
            pos++;
            var inner = ParseSequence(src, ref pos, state, ctx, stopAtBrace: true, stopAtBracket: false, stopAtEnv: false, stopAtRight: false);
            if (pos < src.Length && src[pos] == '}') pos++;
            return inner;
        }
        if (src[pos] == '}') return [];
        if (src[pos] == '\\')
            return ParseCommand(src, ref pos, state, ctx, false, false, false, false);
        var ch = src[pos++];
        return [MakeRun(ApplyFont(ch.ToString(), state.Font), state)];
    }

    private static List<StyledMathRun>? ParseOptional(string src, ref int pos, StyleState state, FormatContext ctx)
    {
        var save = pos;
        SkipSpaces(src, ref pos);
        if (pos >= src.Length || src[pos] != '[') { pos = save; return null; }
        pos++;
        var inner = ParseSequence(src, ref pos, state, ctx, stopAtBrace: false, stopAtBracket: true, stopAtEnv: false, stopAtRight: false);
        if (pos < src.Length && src[pos] == ']') pos++;
        return inner;
    }

    private static string ParseRawArgument(string src, ref int pos)
    {
        SkipSpaces(src, ref pos);
        if (pos >= src.Length) return "";
        if (src[pos] != '{')
        {
            if (src[pos] == '\\') return ReadCommandName(src, ref pos);
            return src[pos++].ToString();
        }
        var end = FindMatchingBrace(src, pos);
        if (end < 0)
        {
            var rest = src[(pos + 1)..].Trim();
            pos = src.Length;
            return rest;
        }
        var content = src.Substring(pos + 1, end - pos - 1).Trim();
        pos = end + 1;
        return content;
    }

    private static string? ParseRawOptional(string src, ref int pos)
    {
        var save = pos;
        SkipSpaces(src, ref pos);
        if (pos >= src.Length || src[pos] != '[') { pos = save; return null; }
        var end = src.IndexOf(']', pos + 1);
        if (end < 0) { pos = save; return null; }
        var content = src.Substring(pos + 1, end - pos - 1).Trim();
        pos = end + 1;
        return content;
    }

    private static List<StyledMathRun> ParseCommand(string src, ref int pos, StyleState state, FormatContext ctx,
        bool stopAtBrace, bool stopAtBracket, bool stopAtEnv, bool stopAtRight)
    {
        var name = ReadCommandName(src, ref pos);
        if (name.Length == 0) return [MakeRun("\\", state)];

        if (Symbols.TryGetValue(name, out var sym))
            return [MakeRun(sym, state)];
        if (Spaces.TryGetValue(name, out var sp))
            return sp.Length == 0 ? [] : [MakeRun(sp, state)];
        if (Functions.Contains(name))
            return [MakeRun(name, state with { Font = MathFont.Plain })];
        if (IgnoredCommands.Contains(name))
            return [];

        if (Accents.TryGetValue(name, out var accent))
        {
            var inner = ParseArgument(src, ref pos, state, ctx);
            return ApplyAccentRuns(inner, accent.Mark, accent.Each);
        }

        if (SizeCommands.Contains(name))
        {
            var d = ParseDelimiter(src, ref pos);
            return d.Length == 0 ? [] : [MakeRun(d, state)];
        }

        switch (name)
        {
            case "mathbb" or "Bbb":
                return ParseArgument(src, ref pos, state with { Font = MathFont.Bb }, ctx);
            case "mathcal" or "mathscr":
                return ParseArgument(src, ref pos, state with { Font = MathFont.Cal }, ctx);
            case "mathfrak":
                return ParseArgument(src, ref pos, state with { Font = MathFont.Frak }, ctx);
            case "mathbf" or "boldsymbol" or "bm" or "pmb":
                return ParseArgument(src, ref pos, state with { Font = MathFont.Bold, Bold = true }, ctx);
            case "mathit":
                return ParseArgument(src, ref pos, state with { Font = MathFont.Italic, Italic = true }, ctx);
            case "mathrm" or "mathsf" or "mathtt" or "text" or "textrm" or "texttt" or "textsf" or "textnormal" or "mbox" or "hbox" or "operatorname" or "operatorname*":
                return ParseArgument(src, ref pos, state with { Font = MathFont.Plain }, ctx);
            case "textbf":
                return ParseArgument(src, ref pos, state with { Bold = true, Font = MathFont.Plain }, ctx);
            case "textit" or "textsl" or "emph":
                return ParseArgument(src, ref pos, state with { Italic = true, Font = MathFont.Plain }, ctx);
            case "color":
            {
                var model = ParseRawOptional(src, ref pos);
                var colorSpec = ParseRawArgument(src, ref pos);
                var rgb = LatexPreprocessor.ResolveColorRgb(colorSpec, model, ctx.IsDark);
                var nextState = rgb is { } c ? state with { FgRgb = c } : state;
                SkipSpaces(src, ref pos);
                if (pos < src.Length && src[pos] == '{')
                    return ParseArgument(src, ref pos, nextState, ctx);
                return ParseSequence(src, ref pos, nextState, ctx, stopAtBrace, stopAtBracket, stopAtEnv, stopAtRight);
            }
            case "textcolor":
            {
                var model = ParseRawOptional(src, ref pos);
                var colorSpec = ParseRawArgument(src, ref pos);
                var rgb = LatexPreprocessor.ResolveColorRgb(colorSpec, model, ctx.IsDark);
                var nextState = rgb is { } c ? state with { FgRgb = c } : state;
                return ParseArgument(src, ref pos, nextState, ctx);
            }
            case "colorbox":
            {
                var model = ParseRawOptional(src, ref pos);
                var colorSpec = ParseRawArgument(src, ref pos);
                var rgb = LatexPreprocessor.ResolveColorRgb(colorSpec, model, isDark: false);
                var nextState = rgb is { } c ? state with { BgRgb = c } : state;
                return ParseArgument(src, ref pos, nextState, ctx);
            }
            case "fcolorbox":
            {
                var borderModel = ParseRawOptional(src, ref pos);
                var borderSpec = ParseRawArgument(src, ref pos);
                var bgModel = ParseRawOptional(src, ref pos);
                var bgSpec = ParseRawArgument(src, ref pos);
                var borderRgb = LatexPreprocessor.ResolveColorRgb(borderSpec, borderModel, ctx.IsDark);
                var bgRgb = LatexPreprocessor.ResolveColorRgb(bgSpec, bgModel, isDark: false);
                var borderState = borderRgb is { } bc ? state with { FgRgb = bc } : state;
                var bodyState = bgRgb is { } bg ? state with { BgRgb = bg } : state;
                var outRuns = new List<StyledMathRun> { MakeRun("[", borderState) };
                outRuns.AddRange(ParseArgument(src, ref pos, bodyState, ctx));
                outRuns.Add(MakeRun("]", borderState));
                return outRuns;
            }
            case "frac" or "dfrac" or "tfrac" or "cfrac":
            {
                var num = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var den = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var numPlain = JoinPlain(num);
                var denPlain = JoinPlain(den);
                if (IsUniformState(num, state) && IsUniformState(den, state) &&
                    VulgarFractions.TryGetValue($"{numPlain}/{denPlain}", out var vulgar))
                    return [MakeRun(vulgar, state)];
                var outRuns = new List<StyledMathRun>();
                AppendWrappedRuns(outRuns, num, state);
                outRuns.Add(MakeRun("/", state));
                AppendWrappedRuns(outRuns, den, state);
                return outRuns;
            }
            case "binom" or "dbinom" or "tbinom":
            {
                var n = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var k = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var outRuns = new List<StyledMathRun> { MakeRun("C(", state) };
                outRuns.AddRange(n);
                outRuns.Add(MakeRun(", ", state));
                outRuns.AddRange(k);
                outRuns.Add(MakeRun(")", state));
                return outRuns;
            }
            case "sqrt":
            {
                var idx = ParseOptional(src, ref pos, state, ctx);
                var body = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var prefix = "√";
                if (idx is not null)
                {
                    var deg = JoinPlain(idx).Trim();
                    prefix = deg == "3" ? "∛" : deg == "4" ? "∜" : $"{ToSuperscriptOrRaw(deg)}√";
                }
                var outRuns = new List<StyledMathRun> { MakeRun(prefix, state) };
                AppendWrappedRuns(outRuns, body, state);
                return outRuns;
            }
            case "left":
            {
                var left = ParseDelimiter(src, ref pos);
                var body = ParseSequence(src, ref pos, state, ctx, stopAtBrace: false, stopAtBracket: false, stopAtEnv: false, stopAtRight: true);
                var right = "";
                if (PeekCommandName(src, pos) == "right")
                {
                    ReadCommandName(src, ref pos);
                    right = ParseDelimiter(src, ref pos);
                }
                var outRuns = new List<StyledMathRun>();
                if (left.Length > 0) outRuns.Add(MakeRun(left, state));
                outRuns.AddRange(TrimRuns(body));
                if (right.Length > 0) outRuns.Add(MakeRun(right, state));
                return outRuns;
            }
            case "right" or "middle":
            {
                var d = ParseDelimiter(src, ref pos);
                return d.Length == 0 ? [] : [MakeRun(d, state)];
            }
            case "boxed" or "fbox":
            {
                var body = ParseArgument(src, ref pos, state, ctx);
                var outRuns = new List<StyledMathRun> { MakeRun("[", state) };
                outRuns.AddRange(TrimRuns(body));
                outRuns.Add(MakeRun("]", state));
                return outRuns;
            }
            case "cancel" or "bcancel" or "xcancel":
            {
                var body = ParseArgument(src, ref pos, state, ctx);
                return ApplyAccentRuns(body, "\u0336", each: true);
            }
            case "overbrace" or "underbrace":
                return ParseArgument(src, ref pos, state, ctx);
            case "overset" or "stackrel":
            {
                var over = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var baseRuns = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var outRuns = new List<StyledMathRun>(baseRuns);
                AppendScriptRuns(outRuns, over, state, isSup: true, ctx);
                return outRuns;
            }
            case "underset":
            {
                var under = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var baseRuns = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var outRuns = new List<StyledMathRun>(baseRuns);
                AppendScriptRuns(outRuns, under, state, isSup: false, ctx);
                return outRuns;
            }
            case "xrightarrow" or "xleftarrow" or "xRightarrow" or "xLeftarrow" or "xleftrightarrow" or "xLeftrightarrow":
            {
                var below = ParseOptional(src, ref pos, state, ctx);
                var above = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var arrow = name switch
                {
                    "xleftarrow" => "←", "xRightarrow" => "⇒", "xLeftarrow" => "⇐",
                    "xleftrightarrow" => "↔", "xLeftrightarrow" => "⇔", _ => "→"
                };
                var outRuns = new List<StyledMathRun> { MakeRun(arrow, state) };
                if (above.Count > 0) AppendScriptRuns(outRuns, above, state, isSup: true, ctx);
                if (below is { Count: > 0 }) AppendScriptRuns(outRuns, TrimRuns(below), state, isSup: false, ctx);
                return outRuns;
            }
            case "pmod":
            {
                var body = TrimRuns(ParseArgument(src, ref pos, state, ctx));
                var outRuns = new List<StyledMathRun> { MakeRun(" (mod ", state) };
                outRuns.AddRange(body);
                outRuns.Add(MakeRun(")", state));
                return outRuns;
            }
            case "not":
            {
                var next = ParseArgument(src, ref pos, state, ctx);
                var plain = JoinPlain(next).Trim();
                if (plain.Length == 1 && Negated.TryGetValue(plain[0], out var neg))
                    return [MakeRun(neg, state)];
                if (plain.Length > 0)
                    return [MakeRun(plain + "\u0338", state)];
                return [];
            }
            case "begin":
            {
                var env = ParseRawArgument(src, ref pos);
                return ParseEnvironment(src, ref pos, env, state, ctx);
            }
            case "end":
                ParseRawArgument(src, ref pos);
                return [];
            case "phantom" or "hphantom" or "vphantom" or "label" or "ref" or "eqref":
                ParseRawArgument(src, ref pos);
                return [];
            case "\\" or "cr":
                ParseRawOptional(src, ref pos);
                return [MakeRun("; ", state)];
            default:
                ctx.HadUnknownCommand = true;
                return [MakeRun("\\" + name, state)];
        }
    }

    private static List<StyledMathRun> ParseEnvironment(string src, ref int pos, string name, StyleState state, FormatContext ctx)
    {
        var baseName = name.EndsWith('*') ? name[..^1] : name;
        if (baseName is "array" or "subarray" or "tabular" or "alignat" or "alignedat")
            ParseRawArgument(src, ref pos);

        var rows = new List<List<List<StyledMathRun>>>();
        var row = new List<List<StyledMathRun>>();
        while (pos < src.Length)
        {
            row.Add(TrimRuns(ParseSequence(src, ref pos, state, ctx, stopAtBrace: false, stopAtBracket: false, stopAtEnv: true, stopAtRight: false)));
            if (pos >= src.Length) break;
            if (src[pos] == '&') { pos++; continue; }
            var cmd = PeekCommandName(src, pos);
            if (cmd is "\\" or "cr")
            {
                ReadCommandName(src, ref pos);
                ParseRawOptional(src, ref pos);
                rows.Add(row);
                row = [];
                continue;
            }
            if (cmd == "end")
            {
                ReadCommandName(src, ref pos);
                ParseRawArgument(src, ref pos);
                break;
            }
            pos++;
        }
        if (row.Any(c => c.Count > 0) || rows.Count == 0) rows.Add(row);

        var (open, close) = baseName switch
        {
            "pmatrix" => ("(", ")"),
            "bmatrix" => ("[", "]"),
            "Bmatrix" => ("{", "}"),
            "vmatrix" => ("|", "|"),
            "Vmatrix" => ("‖", "‖"),
            "cases" or "dcases" => ("{ ", ""),
            "rcases" => ("", " }"),
            _ => ("", "")
        };
        var isGrid = baseName is "pmatrix" or "bmatrix" or "Bmatrix" or "vmatrix" or "Vmatrix" or "matrix" or "smallmatrix" or "array" or "cases" or "dcases" or "rcases";
        var outRuns = new List<StyledMathRun>();
        if (open.Length > 0) outRuns.Add(MakeRun(open, state));
        for (var r = 0; r < rows.Count; r++)
        {
            if (r > 0) outRuns.Add(MakeRun("; ", state));
            for (var c = 0; c < rows[r].Count; c++)
            {
                if (c > 0) outRuns.Add(MakeRun(isGrid ? ", " : " ", state));
                outRuns.AddRange(rows[r][c]);
            }
        }
        if (close.Length > 0) outRuns.Add(MakeRun(close, state));
        return outRuns;
    }

    private static string ParseDelimiter(string src, ref int pos)
    {
        SkipSpaces(src, ref pos);
        if (pos >= src.Length) return "";
        if (src[pos] == '\\')
        {
            var cmd = ReadCommandName(src, ref pos);
            if (cmd == ".") return "";
            return Symbols.TryGetValue(cmd, out var s) ? s : "";
        }
        var ch = src[pos++];
        return ch == '.' ? "" : ch.ToString();
    }

    private static void AppendScriptRuns(List<StyledMathRun> target, List<StyledMathRun> scriptRuns, StyleState state, bool isSup, FormatContext ctx)
    {
        var trimmed = TrimRuns(scriptRuns);
        var plain = JoinPlain(trimmed);
        if (plain.Length == 0) return;

        if (IsUniformState(trimmed, state) && TryConvertScript(plain, isSup, out var converted))
        {
            AppendRun(target, converted, state);
            return;
        }
        ctx.HadScriptFallback = true;
        var marker = isSup ? "^" : "_";
        if (GraphemeCount(plain) > 1 || !IsUniformState(trimmed, state))
        {
            AppendRun(target, marker + "(", state);
            target.AddRange(trimmed);
            AppendRun(target, ")", state);
        }
        else
        {
            AppendRun(target, marker, state);
            target.AddRange(trimmed);
        }
    }

    private static void AppendScriptPlain(StringBuilder sb, string text, bool isSup)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (TryConvertScript(text, isSup, out var converted)) { sb.Append(converted); return; }
        var marker = isSup ? '^' : '_';
        sb.Append(marker);
        if (GraphemeCount(text) > 1) sb.Append('(').Append(text).Append(')');
        else sb.Append(text);
    }

    private static bool TryConvertScript(string text, bool isSup, out string converted)
    {
        var table = isSup ? Superscripts : Subscripts;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == ' ') continue;
            if (!table.TryGetValue(ch, out var mapped)) { converted = ""; return false; }
            sb.Append(mapped);
        }
        converted = sb.ToString();
        return converted.Length > 0;
    }

    private static string ToSuperscriptOrRaw(string text) =>
        TryConvertScript(text, isSup: true, out var mapped) ? mapped : text;

    private static string ApplyFont(string text, MathFont font)
    {
        if (font == MathFont.Plain || text.Length == 0) return text;
        var sb = new StringBuilder(text.Length * 2);
        foreach (var ch in text)
        {
            sb.Append(font switch
            {
                MathFont.Bb => MapBb(ch),
                MathFont.Cal => MapCal(ch),
                MathFont.Frak => MapFrak(ch),
                MathFont.Bold => MapAlpha(ch, 0x1D400, 0x1D41A, 0x1D7CE),
                MathFont.Italic => ch == 'h' ? "ℎ" : MapAlpha(ch, 0x1D434, 0x1D44E, null),
                _ => ch.ToString()
            });
        }
        return sb.ToString();
    }

    private static string MapBb(char ch) => ch switch
    {
        'C' => "ℂ", 'H' => "ℍ", 'N' => "ℕ", 'P' => "ℙ", 'Q' => "ℚ", 'R' => "ℝ", 'Z' => "ℤ",
        _ => MapAlpha(ch, 0x1D538, 0x1D552, 0x1D7D8)
    };

    private static string MapCal(char ch) => ch switch
    {
        'B' => "ℬ", 'E' => "ℰ", 'F' => "ℱ", 'H' => "ℋ", 'I' => "ℐ", 'L' => "ℒ", 'M' => "ℳ", 'R' => "ℛ",
        'e' => "ℯ", 'g' => "ℊ", 'o' => "ℴ",
        _ => MapAlpha(ch, 0x1D49C, 0x1D4B6, null)
    };

    private static string MapFrak(char ch) => ch switch
    {
        'C' => "ℭ", 'H' => "ℌ", 'I' => "ℑ", 'R' => "ℜ", 'Z' => "ℨ",
        _ => MapAlpha(ch, 0x1D504, 0x1D51E, null)
    };

    private static string MapAlpha(char ch, int upperBase, int lowerBase, int? digitBase)
    {
        if (ch is >= 'A' and <= 'Z') return char.ConvertFromUtf32(upperBase + ch - 'A');
        if (ch is >= 'a' and <= 'z') return char.ConvertFromUtf32(lowerBase + ch - 'a');
        if (digitBase is { } d && ch is >= '0' and <= '9') return char.ConvertFromUtf32(d + ch - '0');
        return ch.ToString();
    }

    private static List<StyledMathRun> ApplyAccentRuns(List<StyledMathRun> runs, string mark, bool each)
    {
        if (runs.Count == 0) return runs;
        if (each)
        {
            return runs.Select(r => r with { Text = ApplyCombiningMark(r.Text, mark, each: true) }).ToList();
        }
        var copy = new List<StyledMathRun>(runs);
        for (var i = copy.Count - 1; i >= 0; i--)
        {
            if (string.IsNullOrWhiteSpace(copy[i].Text)) continue;
            copy[i] = copy[i] with { Text = ApplyCombiningMark(copy[i].Text, mark, each: false) };
            break;
        }
        return copy;
    }

    private static string ApplyCombiningMark(string text, string mark, bool each)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (each)
        {
            var sb = new StringBuilder(text.Length * 2);
            var e = StringInfo.GetTextElementEnumerator(text);
            while (e.MoveNext())
            {
                var g = e.GetTextElement();
                sb.Append(g);
                if (!string.IsNullOrWhiteSpace(g)) sb.Append(mark);
            }
            return sb.ToString();
        }
        var trimmed = text.TrimEnd();
        return trimmed.Length == 0 ? text : trimmed + mark + text[trimmed.Length..];
    }

    private static void AppendWrappedRuns(List<StyledMathRun> dst, List<StyledMathRun> part, StyleState state)
    {
        var plain = JoinPlain(part);
        if (GraphemeCount(plain) > 1)
        {
            dst.Add(MakeRun("(", state));
            dst.AddRange(part);
            dst.Add(MakeRun(")", state));
        }
        else
        {
            dst.AddRange(part);
        }
    }

    private static string WrapIfCompound(string s) => GraphemeCount(s) > 1 ? $"({s})" : s;

    private static StyledMathRun MakeRun(string text, StyleState state) =>
        new(text, state.FgRgb, state.BgRgb, state.Bold, state.Italic);

    private static void AppendRun(List<StyledMathRun> runs, string text, StyleState state)
    {
        if (text.Length == 0) return;
        if (runs.Count > 0)
        {
            var last = runs[^1];
            if (last.ForegroundRgb == state.FgRgb && last.BackgroundRgb == state.BgRgb &&
                last.Bold == state.Bold && last.Italic == state.Italic)
            {
                runs[^1] = last with { Text = last.Text + text };
                return;
            }
        }
        runs.Add(MakeRun(text, state));
    }

    private static List<StyledMathRun> TrimRuns(List<StyledMathRun> runs)
    {
        var outRuns = new List<StyledMathRun>(runs.Count);
        foreach (var r in runs)
        {
            if (r.Text.Length == 0) continue;
            if (outRuns.Count > 0 &&
                outRuns[^1].ForegroundRgb == r.ForegroundRgb &&
                outRuns[^1].BackgroundRgb == r.BackgroundRgb &&
                outRuns[^1].Bold == r.Bold &&
                outRuns[^1].Italic == r.Italic)
                outRuns[^1] = outRuns[^1] with { Text = outRuns[^1].Text + r.Text };
            else
                outRuns.Add(r);
        }
        while (outRuns.Count > 0 && string.IsNullOrWhiteSpace(outRuns[0].Text)) outRuns.RemoveAt(0);
        while (outRuns.Count > 0 && string.IsNullOrWhiteSpace(outRuns[^1].Text)) outRuns.RemoveAt(outRuns.Count - 1);
        if (outRuns.Count > 0)
        {
            outRuns[0] = outRuns[0] with { Text = outRuns[0].Text.TrimStart() };
            outRuns[^1] = outRuns[^1] with { Text = outRuns[^1].Text.TrimEnd() };
        }
        return outRuns;
    }

    private static bool IsUniformState(List<StyledMathRun> runs, StyleState state) =>
        runs.All(r => r.Text.Length == 0 || (r.ForegroundRgb == state.FgRgb && r.BackgroundRgb == state.BgRgb &&
                                             r.Bold == state.Bold && r.Italic == state.Italic));

    private static string JoinPlain(IReadOnlyList<StyledMathRun> runs)
    {
        if (runs.Count == 0) return "";
        if (runs.Count == 1) return runs[0].Text;
        var sb = new StringBuilder();
        foreach (var r in runs) sb.Append(r.Text);
        return sb.ToString();
    }

    private static int GraphemeCount(string s)
    {
        var count = 0;
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext()) count++;
        return count;
    }

    private static Ink MapRgbToInk(int rgb, Ink fallback)
    {
        var r = (rgb >> 16) & 255;
        var g = (rgb >> 8) & 255;
        var b = rgb & 255;
        if (r > 180 && r > g + 45 && r > b + 45) return Ink.Error;
        if (g > 160 && g > r + 35) return Ink.ToolSuccess;
        if (b > 170 && b > r + 35) return Ink.Link;
        if (r > 180 && g > 130 && b < 120) return Ink.SyntaxNumber;
        if (r > 140 && b > 140 && r > g + 20) return Ink.SyntaxKeyword;
        return fallback;
    }

    private static void SkipSpaces(string src, ref int pos)
    {
        while (pos < src.Length && src[pos] == ' ') pos++;
    }

    private static string PeekCommandName(string src, int pos)
    {
        var tmp = pos;
        return ReadCommandName(src, ref tmp);
    }

    private static string ReadCommandName(string src, ref int pos)
    {
        if (pos >= src.Length || src[pos] != '\\') return "";
        pos++;
        if (pos >= src.Length) return "";
        var start = pos;
        if (char.IsAsciiLetter(src[pos]))
        {
            while (pos < src.Length && char.IsAsciiLetter(src[pos])) pos++;
            if (pos < src.Length && src[pos] == '*' && src.AsSpan(start, pos - start).SequenceEqual("operatorname"))
                pos++;
        }
        else
        {
            pos++;
        }
        return src[start..pos];
    }

    internal static int FindMatchingBrace(string s, int openIndex)
    {
        if (openIndex < 0 || openIndex >= s.Length || s[openIndex] != '{') return -1;
        var depth = 0;
        for (var i = openIndex; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    private static int FindMatchingParen(string s, int openIndex)
    {
        if (openIndex < 0 || openIndex >= s.Length || s[openIndex] != '(') return -1;
        var depth = 0;
        var inQuote = false;
        for (var i = openIndex; i < s.Length; i++)
        {
            if (s[i] == '\\' && inQuote) { i++; continue; }
            if (s[i] == '"') { inQuote = !inQuote; continue; }
            if (inQuote) continue;
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitTopLevelArgs(string s, char separator)
    {
        var args = new List<string>();
        var depth = 0;
        var inQuote = false;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && inQuote) { i++; continue; }
            if (ch == '"') { inQuote = !inQuote; continue; }
            if (inQuote) continue;
            if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (ch == separator && depth == 0)
            {
                args.Add(s[start..i].Trim());
                start = i + 1;
            }
        }
        args.Add(s[start..].Trim());
        return args;
    }

    private static bool TryMatch(string s, int pos, string literal) =>
        pos + literal.Length <= s.Length && s.AsSpan(pos, literal.Length).SequenceEqual(literal);
}
