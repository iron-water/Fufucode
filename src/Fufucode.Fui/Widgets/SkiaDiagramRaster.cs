using System.Globalization;
using SkiaSharp;

namespace Fufucode.Fui;

// High-contrast dark/light color palette shared across all Skia-rendered FUI diagrams.
internal sealed class DiagramPalette
{
    internal bool IsDark { get; init; }
    internal int BackgroundRgb { get; init; }
    internal SKColor Background { get; init; }
    internal SKColor Surface { get; init; }
    internal SKColor SurfaceAlt { get; init; }
    internal SKColor HeaderBar { get; init; }
    internal SKColor Border { get; init; }
    internal SKColor Grid { get; init; }
    internal SKColor Text { get; init; }
    internal SKColor Muted { get; init; }
    internal SKColor Accent { get; init; }
    internal SKColor Success { get; init; }
    internal SKColor Warning { get; init; }
    internal SKColor Danger { get; init; }
    internal SKColor[] Series { get; init; } = [];

    internal SKColor SeriesColor(int index) =>
        Series[(index % Series.Length + Series.Length) % Series.Length];

    internal static DiagramPalette Dark { get; } = new()
    {
        IsDark = true,
        BackgroundRgb = 0x121622,
        Background = new SKColor(0x12, 0x16, 0x22),
        Surface = new SKColor(0x1C, 0x23, 0x33),
        SurfaceAlt = new SKColor(0x17, 0x1D, 0x2C),
        HeaderBar = new SKColor(0x19, 0x21, 0x33),
        Border = new SKColor(0x33, 0x41, 0x5C),
        Grid = new SKColor(0x27, 0x32, 0x4A),
        Text = new SKColor(0xF1, 0xF5, 0xF9),
        Muted = new SKColor(0x94, 0xA3, 0xB8),
        Accent = new SKColor(0x38, 0xBD, 0xF8),
        Success = new SKColor(0x34, 0xD3, 0x99),
        Warning = new SKColor(0xFB, 0xBF, 0x24),
        Danger = new SKColor(0xFB, 0x71, 0x85),
        Series =
        [
            new SKColor(0x38, 0xBD, 0xF8), // Sky cyan
            new SKColor(0x34, 0xD3, 0x99), // Emerald
            new SKColor(0xFB, 0xBF, 0x24), // Amber
            new SKColor(0xFB, 0x71, 0x85), // Rose
            new SKColor(0xA7, 0x8B, 0xFA), // Violet
            new SKColor(0xFB, 0x92, 0x3C), // Orange
            new SKColor(0x2D, 0xD4, 0xBF), // Teal
            new SKColor(0x60, 0xA5, 0xFA)  // Blue
        ]
    };

    internal static DiagramPalette Light { get; } = new()
    {
        IsDark = false,
        BackgroundRgb = 0xF8FAFC,
        Background = new SKColor(0xF8, 0xFA, 0xFC),
        Surface = new SKColor(0xFF, 0xFF, 0xFF),
        SurfaceAlt = new SKColor(0xF1, 0xF5, 0xF9),
        HeaderBar = new SKColor(0xEE, 0xF2, 0xF7),
        Border = new SKColor(0xCB, 0xD5, 0xE1),
        Grid = new SKColor(0xE2, 0xE8, 0xF0),
        Text = new SKColor(0x0F, 0x17, 0x2A),
        Muted = new SKColor(0x47, 0x55, 0x69),
        Accent = new SKColor(0x02, 0x84, 0xC7),
        Success = new SKColor(0x05, 0x96, 0x69),
        Warning = new SKColor(0xD9, 0x77, 0x06),
        Danger = new SKColor(0xE1, 0x1D, 0x48),
        Series =
        [
            new SKColor(0x02, 0x84, 0xC7), // Ocean blue
            new SKColor(0x05, 0x96, 0x69), // Emerald
            new SKColor(0xD9, 0x77, 0x06), // Amber
            new SKColor(0xE1, 0x1D, 0x48), // Rose
            new SKColor(0x7C, 0x3A, 0xED), // Violet
            new SKColor(0xEA, 0x58, 0x0C), // Orange
            new SKColor(0x0D, 0x94, 0x88), // Teal
            new SKColor(0x4F, 0x46, 0xE5)  // Indigo
        ]
    };

    internal static DiagramPalette For(bool isDark) => isDark ? Dark : Light;

    internal static SKColor WithAlpha(SKColor c, byte alpha) => new(c.Red, c.Green, c.Blue, alpha);

    internal static SKColor Blend(SKColor fg, SKColor bg, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var inv = 1f - t;
        return new SKColor(
            (byte)Math.Clamp((int)MathF.Round(fg.Red * t + bg.Red * inv), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(fg.Green * t + bg.Green * inv), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(fg.Blue * t + bg.Blue * inv), 0, 255),
            255);
    }

    internal static bool TryParseColor(string? spec, out SKColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        var s = spec.Trim().Trim('"', '\'');
        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            if (hex.Length == 3 &&
                int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb3))
            {
                var r = ((rgb3 >> 8) & 0xF) * 17;
                var g = ((rgb3 >> 4) & 0xF) * 17;
                var b = (rgb3 & 0xF) * 17;
                color = new SKColor((byte)r, (byte)g, (byte)b);
                return true;
            }
            if (hex.Length == 6 &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb6))
            {
                color = new SKColor((byte)((rgb6 >> 16) & 0xFF), (byte)((rgb6 >> 8) & 0xFF), (byte)(rgb6 & 0xFF));
                return true;
            }
            if (hex.Length == 8 &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb8))
            {
                color = new SKColor((byte)((argb8 >> 16) & 0xFF), (byte)((argb8 >> 8) & 0xFF), (byte)(argb8 & 0xFF), (byte)((argb8 >> 24) & 0xFF));
                return true;
            }
            return false;
        }

        switch (s.ToLowerInvariant())
        {
            case "blue": case "sky": color = new SKColor(0x38, 0xBD, 0xF8); return true;
            case "cyan": color = new SKColor(0x22, 0xD3, 0xEE); return true;
            case "green": case "emerald": color = new SKColor(0x34, 0xD3, 0x99); return true;
            case "yellow": case "amber": case "gold": color = new SKColor(0xFB, 0xBF, 0x24); return true;
            case "red": case "rose": case "crimson": color = new SKColor(0xFB, 0x71, 0x85); return true;
            case "purple": case "violet": color = new SKColor(0xA7, 0x8B, 0xFA); return true;
            case "orange": color = new SKColor(0xFB, 0x92, 0x3C); return true;
            case "teal": color = new SKColor(0x2D, 0xD4, 0xBF); return true;
            case "indigo": color = new SKColor(0x81, 0x8C, 0xF8); return true;
            case "pink": color = new SKColor(0xF4, 0x72, 0xB6); return true;
            case "gray": case "grey": case "slate": color = new SKColor(0x94, 0xA3, 0xB8); return true;
            default: return false;
        }
    }
}

// Shared high-DPI Skia diagram rasterizer with 2x SSAA, cross-platform CJK font fallback,
// dark/light palettes, and automatic SIXEL + TrueColor half-block output via ImageRaster.
internal static class SkiaDiagramRaster
{
    private const int MinCanvasEdge = 64;
    private const int MaxCanvasEdge = 1600;
    private static readonly byte[] NonEmptySentinel = [1];

    private static readonly Lazy<TypefaceBundle> Fonts = new(ResolveFonts, LazyThreadSafetyMode.ExecutionAndPublication);

    private sealed record TypefaceBundle(
        SKTypeface UiRegular,
        SKTypeface UiBold,
        SKTypeface MonoRegular,
        SKTypeface MonoBold,
        SKTypeface CjkRegular,
        SKTypeface CjkBold,
        bool UiHasCjk,
        bool MonoHasCjk);

    private static TypefaceBundle ResolveFonts()
    {
        string[] uiCandidates =
        [
            "Microsoft YaHei UI", "Microsoft YaHei", "Noto Sans CJK SC", "Noto Sans SC",
            "Source Han Sans SC", "PingFang SC", "WenQuanYi Micro Hei",
            "Segoe UI", "DejaVu Sans", "Liberation Sans", "Arial"
        ];
        string[] monoCandidates =
        [
            "Cascadia Mono", "Consolas", "JetBrains Mono", "Microsoft YaHei UI",
            "Noto Sans Mono CJK SC", "DejaVu Sans Mono", "Liberation Mono", "Courier New"
        ];

        var uiReg = MatchFirst(uiCandidates, SKFontStyle.Normal, preferCjk: true) ?? SKTypeface.Default;
        var uiBold = MatchFirst(uiCandidates, SKFontStyle.Bold, preferCjk: true) ?? uiReg;
        var monoReg = MatchFirst(monoCandidates, SKFontStyle.Normal, preferCjk: false) ?? uiReg;
        var monoBold = MatchFirst(monoCandidates, SKFontStyle.Bold, preferCjk: false) ?? monoReg;

        var uiHasCjk = SupportsCjk(uiReg);
        var monoHasCjk = SupportsCjk(monoReg);

        var cjkReg = uiHasCjk ? uiReg
            : SKFontManager.Default.MatchCharacter('中')
            ?? MatchFirst(uiCandidates, SKFontStyle.Normal, preferCjk: true)
            ?? uiReg;
        var cjkBold = uiHasCjk ? uiBold
            : SKFontManager.Default.MatchFamily(cjkReg.FamilyName, SKFontStyle.Bold)
            ?? cjkReg;

        return new(uiReg, uiBold, monoReg, monoBold, cjkReg, cjkBold, uiHasCjk, monoHasCjk);
    }

    private static SKTypeface? MatchFirst(string[] families, SKFontStyle style, bool preferCjk)
    {
        var mgr = SKFontManager.Default;
        if (preferCjk)
        {
            foreach (var name in families)
            {
                var tf = mgr.MatchFamily(name, style);
                if (tf is not null && MatchesFamily(tf, name) && SupportsCjk(tf))
                    return tf;
                tf?.Dispose();
            }
        }
        foreach (var name in families)
        {
            var tf = mgr.MatchFamily(name, style);
            if (tf is not null && MatchesFamily(tf, name))
                return tf;
            tf?.Dispose();
        }
        return null;
    }

    private static bool MatchesFamily(SKTypeface tf, string requested) =>
        tf.FamilyName.Contains(requested, StringComparison.OrdinalIgnoreCase) ||
        requested.Contains(tf.FamilyName, StringComparison.OrdinalIgnoreCase);

    private static bool SupportsCjk(SKTypeface tf) =>
        tf.GetGlyph('中') != 0 && tf.GetGlyph('A') != 0;

    private static bool ContainsNonAscii(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
            if (ch > 0x7F) return true;
        return false;
    }

    internal static SKTypeface GetTypeface(string? text, bool bold = false, bool mono = false)
    {
        var f = Fonts.Value;
        var needCjk = ContainsNonAscii(text);
        if (mono)
        {
            if (needCjk && !f.MonoHasCjk) return bold ? f.CjkBold : f.CjkRegular;
            return bold ? f.MonoBold : f.MonoRegular;
        }
        if (needCjk && !f.UiHasCjk) return bold ? f.CjkBold : f.CjkRegular;
        return bold ? f.UiBold : f.UiRegular;
    }

    internal static SKPaint MakeTextPaint(float size, SKColor color, bool bold = false, bool mono = false,
        SKTextAlign align = SKTextAlign.Left, string? sampleText = null) => new()
    {
        Color = color,
        TextSize = size,
        Typeface = GetTypeface(sampleText, bold, mono),
        TextAlign = align,
        IsAntialias = true,
        SubpixelText = true
    };

    internal static float MeasureText(string text, float size, bool bold = false, bool mono = false)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        using var paint = MakeTextPaint(size, SKColors.White, bold, mono, SKTextAlign.Left, text);
        return paint.MeasureText(text);
    }

    internal static string TruncateText(string text, float maxWidth, float size, bool bold = false, bool mono = false)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 8f) return "";
        using var paint = MakeTextPaint(size, SKColors.White, bold, mono, SKTextAlign.Left, text);
        if (paint.MeasureText(text) <= maxWidth) return text;
        const string ellipsis = "…";
        var ellW = paint.MeasureText(ellipsis);
        var budget = maxWidth - ellW;
        if (budget <= 0f) return ellipsis;
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (paint.MeasureText(text[..mid]) <= budget) lo = mid;
            else hi = mid - 1;
        }
        return lo <= 0 ? ellipsis : text[..lo].TrimEnd() + ellipsis;
    }

    internal static void DrawTextCentered(SKCanvas canvas, string text, float cx, float cy, float size,
        SKColor color, bool bold = false, bool mono = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var paint = MakeTextPaint(size, color, bold, mono, SKTextAlign.Center, text);
        var fm = paint.FontMetrics;
        var baseline = cy - (fm.Ascent + fm.Descent) * 0.5f;
        canvas.DrawText(text, cx, baseline, paint);
    }

    internal static void DrawTextAligned(SKCanvas canvas, string text, float x, float cy, float size,
        SKColor color, SKTextAlign align, bool bold = false, bool mono = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var paint = MakeTextPaint(size, color, bold, mono, align, text);
        var fm = paint.FontMetrics;
        var baseline = cy - (fm.Ascent + fm.Descent) * 0.5f;
        canvas.DrawText(text, x, baseline, paint);
    }

    internal static void DrawCard(SKCanvas canvas, DiagramPalette p, float w, float h, string? title, out float contentTop)
    {
        canvas.Clear(p.Background);
        using var bgPaint = new SKPaint { Color = p.Background, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var borderPaint = new SKPaint { Color = p.Border, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
        var cardRect = new SKRect(1f, 1f, w - 1f, h - 1f);
        canvas.DrawRoundRect(cardRect, 10f, 10f, bgPaint);

        if (!string.IsNullOrWhiteSpace(title))
        {
            const float headerH = 34f;
            using var headerPaint = new SKPaint { Color = p.HeaderBar, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.Save();
            using (var clipPath = new SKPath())
            {
                clipPath.AddRoundRect(cardRect, 10f, 10f);
                canvas.ClipPath(clipPath);
                canvas.DrawRect(0f, 0f, w, headerH, headerPaint);
            }
            canvas.Restore();

            using var accentBar = new SKPaint { Color = p.Accent, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(12f, 9f, 16f, headerH - 9f), 2f, 2f, accentBar);

            using var divider = new SKPaint { Color = p.Border, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
            canvas.DrawLine(1f, headerH, w - 1f, headerH, divider);

            var shown = TruncateText(title.Trim(), w - 36f, 14f, bold: true);
            DrawTextAligned(canvas, shown, 24f, headerH * 0.5f, 14f, p.Text, SKTextAlign.Left, bold: true);
            contentTop = headerH + 10f;
        }
        else
        {
            contentTop = 14f;
        }

        canvas.DrawRoundRect(cardRect, 10f, 10f, borderPaint);
    }

    internal static void DrawPill(SKCanvas canvas, SKRect rect, SKColor fill, SKColor stroke,
        float strokeWidth = 1.6f, float? radius = null)
    {
        var r = radius ?? MathF.Min(rect.Height * 0.5f, 14f);
        using var fillPaint = new SKPaint { Color = fill, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawRoundRect(rect, r, r, fillPaint);
        if (strokeWidth > 0f && stroke.Alpha > 0)
        {
            using var strokePaint = new SKPaint { Color = stroke, Style = SKPaintStyle.Stroke, StrokeWidth = strokeWidth, IsAntialias = true };
            canvas.DrawRoundRect(rect, r, r, strokePaint);
        }
    }

    internal static void DrawArrowHead(SKCanvas canvas, SKPoint tip, float angleRad, float size, SKColor color)
    {
        var spread = 0.46f;
        var p1 = new SKPoint(tip.X - size * MathF.Cos(angleRad - spread), tip.Y - size * MathF.Sin(angleRad - spread));
        var p2 = new SKPoint(tip.X - size * MathF.Cos(angleRad + spread), tip.Y - size * MathF.Sin(angleRad + spread));
        using var path = new SKPath();
        path.MoveTo(tip);
        path.LineTo(p1);
        path.LineTo(p2);
        path.Close();
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawPath(path, paint);
    }

    // Renders a diagram with 2x SSAA into an ImageRaster (SIXEL when cell is set, TrueColor half-block when cell is null).
    internal static ImageRaster? Render(int logicalWidth, int logicalHeight, int availableColumns,
        ImageCells? cell, bool isDark, string formatLabel,
        Action<SKCanvas, DiagramPalette, float, float> draw, int maxRows = 16)
    {
        if (availableColumns < 4 || maxRows < 1) return null;
        var lw = Math.Clamp(logicalWidth, MinCanvasEdge, MaxCanvasEdge);
        var lh = Math.Clamp(logicalHeight, MinCanvasEdge, MaxCanvasEdge);
        var palette = DiagramPalette.For(isDark);

        try
        {
            int outW, outH;
            if (cell is { } c)
            {
                if (c.Width < 2 || c.Height < 4) return null;
                var maxW = (int)Math.Min(ImageRaster.MaxDisplayWidth, availableColumns * (long)c.Width);
                var maxH = (int)Math.Min(ImageRaster.MaxDisplayHeight, maxRows * (long)c.Height);
                if (maxW < 16 || maxH < 16) return null;
                var scale = Math.Min(1.0, Math.Min((double)maxW / lw, (double)maxH / lh));
                outW = Math.Max(16, (int)Math.Round(lw * scale));
                outH = Math.Max(16, (int)Math.Round(lh * scale));
            }
            else
            {
                var scale = Math.Min(1.0, Math.Min(640.0 / lw, 400.0 / lh));
                outW = Math.Max(16, (int)Math.Round(lw * scale));
                outH = Math.Max(16, (int)Math.Round(lh * scale));
            }

            var rgba = RenderRgbaSsaa(lw, lh, outW, outH, palette, draw);
            if (rgba is null) return null;
            var decoded = new DecodedImage(rgba, outW, outH, formatLabel);

            return cell is { } pixels
                ? ImageRaster.Create(NonEmptySentinel, "image/png", availableColumns, pixels, maxRows, decoded)
                : ImageRaster.CreateHalfBlock(NonEmptySentinel, "image/png", availableColumns, Math.Min(maxRows, 14),
                    palette.BackgroundRgb, decoded);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    // Renders a diagram with 2x SSAA directly to PNG bytes (useful for diagnostics and tests).
    internal static byte[]? RenderPngBytes(int logicalWidth, int logicalHeight, bool isDark,
        Action<SKCanvas, DiagramPalette, float, float> draw)
    {
        var lw = Math.Clamp(logicalWidth, MinCanvasEdge, MaxCanvasEdge);
        var lh = Math.Clamp(logicalHeight, MinCanvasEdge, MaxCanvasEdge);
        var palette = DiagramPalette.For(isDark);
        try
        {
            var rgba = RenderRgbaSsaa(lw, lh, lw, lh, palette, draw);
            if (rgba is null) return null;
            return ImageDecoder.EncodePng(new DecodedImage(rgba, lw, lh, "PNG"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static byte[]? RenderRgbaSsaa(int logicalW, int logicalH, int outW, int outH,
        DiagramPalette palette, Action<SKCanvas, DiagramPalette, float, float> draw)
    {
        var ssW = Math.Min(MaxCanvasEdge * 2, outW * 2);
        var ssH = Math.Min(MaxCanvasEdge * 2, outH * 2);
        var ssInfo = new SKImageInfo(ssW, ssH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var hiRes = new SKBitmap(ssInfo);
        using (var canvas = new SKCanvas(hiRes))
        {
            canvas.Clear(palette.Background);
            canvas.Scale((float)ssW / logicalW, (float)ssH / logicalH);
            draw(canvas, palette, logicalW, logicalH);
            canvas.Flush();
        }

        var dstInfo = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var downsampled = hiRes.Resize(dstInfo, SKFilterQuality.High);
        if (downsampled is null) return null;

        var rgba = new byte[checked(outW * outH * 4)];
        var unpremulInfo = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        unsafe
        {
            fixed (byte* ptr = rgba)
            {
                if (!downsampled.PeekPixels().ReadPixels(unpremulInfo, (nint)ptr, outW * 4, 0, 0))
                    return null;
            }
        }
        return rgba;
    }
}
