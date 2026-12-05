using System.Globalization;
using System.Text;

namespace Fufucode.Fui;

internal enum TuiColorDepth
{
    Ansi16,
    Ansi256,
    TrueColor
}

internal enum TuiPalette
{
    Dark,
    Light,
    Mono
}

// Ink describes meaning, not a color. This layer resolves it against the active
// palette and the capability the terminal has actually advertised.
internal sealed class TuiTheme
{
    private readonly string _requestedTheme;
    private readonly bool _noColor;
    private readonly string? _term;
    private readonly string? _colorTerm;
    private readonly string? _termProgram;
    private readonly bool _windowsTerminal;
    private readonly string? _colorFgBg;
    private readonly bool _stylingEnabled;
    private readonly string[] _styles;

    private TuiTheme(string? requestedTheme, bool noColor, string? term, string? colorTerm, string? termProgram,
        bool windowsTerminal, string? colorFgBg, int? reportedBackground, bool stylingEnabled)
    {
        _requestedTheme = NormalizeTheme(requestedTheme);
        _noColor = noColor;
        _term = term;
        _colorTerm = colorTerm;
        _termProgram = termProgram;
        _windowsTerminal = windowsTerminal;
        _colorFgBg = colorFgBg;
        _stylingEnabled = stylingEnabled;

        ColorDepth = DetectColorDepth(colorTerm, term, termProgram, windowsTerminal);
        Palette = ResolvePalette(_requestedTheme, noColor, colorFgBg, reportedBackground);
        Reset = !stylingEnabled ? "" : Palette == TuiPalette.Mono ? "\x1b[22m\x1b[23m\x1b[24m\x1b[27m\x1b[29m" : "\x1b[0m";

        var styles = new string[Enum.GetValues<Ink>().Length];
        foreach (var ink in Enum.GetValues<Ink>()) styles[(int)ink] = BuildStyle(ink);
        _styles = styles;
    }

    internal TuiPalette Palette { get; }
    internal TuiColorDepth ColorDepth { get; }
    internal bool ColorsEnabled => _stylingEnabled && Palette != TuiPalette.Mono;
    internal bool StylingEnabled => _stylingEnabled;
    internal bool NeedsBackgroundProbe => _stylingEnabled && Palette != TuiPalette.Mono && _requestedTheme == "auto";
    internal string RequestedTheme => _requestedTheme;
    internal string Reset { get; }
    internal const string BackgroundQuery = "\x1b]11;?\x1b\\";

    internal static TuiTheme FromEnvironment(string? requestedTheme = null, int? reportedBackground = null) => Resolve(
        requestedTheme ?? Environment.GetEnvironmentVariable("FUI_THEME"),
        Environment.GetEnvironmentVariable("NO_COLOR") is not null,
        Environment.GetEnvironmentVariable("TERM"),
        Environment.GetEnvironmentVariable("COLORTERM"),
        Environment.GetEnvironmentVariable("TERM_PROGRAM"),
        Environment.GetEnvironmentVariable("WT_SESSION") is not null,
        Environment.GetEnvironmentVariable("COLORFGBG"),
        reportedBackground);

    internal static TuiTheme Resolve(string? requestedTheme = null, bool noColor = false, string? term = null,
        string? colorTerm = null, string? termProgram = null, bool windowsTerminal = false, string? colorFgBg = null,
        int? reportedBackground = null, bool stylingEnabled = true) =>
        new(requestedTheme, noColor, term, colorTerm, termProgram, windowsTerminal, colorFgBg, reportedBackground,
            stylingEnabled);

    internal static TuiTheme Unstyled { get; } = Resolve(stylingEnabled: false);

    internal TuiTheme WithReportedBackground(int rgb) => Resolve(
        _requestedTheme, _noColor, _term, _colorTerm, _termProgram, _windowsTerminal, _colorFgBg, rgb & 0xFFFFFF,
        _stylingEnabled);

    internal string Style(Ink ink) => (uint)ink < (uint)_styles.Length ? _styles[(int)ink] : "";

    internal string Style(Ink ink, int? fgRgb, int? bgRgb)
    {
        if (fgRgb is null && bgRgb is null) return Style(ink);
        if (!_stylingEnabled) return "";
        if (!ColorsEnabled) return Style(ink);

        var parameters = new StringBuilder(40);
        AppendAttributes(parameters, ink, ColorsEnabled);

        if (fgRgb is { } fg)
        {
            var r = (byte)((fg >> 16) & 0xFF);
            var g = (byte)((fg >> 8) & 0xFF);
            var b = (byte)(fg & 0xFF);
            AppendParameter(parameters, FormatRgbParameter(r, g, b, background: false));
        }
        else if (ink != Ink.Plain)
        {
            var color = ColorFor(SemanticFor(ink), Palette);
            AppendParameter(parameters, FormatChoiceParameter(color));
        }

        if (bgRgb is { } bg)
        {
            var r = (byte)((bg >> 16) & 0xFF);
            var g = (byte)((bg >> 8) & 0xFF);
            var b = (byte)(bg & 0xFF);
            AppendParameter(parameters, FormatRgbParameter(r, g, b, background: true));
        }

        return parameters.Length == 0 ? "" : "\x1b[" + parameters + "m";
    }

    internal static bool TryParseBackgroundReply(string payload, out int rgb)
    {
        rgb = 0;
        if (!payload.StartsWith("11;", StringComparison.Ordinal)) return false;

        var value = payload.AsSpan(3).Trim();
        if (value.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase))
        {
            var channels = value[4..];
            var separators = 0;
            foreach (var ch in channels)
                if (ch == '/') separators++;
            if (separators != 2) return false;

            var parts = channels.ToString().Split('/');
            if (parts.Length != 3 || !TryHexChannel(parts[0], out var red) ||
                !TryHexChannel(parts[1], out var green) || !TryHexChannel(parts[2], out var blue)) return false;
            rgb = (red << 16) | (green << 8) | blue;
            return true;
        }

        if (value.Length == 7 && value[0] == '#' && TryHexByte(value.Slice(1, 2), out var red24) &&
            TryHexByte(value.Slice(3, 2), out var green24) && TryHexByte(value.Slice(5, 2), out var blue24))
        {
            rgb = (red24 << 16) | (green24 << 8) | blue24;
            return true;
        }
        return false;
    }

    private string BuildStyle(Ink ink)
    {
        if (!_stylingEnabled || ink == Ink.Plain) return "";

        var parameters = new StringBuilder(24);
        AppendAttributes(parameters, ink, ColorsEnabled);

        if (ColorsEnabled)
        {
            var color = ColorFor(SemanticFor(ink), Palette);
            AppendParameter(parameters, FormatChoiceParameter(color));
        }

        return parameters.Length == 0 ? "" : "\x1b[" + parameters + "m";
    }

    private static void AppendAttributes(StringBuilder parameters, Ink ink, bool colorsEnabled)
    {
        if (IsBold(ink)) AppendParameter(parameters, "1");
        if (IsDim(ink, colorsEnabled)) AppendParameter(parameters, "2");
        if (IsItalic(ink)) AppendParameter(parameters, "3");
        if (IsUnderline(ink)) AppendParameter(parameters, "4");
        if (ink == Ink.Selection) AppendParameter(parameters, "7");
        if (ink == Ink.MarkdownStrike) AppendParameter(parameters, "9");
    }

    private string FormatChoiceParameter(ColorChoice color) => ColorDepth switch
    {
        TuiColorDepth.TrueColor => $"38;2;{color.Red};{color.Green};{color.Blue}",
        TuiColorDepth.Ansi256 => $"38;5;{color.Ansi256}",
        _ => color.Ansi16.ToString(CultureInfo.InvariantCulture)
    };

    private string FormatRgbParameter(byte red, byte green, byte blue, bool background) => ColorDepth switch
    {
        TuiColorDepth.TrueColor => background
            ? $"48;2;{red};{green};{blue}"
            : $"38;2;{red};{green};{blue}",
        TuiColorDepth.Ansi256 => background
            ? $"48;5;{RgbToAnsi256(red, green, blue)}"
            : $"38;5;{RgbToAnsi256(red, green, blue)}",
        _ => RgbToAnsi16(red, green, blue, background).ToString(CultureInfo.InvariantCulture)
    };

    internal static byte RgbToAnsi256(byte red, byte green, byte blue)
    {
        static int CubeIndex(byte c) => c < 48 ? 0 : c < 115 ? 1 : (c - 35) / 40;
        static int CubeLevel(int idx) => idx == 0 ? 0 : 55 + idx * 40;

        var ri = CubeIndex(red);
        var gi = CubeIndex(green);
        var bi = CubeIndex(blue);
        var cr = CubeLevel(ri);
        var cg = CubeLevel(gi);
        var cb = CubeLevel(bi);
        var cubeDist = (red - cr) * (red - cr) + (green - cg) * (green - cg) + (blue - cb) * (blue - cb);
        var cubeCode = (byte)(16 + 36 * ri + 6 * gi + bi);

        var avg = (red + green + blue) / 3;
        var grayIdx = Math.Clamp((avg - 8 + 5) / 10, 0, 23);
        var grayLevel = 8 + grayIdx * 10;
        var grayDist = (red - grayLevel) * (red - grayLevel) +
            (green - grayLevel) * (green - grayLevel) +
            (blue - grayLevel) * (blue - grayLevel);
        return grayDist < cubeDist ? (byte)(232 + grayIdx) : cubeCode;
    }

    internal static byte RgbToAnsi16(byte red, byte green, byte blue, bool background)
    {
        ReadOnlySpan<(byte Code, byte R, byte G, byte B)> palette =
        [
            (30, 0, 0, 0), (31, 170, 0, 0), (32, 0, 170, 0), (33, 170, 85, 0),
            (34, 0, 0, 170), (35, 170, 0, 170), (36, 0, 170, 170), (37, 170, 170, 170),
            (90, 85, 85, 85), (91, 255, 85, 85), (92, 85, 255, 85), (93, 255, 255, 85),
            (94, 85, 85, 255), (95, 255, 85, 255), (96, 85, 255, 255), (97, 255, 255, 255)
        ];
        var bestCode = (byte)37;
        var bestDist = int.MaxValue;
        foreach (var entry in palette)
        {
            var dr = red - entry.R;
            var dg = green - entry.G;
            var db = blue - entry.B;
            var dist = dr * dr + dg * dg + db * db;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestCode = entry.Code;
            }
        }
        return background ? (byte)(bestCode + 10) : bestCode;
    }

    private static void AppendParameter(StringBuilder builder, string value)
    {
        if (builder.Length > 0) builder.Append(';');
        builder.Append(value);
    }

    private static bool IsBold(Ink ink) => ink is Ink.Header or Ink.User or Ink.Error or Ink.Approval or
        Ink.Composer or Ink.PanelTitle or Ink.Heading or Ink.SyntaxKeyword or Ink.SyntaxType or Ink.DiffAdded or
        Ink.DiffRemoved or Ink.MarkdownStrong or Ink.MarkdownStrongEmphasis or Ink.MarkdownKbd or
        Ink.Heading1 or Ink.Heading2 or Ink.Heading3 or Ink.Heading4 or Ink.Heading5 or
        Ink.AlertNote or Ink.AlertTip or Ink.AlertImportant or Ink.AlertWarning or Ink.AlertCaution or
        Ink.CodeHighlight or Ink.ToolRunning or
        Ink.AnimBright or Ink.AnimPeak or Ink.AnimNotePeak;

    private static bool IsDim(Ink ink, bool colorsEnabled) => colorsEnabled
        ? ink is Ink.Quiet or Ink.Thinking or Ink.Heading6 or Ink.CodeLineNumber
        : ink is Ink.Quiet or Ink.Status or Ink.CodeFence or Ink.Thinking or
            Ink.Info or Ink.Heading6 or Ink.CodeLineNumber;

    private static bool IsItalic(Ink ink) => ink is Ink.MarkdownEmphasis or Ink.MarkdownStrongEmphasis or Ink.Heading6;

    private static bool IsUnderline(Ink ink) => ink is Ink.Link or Ink.MarkdownUnderline or Ink.Heading1 or Ink.MarkdownAbbr;

    private static SemanticColor SemanticFor(Ink ink) => ink switch
    {
        Ink.Header => SemanticColor.Accent,
        Ink.User => SemanticColor.User,
        Ink.Assistant => SemanticColor.Assistant,
        Ink.Tool => SemanticColor.Tool,
        Ink.Quiet => SemanticColor.Quiet,
        Ink.Error => SemanticColor.Error,
        Ink.Status => SemanticColor.Status,
        Ink.Approval => SemanticColor.Approval,
        Ink.Composer => SemanticColor.Composer,
        Ink.PanelTitle => SemanticColor.PanelTitle,
        Ink.Selection => SemanticColor.Selection,
        Ink.Heading => SemanticColor.Heading,
        Ink.Code => SemanticColor.Code,
        Ink.CodeFence => SemanticColor.CodeFence,
        Ink.Thinking => SemanticColor.Thinking,
        Ink.Info => SemanticColor.Info,
        Ink.SyntaxKeyword => SemanticColor.SyntaxKeyword,
        Ink.SyntaxType => SemanticColor.SyntaxType,
        Ink.SyntaxString => SemanticColor.SyntaxString,
        Ink.SyntaxNumber => SemanticColor.SyntaxNumber,
        Ink.SyntaxComment => SemanticColor.SyntaxComment,
        Ink.SyntaxFunction => SemanticColor.SyntaxFunction,
        Ink.SyntaxProperty => SemanticColor.SyntaxProperty,
        Ink.SyntaxOperator => SemanticColor.SyntaxOperator,
        Ink.DiffAdded => SemanticColor.DiffAdded,
        Ink.DiffRemoved => SemanticColor.DiffRemoved,
        Ink.DiffMeta => SemanticColor.DiffMeta,
        Ink.Link => SemanticColor.Link,
        Ink.MarkdownStrong => SemanticColor.Assistant,
        Ink.MarkdownEmphasis => SemanticColor.Assistant,
        Ink.MarkdownStrongEmphasis => SemanticColor.Assistant,
        Ink.MarkdownStrike => SemanticColor.Quiet,
        Ink.MarkdownUnderline => SemanticColor.MarkdownUnderline,
        Ink.MarkdownHighlight => SemanticColor.MarkdownHighlight,
        Ink.MarkdownKbd => SemanticColor.MarkdownKbd,
        Ink.MarkdownScript => SemanticColor.MarkdownScript,
        Ink.MarkdownAbbr => SemanticColor.Info,
        Ink.Heading1 => SemanticColor.Heading1,
        Ink.Heading2 => SemanticColor.Heading,
        Ink.Heading3 => SemanticColor.Heading3,
        Ink.Heading4 => SemanticColor.Heading4,
        Ink.Heading5 => SemanticColor.Heading5,
        Ink.Heading6 => SemanticColor.Heading6,
        Ink.AlertNote => SemanticColor.AlertNote,
        Ink.AlertTip => SemanticColor.AlertTip,
        Ink.AlertImportant => SemanticColor.AlertImportant,
        Ink.AlertWarning => SemanticColor.AlertWarning,
        Ink.AlertCaution => SemanticColor.AlertCaution,
        Ink.CodeLineNumber => SemanticColor.ToolBorder,
        Ink.CodeHighlight => SemanticColor.Heading,
        Ink.QuoteBar => SemanticColor.QuoteBar,
        Ink.Quote => SemanticColor.Quote,
        Ink.ToolSuccess => SemanticColor.ToolSuccess,
        Ink.ToolRunning => SemanticColor.Accent,
        Ink.ToolBorder => SemanticColor.ToolBorder,
        Ink.ToolTitle => SemanticColor.ToolTitle,
        Ink.ToolTarget => SemanticColor.ToolTarget,
        Ink.ToolPath => SemanticColor.ToolPath,
        Ink.ToolWarn => SemanticColor.ToolWarn,
        Ink.ToolError => SemanticColor.ToolError,
        Ink.AnimDim => SemanticColor.AnimDim,
        Ink.AnimLow => SemanticColor.AnimLow,
        Ink.AnimMid => SemanticColor.AnimMid,
        Ink.AnimBright => SemanticColor.AnimBright,
        Ink.AnimPeak => SemanticColor.AnimPeak,
        Ink.AnimNoteLow => SemanticColor.AnimNoteLow,
        Ink.AnimNotePeak => SemanticColor.AnimNotePeak,
        _ => SemanticColor.Assistant
    };

    private static ColorChoice ColorFor(SemanticColor semantic, TuiPalette palette) => palette switch
    {
        TuiPalette.Dark => semantic switch
        {
            SemanticColor.Accent => new(96, 45, 34, 211, 238),
            SemanticColor.User => new(96, 81, 103, 232, 249),
            SemanticColor.Assistant => new(97, 255, 224, 230, 238),
            SemanticColor.Tool => new(96, 44, 38, 198, 218),
            SemanticColor.ToolSuccess => new(92, 78, 95, 184, 138),
            SemanticColor.ToolBorder => new(96, 66, 86, 134, 154),
            SemanticColor.ToolTitle => new(96, 80, 126, 206, 224),
            SemanticColor.ToolTarget => new(37, 250, 184, 198, 214),
            SemanticColor.ToolPath => new(90, 103, 134, 152, 172),
            SemanticColor.ToolWarn => new(33, 179, 227, 179, 65),
            SemanticColor.ToolError => new(91, 167, 229, 115, 115),
            SemanticColor.AnimDim => new(90, 240, 84, 102, 118),
            SemanticColor.AnimLow => new(36, 67, 94, 146, 168),
            SemanticColor.AnimMid => new(96, 74, 86, 194, 232),
            SemanticColor.AnimBright => new(96, 45, 56, 224, 248),
            SemanticColor.AnimPeak => new(97, 231, 235, 250, 255),
            SemanticColor.AnimNoteLow => new(95, 141, 167, 139, 250),
            SemanticColor.AnimNotePeak => new(96, 183, 196, 181, 253),
            SemanticColor.Quiet => new(90, 245, 139, 148, 158),
            SemanticColor.Error => new(91, 203, 255, 107, 107),
            SemanticColor.Status => new(90, 246, 144, 158, 174),
            SemanticColor.Approval => new(93, 221, 227, 179, 65),
            SemanticColor.Composer => new(97, 255, 230, 237, 243),
            SemanticColor.PanelTitle => new(96, 51, 56, 232, 255),
            SemanticColor.Selection => new(97, 255, 240, 246, 252),
            SemanticColor.Heading => new(93, 221, 227, 179, 65),
            SemanticColor.Code => new(96, 45, 86, 182, 194),
            SemanticColor.CodeFence => new(96, 66, 92, 128, 144),
            SemanticColor.Thinking => new(95, 139, 180, 142, 173),
            SemanticColor.Info => new(94, 110, 168, 188, 208),
            SemanticColor.SyntaxKeyword => new(95, 177, 199, 121, 255),
            SemanticColor.SyntaxType => new(96, 80, 121, 192, 255),
            SemanticColor.SyntaxString => new(92, 114, 185, 115, 120),
            SemanticColor.SyntaxNumber => new(93, 209, 154, 102, 64),
            SemanticColor.SyntaxComment => new(90, 98, 112, 128, 138),
            SemanticColor.SyntaxFunction => new(94, 86, 156, 214, 255),
            SemanticColor.SyntaxProperty => new(96, 97, 175, 239, 255),
            SemanticColor.SyntaxOperator => new(90, 180, 181, 188, 198),
            SemanticColor.DiffAdded => new(92, 126, 198, 153, 116),
            SemanticColor.DiffRemoved => new(91, 224, 108, 117, 130),
            SemanticColor.DiffMeta => new(90, 140, 170, 190, 210),
            SemanticColor.Link => new(96, 81, 103, 232, 249),
            SemanticColor.MarkdownUnderline => new(95, 183, 196, 181, 253),
            SemanticColor.MarkdownHighlight => new(93, 227, 253, 224, 71),
            SemanticColor.MarkdownKbd => new(96, 153, 186, 230, 253),
            SemanticColor.MarkdownScript => new(94, 147, 165, 180, 252),
            SemanticColor.Heading1 => new(96, 45, 56, 211, 238),
            SemanticColor.Heading3 => new(96, 81, 103, 232, 249),
            SemanticColor.Heading4 => new(95, 177, 192, 132, 252),
            SemanticColor.Heading5 => new(97, 250, 186, 198, 214),
            SemanticColor.Heading6 => new(90, 246, 148, 163, 184),
            SemanticColor.AlertNote => new(94, 75, 96, 165, 250),
            SemanticColor.AlertTip => new(92, 78, 74, 222, 128),
            SemanticColor.AlertImportant => new(95, 177, 192, 132, 252),
            SemanticColor.AlertWarning => new(93, 220, 251, 191, 36),
            SemanticColor.AlertCaution => new(91, 203, 248, 113, 113),
            SemanticColor.QuoteBar => new(96, 45, 34, 211, 238),
            SemanticColor.Quote => new(97, 252, 204, 218, 232),
            _ => new(97, 255, 224, 230, 238)
        },
        TuiPalette.Light => semantic switch
        {
            SemanticColor.Accent => new(36, 31, 8, 145, 178),
            SemanticColor.User => new(36, 30, 14, 116, 144),
            SemanticColor.Assistant => new(30, 235, 36, 41, 47),
            SemanticColor.Tool => new(36, 31, 8, 145, 178),
            SemanticColor.ToolSuccess => new(32, 28, 31, 136, 61),
            SemanticColor.ToolBorder => new(90, 66, 108, 140, 156),
            SemanticColor.ToolTitle => new(36, 30, 18, 124, 148),
            SemanticColor.ToolTarget => new(30, 238, 52, 66, 84),
            SemanticColor.ToolPath => new(90, 242, 92, 106, 122),
            SemanticColor.ToolWarn => new(33, 136, 172, 118, 12),
            SemanticColor.ToolError => new(31, 160, 207, 34, 46),
            SemanticColor.AnimDim => new(90, 249, 148, 163, 184),
            SemanticColor.AnimLow => new(36, 67, 71, 119, 145),
            SemanticColor.AnimMid => new(36, 31, 14, 148, 184),
            SemanticColor.AnimBright => new(36, 30, 6, 118, 148),
            SemanticColor.AnimPeak => new(30, 232, 12, 74, 110),
            SemanticColor.AnimNoteLow => new(35, 98, 124, 58, 237),
            SemanticColor.AnimNotePeak => new(35, 55, 91, 33, 182),
            SemanticColor.Quiet => new(90, 243, 110, 119, 129),
            SemanticColor.Error => new(31, 124, 207, 34, 46),
            SemanticColor.Status => new(90, 241, 90, 100, 112),
            SemanticColor.Approval => new(33, 130, 154, 103, 0),
            SemanticColor.Composer => new(30, 235, 36, 41, 47),
            SemanticColor.PanelTitle => new(36, 30, 8, 145, 178),
            SemanticColor.Selection => new(30, 235, 31, 35, 40),
            SemanticColor.Heading => new(33, 130, 154, 103, 0),
            SemanticColor.Code => new(36, 30, 15, 107, 116),
            SemanticColor.CodeFence => new(90, 66, 102, 126, 138),
            SemanticColor.Thinking => new(35, 90, 130, 80, 223),
            SemanticColor.Info => new(34, 67, 52, 94, 128),
            SemanticColor.SyntaxKeyword => new(35, 128, 44, 112, 180),
            SemanticColor.SyntaxType => new(36, 74, 9, 105, 218),
            SemanticColor.SyntaxString => new(32, 107, 31, 122, 79),
            SemanticColor.SyntaxNumber => new(33, 166, 148, 86, 0),
            SemanticColor.SyntaxComment => new(90, 112, 120, 128, 140),
            SemanticColor.SyntaxFunction => new(34, 68, 25, 90, 180),
            SemanticColor.SyntaxProperty => new(36, 67, 8, 105, 150),
            SemanticColor.SyntaxOperator => new(90, 72, 85, 99, 112),
            SemanticColor.DiffAdded => new(32, 29, 20, 115, 60),
            SemanticColor.DiffRemoved => new(31, 160, 175, 40, 40),
            SemanticColor.DiffMeta => new(90, 90, 100, 110, 124),
            SemanticColor.Link => new(36, 31, 8, 145, 178),
            SemanticColor.MarkdownUnderline => new(35, 92, 109, 40, 217),
            SemanticColor.MarkdownHighlight => new(33, 136, 161, 98, 7),
            SemanticColor.MarkdownKbd => new(34, 25, 30, 64, 175),
            SemanticColor.MarkdownScript => new(34, 62, 67, 56, 202),
            SemanticColor.Heading1 => new(36, 31, 8, 145, 178),
            SemanticColor.Heading3 => new(36, 30, 14, 116, 144),
            SemanticColor.Heading4 => new(35, 91, 126, 34, 206),
            SemanticColor.Heading5 => new(90, 241, 71, 85, 105),
            SemanticColor.Heading6 => new(90, 244, 100, 116, 139),
            SemanticColor.AlertNote => new(34, 26, 29, 78, 216),
            SemanticColor.AlertTip => new(32, 28, 21, 128, 61),
            SemanticColor.AlertImportant => new(35, 91, 126, 34, 206),
            SemanticColor.AlertWarning => new(33, 130, 180, 83, 9),
            SemanticColor.AlertCaution => new(31, 124, 185, 28, 28),
            SemanticColor.QuoteBar => new(36, 31, 8, 145, 178),
            SemanticColor.Quote => new(30, 238, 52, 64, 78),
            _ => new(30, 235, 36, 41, 47)
        },
        _ => new(39, 255, 255, 255, 255)
    };

    private static TuiPalette ResolvePalette(string requestedTheme, bool noColor, string? colorFgBg,
        int? reportedBackground)
    {
        if (noColor || requestedTheme == "mono") return TuiPalette.Mono;
        if (requestedTheme == "light") return TuiPalette.Light;
        if (requestedTheme == "dark") return TuiPalette.Dark;
        if (reportedBackground is { } rgb) return IsLight(rgb) ? TuiPalette.Light : TuiPalette.Dark;
        if (TryColorFgBg(colorFgBg, out var colorFgBgLight))
            return colorFgBgLight ? TuiPalette.Light : TuiPalette.Dark;
        return TuiPalette.Dark;
    }

    private static string NormalizeTheme(string? requestedTheme) => requestedTheme?.Trim().ToLowerInvariant() switch
    {
        "dark" => "dark",
        "light" => "light",
        "mono" => "mono",
        _ => "auto"
    };

    private static TuiColorDepth DetectColorDepth(string? colorTerm, string? term, string? termProgram,
        bool windowsTerminal)
    {
        var colorTermValue = colorTerm?.Trim().ToLowerInvariant();
        if (colorTermValue is "truecolor" or "24bit") return TuiColorDepth.TrueColor;
        if (windowsTerminal || IsTrueColorProgram(termProgram?.Trim().ToLowerInvariant()))
            return TuiColorDepth.TrueColor;

        var termValue = term?.Trim().ToLowerInvariant() ?? "";
        if (termValue.Contains("truecolor", StringComparison.Ordinal) ||
            termValue.Contains("24bit", StringComparison.Ordinal) ||
            termValue.Contains("direct", StringComparison.Ordinal)) return TuiColorDepth.TrueColor;
        if (termValue.Contains("256color", StringComparison.Ordinal) ||
            termValue.Contains("256-colour", StringComparison.Ordinal)) return TuiColorDepth.Ansi256;
        return TuiColorDepth.Ansi16;
    }

    private static bool IsTrueColorProgram(string? termProgram) => termProgram is "kitty" or "ghostty" or "wezterm" or
        "iterm.app" or "iterm2" or "vscode" or "alacritty" or "warpterminal" or "orca" or "otty" or "rio" or "tern" or
        "monstar" or "rex" or "windows_terminal" or "hyper";

    private static bool TryColorFgBg(string? value, out bool light)
    {
        light = false;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Split(';');
        var background = parts.LastOrDefault(static part => part.Length > 0);
        if (!int.TryParse(background, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ||
            index is < 0 or > 15) return false;
        light = index >= 8;
        return true;
    }

    private static bool IsLight(int rgb)
    {
        var red = (rgb >> 16) & 0xFF;
        var green = (rgb >> 8) & 0xFF;
        var blue = rgb & 0xFF;
        return (299 * red + 587 * green + 114 * blue) / 1000 >= 128;
    }

    private static bool TryHexChannel(string text, out byte value)
    {
        value = 0;
        if (text.Length is < 1 or > 4) return false;
        var parsed = 0;
        foreach (var ch in text)
        {
            var digit = HexDigit(ch);
            if (digit < 0) return false;
            parsed = (parsed << 4) | digit;
        }
        var maximum = (1 << (4 * text.Length)) - 1;
        value = (byte)((parsed * 255 + maximum / 2) / maximum);
        return true;
    }

    private static bool TryHexByte(ReadOnlySpan<char> text, out byte value)
    {
        value = 0;
        if (text.Length != 2) return false;
        var high = HexDigit(text[0]);
        var low = HexDigit(text[1]);
        if (high < 0 || low < 0) return false;
        value = (byte)((high << 4) | low);
        return true;
    }

    private static int HexDigit(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1
    };

    private enum SemanticColor
    {
        Accent,
        User,
        Assistant,
        Tool,
        Quiet,
        Error,
        Status,
        Approval,
        Composer,
        PanelTitle,
        Selection,
        Heading,
        Code,
        CodeFence,
        Thinking,
        Info,
        SyntaxKeyword,
        SyntaxType,
        SyntaxString,
        SyntaxNumber,
        SyntaxComment,
        SyntaxFunction,
        SyntaxProperty,
        SyntaxOperator,
        DiffAdded,
        DiffRemoved,
        DiffMeta,
        Link,
        MarkdownUnderline,
        MarkdownHighlight,
        MarkdownKbd,
        MarkdownScript,
        Heading1,
        Heading3,
        Heading4,
        Heading5,
        Heading6,
        AlertNote,
        AlertTip,
        AlertImportant,
        AlertWarning,
        AlertCaution,
        QuoteBar,
        Quote,
        ToolSuccess,
        ToolBorder,
        ToolTitle,
        ToolTarget,
        ToolPath,
        ToolWarn,
        ToolError,
        AnimDim,
        AnimLow,
        AnimMid,
        AnimBright,
        AnimPeak,
        AnimNoteLow,
        AnimNotePeak
    }

    private readonly record struct ColorChoice(byte Ansi16, byte Ansi256, byte Red, byte Green, byte Blue);
}
