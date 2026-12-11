using System.Drawing;
using System.Text;
using CSharpMath.Atom;
using CSharpMath.SkiaSharp;
using SkiaSharp;
using Svg.Skia;

namespace FuFuCode.Fui;

internal readonly record struct ImageCells(
    int Width,
    int Height,
    int Foreground = 0xFFFFFF,
    int Background = 0x181818,
    TerminalGraphicsProtocol Protocol = TerminalGraphicsProtocol.Sixel)
{
    internal static readonly ImageCells Default = new(8, 16);
}

internal sealed record FormulaRenderOptions(
    float Scale = 1.0f,
    float Brightness = 1.15f,
    string ColorMode = "explicit",
    string InlineMode = "auto",
    string MathSyntax = "latex",
    string TikzMode = "builtin",
    bool IsDark = true,
    int MaxWidthPxOverride = 0,
    int MaxHeightPxOverride = 0)
{
    internal static readonly FormulaRenderOptions Default = new();
}

// High-definition 4x SSAA full-color formula & mixed-LaTeX rasterizer.
// Combines CSharpMath (math + TextPainter), LatexPreprocessor (xcolor, semantic color, AMS, mhchem),
// a recursive Skia composite layer (\boxed, \cancel, \xrightarrow, \overbrace/\underbrace, \overset/\underset,
// \fcolorbox, array rules), linear-light area-integrated downsampling with clamped micro-sharpening,
// non-clipping coverage curve, dither-free per-strip SIXEL and linear TrueColor half-block fallback.
internal sealed class FormulaRaster
{
    internal const int MaxSourceLength = 4096;
    internal const int MaxBraceDepth = 64;
    internal const int MaxWidthPx = 2400;
    internal const int MaxHeightPx = 1600;
    internal const int DefaultDarkForeground = 0xF4F8FF;
    internal const int DefaultLightForeground = 0x0F172A;
    internal const int DefaultDarkBackground = 0x12151C;
    internal const int DefaultLightBackground = 0xF8FAFC;

    internal static int GetSsaaFactor(int targetWidth, int targetHeight)
    {
        var area = (long)targetWidth * targetHeight;
        return area <= 360_000 ? 4 : area <= 800_000 ? 3 : 2;
    }

    private readonly string[] _strips;
    private readonly int _columns;

    internal FormulaRaster(string[] strips, int columns, bool isHalfBlock = false, string? unicodeFallback = null)
    {
        _strips = strips;
        _columns = columns;
        IsHalfBlock = isHalfBlock;
        UnicodeFallback = unicodeFallback;
    }

    internal int Columns => _columns;
    internal IReadOnlyList<string> Strips => _strips;
    internal bool IsHalfBlock { get; }
    internal string? UnicodeFallback { get; }

    internal ScreenRow[] ToScreenRows(Ink ink = Ink.Plain)
    {
        if (_strips.Length == 0)
        {
            return string.IsNullOrEmpty(UnicodeFallback)
                ? []
                : [new ScreenRow(UnicodeFallback, ink)];
        }
        var rows = new ScreenRow[_strips.Length];
        for (var i = 0; i < _strips.Length; i++)
        {
            var strip = _strips[i];
            rows[i] = strip.Length == 0
                ? new ScreenRow("", ink)
                : new ScreenRow("", ink, [new ImageStrip(0, strip)]);
        }
        return rows;
    }

    // Backward-compatible 4-argument overload (infers dark/light theme from cell background).
    internal static FormulaRaster? Create(string latex, bool display, int availableColumns, ImageCells cell) =>
        Create(latex, display, availableColumns, (ImageCells?)cell, new FormulaRenderOptions(IsDark: InferIsDark(cell)));

    // Full-featured entry point: supports HD 2x SSAA full-color SIXEL (when cell is provided) or
    // TrueColor half-block fallback (when cell is null), xcolor, semantic mode, chemistry, and composites.
    internal static FormulaRaster? Create(string latex, bool display, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options)
    {
        if (string.IsNullOrWhiteSpace(latex) || latex.Length > MaxSourceLength || availableColumns < 1 || ExceedsBraceDepth(latex))
            return null;

        var opt = ResolveOptions(cell, options);
        if (cell is null)
            return CreateHalfBlock(latex, display, availableColumns, opt, ResolveBackgroundRgb(null, opt.IsDark));

        try
        {
            var localScale = LatexPreprocessor.ExtractLeadingSizeScale(latex, out var bodyLatex);
            var processed = LatexPreprocessor.PreprocessMath(bodyLatex, opt);
            if (processed.Length == 0) return null;

            var effCell = cell.Value;
            var fg = ResolveForeground(effCell, opt.IsDark);
            var effScale = Math.Clamp(Math.Clamp(opt.Scale, 0.35f, 2.5f) * localScale, 0.25f, 3.0f);
            var fontSize = MathF.Max(display ? 12.5f : 10.5f, effCell.Height * (display ? 0.82f : 0.66f)) * effScale;
            var maxWidth = (int)Math.Min(MaxWidthPx, availableColumns * (long)effCell.Width);
            if (opt.MaxWidthPxOverride > 0)
                maxWidth = Math.Clamp(opt.MaxWidthPxOverride, 16, maxWidth);
            if (maxWidth < 8) return null;
            var maxHeight = opt.MaxHeightPxOverride > 0
                ? Math.Clamp(opt.MaxHeightPxOverride, 12, MaxHeightPx)
                : MaxHeightPx;

            return RasterizeMathCore(processed, display, fontSize, maxWidth, maxHeight, availableColumns, effCell, opt, fg, halfBlockBg: null, maxHalfBlockRows: 16);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }

    // TrueColor half-block ('▀') fallback renderer for non-SIXEL terminals.
    internal static FormulaRaster? CreateHalfBlock(string latex, bool display, int availableColumns,
        FormulaRenderOptions? options = null, int? backgroundRgb = null, int maxRows = 14)
    {
        if (string.IsNullOrWhiteSpace(latex) || latex.Length > MaxSourceLength || availableColumns < 2 || maxRows < 1 || ExceedsBraceDepth(latex))
            return null;

        var opt = options ?? FormulaRenderOptions.Default;
        var bg = backgroundRgb ?? ResolveBackgroundRgb(null, opt.IsDark);
        try
        {
            var localScale = LatexPreprocessor.ExtractLeadingSizeScale(latex, out var bodyLatex);
            var processed = LatexPreprocessor.PreprocessMath(bodyLatex, opt);
            if (processed.Length == 0) return null;

            var fg = ResolveForeground(null, opt.IsDark);
            var effScale = Math.Clamp(Math.Clamp(opt.Scale, 0.35f, 2.5f) * localScale, 0.25f, 3.0f);
            // Render at crisp virtual cell height (20px) before packing to TrueColor half-blocks.
            var fontSize = 20f * (display ? 0.85f : 0.68f) * effScale;
            var maxWidth = Math.Min(MaxWidthPx, availableColumns * 10);
            if (opt.MaxWidthPxOverride > 0)
                maxWidth = Math.Clamp(opt.MaxWidthPxOverride, 16, maxWidth);
            var maxHeight = opt.MaxHeightPxOverride > 0
                ? Math.Clamp(opt.MaxHeightPxOverride, 12, MaxHeightPx)
                : MaxHeightPx;
            return RasterizeMathCore(processed, display, fontSize, maxWidth, maxHeight, availableColumns, cell: null, opt, fg, bg, maxRows);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }

    internal static ScreenRow[] CreateHalfBlockRows(string latex, bool display, int availableColumns,
        FormulaRenderOptions? options = null, int? backgroundRgb = null, int maxRows = 14, Ink ink = Ink.Plain)
    {
        var raster = CreateHalfBlock(latex, display, availableColumns, options, backgroundRgb, maxRows);
        if (raster is not null) return raster.ToScreenRows(ink);
        var unicode = UnicodeMath.Format(latex, options?.IsDark ?? true);
        return unicode.Length == 0 ? [] : [new ScreenRow(unicode, ink)];
    }

    // Renders mixed LaTeX prose + math blocks (\textbf, \textit, \color, $...$, $$...$$, \par, theorem/proof)
    // via CSharpMath.SkiaSharp.TextPainter at 2x SSAA into full-color SIXEL or half-block strips.
    internal static FormulaRaster? RenderTextBlock(string latexDoc, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(latexDoc) || latexDoc.Length > MaxSourceLength * 2 || availableColumns < 4)
            return null;

        var opt = ResolveOptions(cell, options);
        try
        {
            var prepared = LatexPreprocessor.PrepareForTextPainter(latexDoc, opt.IsDark);
            if (prepared.Length == 0) return null;

            var cellW = cell?.Width ?? 10;
            var cellH = cell?.Height ?? 20;
            var mathScale = Math.Clamp(opt.Scale, 0.35f, 2.5f);
            var fontSize = MathF.Max(11.5f, cellH * 0.78f) * mathScale;
            const int margin = 3;
            var maxWidth = (int)Math.Min(MaxWidthPx, availableColumns * (long)cellW);
            if (opt.MaxWidthPxOverride > 0)
                maxWidth = Math.Clamp(opt.MaxWidthPxOverride, 16, maxWidth);
            var maxHeight = opt.MaxHeightPxOverride > 0
                ? Math.Clamp(opt.MaxHeightPxOverride, 12, MaxHeightPx)
                : MaxHeightPx;
            var textCanvasW = Math.Max(48f, maxWidth - margin * 2);

            var painter = new TextPainter
            {
                FontSize = fontSize,
                TextColor = ResolveForeground(cell, opt.IsDark),
                DisplayErrorInline = false,
                LaTeX = prepared
            };
            if (painter.ErrorMessage is not null) return null;

            var bounds = painter.Measure(textCanvasW);
            if (!(bounds.Width > 0 && bounds.Height > 0 && float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height)))
                return null;

            var explicitBounds = opt.MaxWidthPxOverride > 0 || opt.MaxHeightPxOverride > 0;
            var minFit = explicitBounds ? 0.20f : 0.45f;
            var scale = Math.Min(1f, (maxWidth - margin * 2) / Math.Max(1f, bounds.Width));
            if (scale < minFit) scale = minFit;
            var scaledH = bounds.Height * scale;
            if (scaledH > maxHeight - margin * 2)
            {
                scale *= (maxHeight - margin * 2) / Math.Max(1f, scaledH);
                if (scale < 0.15f) return null;
            }
            var targetW = Math.Clamp((int)MathF.Ceiling(bounds.Width * scale) + margin * 2, 1, MaxWidthPx);
            var targetH = Math.Clamp((int)MathF.Ceiling(bounds.Height * scale) + margin * 2, 1, MaxHeightPx);
            var ssaaFactor = GetSsaaFactor(targetW, targetH);

            using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(ssaa))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(ssaaFactor);
                canvas.Translate(margin, margin);
                canvas.Scale(scale);
                painter.Draw(canvas, new PointF(-bounds.Left, -bounds.Top), textCanvasW);
                canvas.Flush();
            }

            return EncodeSsaaBitmap(ssaa, targetW, targetH, availableColumns, cell, opt, applyAlphaLift: true, maxHalfBlockRows: 24);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }

    // Unified entry point routing LaTeX math, mixed LaTeX documents, TikZ, Typst documents, and Typst math.
    internal static FormulaRaster? RenderUnified(string source, bool display, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null, string? languageHint = null)
    {
        if (string.IsNullOrWhiteSpace(source) || availableColumns < 1) return null;
        var opt = ResolveOptions(cell, options);
        var lang = languageHint?.Trim().ToLowerInvariant() ?? "";

        if (lang == "tikz" || TikzRaster.IsTikzSource(source))
            return TikzRaster.RenderWithFallback(source, availableColumns, cell, opt);

        if (lang is "typst" or "typ")
            return TypstRaster.RenderDocument(source, availableColumns, cell, opt);

        if (lang is "typst-math" or "typ-math" ||
            (lang.Length == 0 && string.Equals(opt.MathSyntax, "typst", StringComparison.OrdinalIgnoreCase)))
            return TypstRaster.RenderMath(source, display, availableColumns, cell, opt);

        if (display && (lang is "latex" or "tex" or "katex" or "text") && LatexPreprocessor.IsMixedLatexDocument(source))
        {
            var textBlock = RenderTextBlock(source, availableColumns, cell, opt);
            if (textBlock is not null) return textBlock;
        }

        return Create(source, display, availableColumns, cell, opt);
    }

    // ─── Shared High-DPI 2x SSAA & SVG Pipeline Helpers ──────────────────────

    internal static bool InferIsDark(ImageCells? cell)
    {
        if (cell is not { } c) return true;
        var r = (c.Background >> 16) & 255;
        var g = (c.Background >> 8) & 255;
        var b = c.Background & 255;
        return 0.2126 * r + 0.7152 * g + 0.0722 * b < 128.0;
    }

    private static bool ExceedsBraceDepth(string s)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{')
            {
                if (++depth > MaxBraceDepth) return true;
            }
            else if (s[i] == '}' && depth > 0)
            {
                depth--;
            }
        }
        return false;
    }

    internal static FormulaRenderOptions ResolveOptions(ImageCells? cell, FormulaRenderOptions? options)
    {
        if (options is not null) return options;
        return new FormulaRenderOptions(IsDark: InferIsDark(cell));
    }

    internal static SKColor ResolveForeground(ImageCells? cell, bool isDark)
    {
        // High-contrast default foreground ink: luminous chalk (#F4F8FF) on dark bg, crisp ink (#0F172A) on light bg.
        if (cell is { } c && c.Foreground is not (0xFFFFFF or 0x000000))
        {
            var lifted = LatexPreprocessor.EnsureContrast(c.Foreground & 0xFFFFFF, isDark);
            // Boost slightly toward chalk on dark themes if dim
            if (isDark)
            {
                var r = (lifted >> 16) & 255;
                var g = (lifted >> 8) & 255;
                var b = lifted & 255;
                if (0.2126 * r + 0.7152 * g + 0.0722 * b < 210)
                    return new SKColor(0xFF000000u | DefaultDarkForeground);
            }
            return new SKColor(0xFF000000u | (uint)lifted);
        }
        return new SKColor(0xFF000000u | (uint)(isDark ? DefaultDarkForeground : DefaultLightForeground));
    }

    internal static int ResolveBackgroundRgb(ImageCells? cell, bool isDark) =>
        cell is { } c ? (c.Background & 0xFFFFFF) : (isDark ? DefaultDarkBackground : DefaultLightBackground);

    internal static void ApplyAlphaCoverageLift(byte[] rgba, float brightness)
    {
        var gain = Math.Clamp(brightness, 0.5f, 2.0f);
        var k = Math.Clamp(2.20f * gain, 0.70f, 4.50f);
        var rgbBoost = gain >= 1.0f ? 1.0f + (gain - 1.0f) * 0.25f : 0.75f + 0.25f * gain;
        var adjustRgb = MathF.Abs(rgbBoost - 1.0f) > 0.001f;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var a = rgba[i + 3];
            if (a == 0) continue;
            if (a < 255)
            {
                var norm = a / 255f;
                // Smooth monotonic rational coverage curve preserves 1..255 gradation with zero highlight clipping.
                var lifted = (k * norm) / (1f + (k - 1f) * norm);
                rgba[i + 3] = (byte)Math.Clamp((int)MathF.Round(lifted * 255f), 0, 255);
            }
            if (adjustRgb)
            {
                rgba[i] = (byte)Math.Clamp((int)MathF.Round(rgba[i] * rgbBoost), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 1] * rgbBoost), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 2] * rgbBoost), 0, 255);
            }
        }
    }

    internal static FormulaRaster? EncodeSsaaBitmap(SKBitmap ssaaBitmap, int targetWidth, int targetHeight,
        int availableColumns, ImageCells? cell, FormulaRenderOptions options,
        bool applyAlphaLift = true, int maxHalfBlockRows = 20, int? explicitHalfBlockBg = null)
    {
        if (targetWidth < 1 || targetHeight < 1) return null;

        SKBitmap? downsampled = null;
        try
        {
            byte[]? rgba = null;
            if (ssaaBitmap.Width != targetWidth || ssaaBitmap.Height != targetHeight)
            {
                var factor = ssaaBitmap.Width / targetWidth;
                if (factor >= 2 &&
                    ssaaBitmap.Width == targetWidth * factor &&
                    ssaaBitmap.Height == targetHeight * factor)
                {
                    rgba = DownsampleSsaaCrisp(ssaaBitmap, targetWidth, targetHeight, factor);
                }
                if (rgba is null)
                {
                    downsampled = ssaaBitmap.Resize(
                        new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul),
                        SKFilterQuality.High);
                    if (downsampled is null) return null;
                    rgba = SixelImage.ExtractUnpremulRgba(downsampled);
                }
            }
            else
            {
                rgba = SixelImage.ExtractUnpremulRgba(ssaaBitmap);
            }

            if (rgba is null) return null;

            if (applyAlphaLift)
                ApplyAlphaCoverageLift(rgba, options.Brightness);

            if (cell is { } c)
            {
                var strips = SixelImage.EncodeColorStrips(rgba, targetWidth, targetHeight, c, alphaCutoff: 8, allowDither: false);
                if (strips.Length == 0 || strips.All(string.IsNullOrEmpty)) return null;
                return new FormulaRaster(strips, Math.Max(1, (targetWidth + c.Width - 1) / c.Width), isHalfBlock: false);
            }

            var bg = explicitHalfBlockBg ?? ResolveBackgroundRgb(null, options.IsDark);
            var (hbStrips, hbCols) = SixelImage.EncodeHalfBlockStrips(rgba, targetWidth, targetHeight, availableColumns, maxHalfBlockRows, bg);
            if (hbStrips.Length == 0) return null;
            return new FormulaRaster(hbStrips, hbCols, isHalfBlock: true);
        }
        finally
        {
            downsampled?.Dispose();
        }
    }

    private static unsafe byte[]? DownsampleSsaaCrisp(SKBitmap ssaa, int targetWidth, int targetHeight, int factor)
    {
        if (ssaa.ColorType != SKColorType.Rgba8888 || ssaa.AlphaType != SKAlphaType.Premul)
            return null;
        var basePtr = (byte*)ssaa.GetPixels();
        if (basePtr is null) return null;
        var stride = ssaa.RowBytes;
        if (stride < ssaa.Width * 4) return null;

        var pixelCount = checked(targetWidth * targetHeight);
        var alphaBuf = new float[pixelCount];
        var rgba = new byte[checked(pixelCount * 4)];
        var invArea = 1f / (factor * factor);

        for (var y = 0; y < targetHeight; y++)
        {
            var srcY0 = y * factor;
            var dstRow = y * targetWidth;
            for (var x = 0; x < targetWidth; x++)
            {
                var srcX0 = x * factor;
                int sumA = 0;
                float linR = 0f, linG = 0f, linB = 0f;
                for (var sy = 0; sy < factor; sy++)
                {
                    var rowPtr = basePtr + (srcY0 + sy) * stride + srcX0 * 4;
                    for (var sx = 0; sx < factor; sx++)
                    {
                        var p = rowPtr + sx * 4;
                        var sa = p[3];
                        if (sa == 0) continue;
                        sumA += sa;
                        int sr, sg, sb;
                        if (sa == 255)
                        {
                            sr = p[0]; sg = p[1]; sb = p[2];
                        }
                        else
                        {
                            var half = sa >> 1;
                            sr = Math.Min(255, (p[0] * 255 + half) / sa);
                            sg = Math.Min(255, (p[1] * 255 + half) / sa);
                            sb = Math.Min(255, (p[2] * 255 + half) / sa);
                        }
                        linR += SixelImage.SrgbToLinear(sr) * sa;
                        linG += SixelImage.SrgbToLinear(sg) * sa;
                        linB += SixelImage.SrgbToLinear(sb) * sa;
                    }
                }

                var idx = dstRow + x;
                if (sumA > 0)
                {
                    alphaBuf[idx] = sumA * invArea;
                    var invSumA = 1f / sumA;
                    var dst = idx * 4;
                    rgba[dst] = SixelImage.LinearToSrgb(linR * invSumA);
                    rgba[dst + 1] = SixelImage.LinearToSrgb(linG * invSumA);
                    rgba[dst + 2] = SixelImage.LinearToSrgb(linB * invSumA);
                }
            }
        }

        // Clamped halo-free 3x3 Laplacian micro-contrast pass tightens thin horizontal/diagonal strokes.
        const float sharpen = 0.18f;
        for (var y = 0; y < targetHeight; y++)
        {
            var rowBase = y * targetWidth;
            for (var x = 0; x < targetWidth; x++)
            {
                var idx = rowBase + x;
                var a = alphaBuf[idx];
                float aOut;
                if (x > 0 && x < targetWidth - 1 && y > 0 && y < targetHeight - 1 && a > 0f && a < 254.5f)
                {
                    var up = alphaBuf[idx - targetWidth];
                    var down = alphaBuf[idx + targetWidth];
                    var left = alphaBuf[idx - 1];
                    var right = alphaBuf[idx + 1];
                    var nAvg = 0.25f * (up + down + left + right);
                    var minB = MathF.Min(a, MathF.Min(MathF.Min(up, down), MathF.Min(left, right)));
                    var maxB = MathF.Max(a, MathF.Max(MathF.Max(up, down), MathF.Max(left, right)));
                    aOut = Math.Clamp(a + (a - nAvg) * sharpen, minB, maxB);
                }
                else
                {
                    aOut = a;
                }
                rgba[idx * 4 + 3] = (byte)Math.Clamp((int)MathF.Round(aOut), 0, 255);
            }
        }
        return rgba;
    }

    internal static FormulaRaster? RasterizeSvg(ReadOnlySpan<byte> svgBytes, int availableColumns, ImageCells? cell,
        FormulaRenderOptions options, float contentScale = 1.0f, bool applyAlphaLift = true, int maxHalfBlockRows = 24)
    {
        if (svgBytes.IsEmpty || availableColumns < 1) return null;
        try
        {
            var audited = ImageDecoder.UnpackAndAuditSvg(svgBytes);
            if (audited is null) return null;

            using var svg = new SKSvg();
            using var stream = new MemoryStream(audited, writable: false);
            var picture = svg.Load(stream);
            if (picture is null) return null;

            var rect = picture.CullRect;
            if (!(rect.Width > 0 && rect.Height > 0 && float.IsFinite(rect.Width) && float.IsFinite(rect.Height)))
                return null;

            var cellW = cell?.Width ?? 10;
            var maxW = Math.Min(MaxWidthPx, availableColumns * cellW);
            if (options.MaxWidthPxOverride > 0)
                maxW = Math.Clamp(options.MaxWidthPxOverride, 16, maxW);
            var maxH = options.MaxHeightPxOverride > 0
                ? Math.Clamp(options.MaxHeightPxOverride, 12, MaxHeightPx)
                : MaxHeightPx;
            var desiredScale = Math.Clamp(contentScale * Math.Clamp(options.Scale, 0.35f, 2.5f), 0.20f, 4.0f);
            var fitScale = Math.Min(Math.Max(8f, maxW - 8) / rect.Width, Math.Max(6f, maxH - 8) / rect.Height);
            var finalScale = Math.Min(desiredScale, fitScale);
            if (!(finalScale > 0 && float.IsFinite(finalScale))) return null;

            const int margin = 3;
            var targetW = Math.Clamp((int)MathF.Ceiling(rect.Width * finalScale) + margin * 2, 2, MaxWidthPx);
            var targetH = Math.Clamp((int)MathF.Ceiling(rect.Height * finalScale) + margin * 2, 2, MaxHeightPx);
            var ssaaFactor = GetSsaaFactor(targetW, targetH);

            using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(ssaa))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(ssaaFactor);
                canvas.Translate(margin, margin);
                canvas.Scale(finalScale);
                canvas.Translate(-rect.Left, -rect.Top);
                canvas.DrawPicture(picture);
                canvas.Flush();
            }

            return EncodeSsaaBitmap(ssaa, targetW, targetH, availableColumns, cell, options, applyAlphaLift, maxHalfBlockRows);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }

    // Shared math fragment helper used by TikzRaster to draw $...$ labels directly on SKCanvas.
    internal static bool TryMeasureMathFragment(string latex, float fontSize, bool display, SKColor color, bool isDark,
        out float width, out float ascent, out float descent, out Action<SKCanvas, float, float>? draw)
    {
        width = ascent = descent = 0;
        draw = null;
        if (string.IsNullOrWhiteSpace(latex)) return false;
        var opt = new FormulaRenderOptions(IsDark: isDark);
        var processed = LatexPreprocessor.PreprocessMath(latex, opt);
        if (processed.Length == 0) return false;
        var box = BuildMathBox(processed, fontSize, display, color, isDark);
        if (box is null || box.Width <= 0) return false;
        width = box.Width;
        ascent = box.Ascent;
        descent = box.Descent;
        draw = box.Draw;
        return true;
    }

    // ─── Core Math + Composite Rasterization ─────────────────────────────────

    private static FormulaRaster? RasterizeMathCore(string processedLatex, bool display, float fontSize, int maxWidth,
        int maxHeight, int availableColumns, ImageCells? cell, FormulaRenderOptions opt, SKColor fg, int? halfBlockBg, int maxHalfBlockRows)
    {
        var box = BuildMathBox(processedLatex, fontSize, display, fg, opt.IsDark);
        if (box is null || !(box.Width > 0 && box.Height > 0 && float.IsFinite(box.Width) && float.IsFinite(box.Height)))
            return null;

        const int marginX = 2;
        var marginY = display ? 2 : 1;
        var explicitBounds = opt.MaxWidthPxOverride > 0 || opt.MaxHeightPxOverride > 0;
        var minScale = explicitBounds ? 0.15f : 0.30f;
        var scale = Math.Min(1f, Math.Max(4f, maxWidth - marginX * 2) / box.Width);
        if (!explicitBounds && scale < 0.40f) scale = 0.40f;
        else if (explicitBounds && scale < minScale) scale = minScale;
        var scaledH = box.Height * scale;
        if (scaledH > maxHeight - marginY * 2)
        {
            scale *= Math.Max(4f, maxHeight - marginY * 2) / scaledH;
            if (scale < minScale) return null;
        }

        var snapBaseline = scale >= 0.999f;
        var baselineY = snapBaseline ? MathF.Round(box.Ascent) : box.Ascent;
        var targetW = Math.Clamp((int)MathF.Ceiling(box.Width * scale) + marginX * 2, 2, MaxWidthPx);
        var targetH = Math.Clamp((int)MathF.Ceiling((baselineY + box.Descent) * (snapBaseline ? 1f : scale)) + marginY * 2, 2, MaxHeightPx);
        var ssaaFactor = GetSsaaFactor(targetW, targetH);

        using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(ssaa))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(ssaaFactor);
            canvas.Translate(marginX, marginY);
            canvas.Scale(scale);
            box.Draw(canvas, 0f, baselineY);
            canvas.Flush();
        }

        return EncodeSsaaBitmap(ssaa, targetW, targetH, availableColumns, cell, opt,
            applyAlphaLift: true, maxHalfBlockRows: maxHalfBlockRows, explicitHalfBlockBg: halfBlockBg);
    }

    private sealed class MathBox(float width, float ascent, float descent, Action<SKCanvas, float, float> draw)
    {
        public float Width { get; } = width;
        public float Ascent { get; } = ascent;
        public float Descent { get; } = descent;
        public float Height => Ascent + Descent;
        public Action<SKCanvas, float, float> Draw { get; } = draw;
    }

    private static MathBox? BuildMathBox(string latex, float fontSize, bool display, SKColor defaultColor, bool isDark)
    {
        if (string.IsNullOrWhiteSpace(latex))
            return new MathBox(0f, fontSize * 0.5f, fontSize * 0.15f, static (_, _, _) => { });

        if (!LatexPreprocessor.NeedsCompositeRendering(latex))
            return BuildLeafBox(latex, fontSize, display, defaultColor);

        return BuildCompositeSequence(latex, fontSize, display, defaultColor, isDark);
    }

    private static MathBox? BuildLeafBox(string latex, float fontSize, bool display, SKColor color)
    {
        if (string.IsNullOrWhiteSpace(latex))
            return new MathBox(0f, fontSize * 0.5f, fontSize * 0.15f, static (_, _, _) => { });

        var painter = new MathPainter
        {
            AntiAlias = true,
            FontSize = fontSize,
            LineStyle = display ? LineStyle.Display : LineStyle.Text,
            TextColor = color,
            DisplayErrorInline = false,
            LaTeX = latex
        };
        if (painter.ErrorMessage is not null) return null;
        var bounds = painter.Measure();
        if (!(bounds.Width >= 0 && bounds.Height >= 0 && float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height)))
            return null;
        var ascent = MathF.Max(0f, -bounds.Top);
        var descent = MathF.Max(0f, bounds.Bottom);
        if (ascent + descent <= 0.1f) { ascent = fontSize * 0.6f; descent = fontSize * 0.15f; }
        return new MathBox(bounds.Width, ascent, descent, (canvas, x, baselineY) =>
        {
            painter.Draw(canvas, x - bounds.Left, baselineY);
        });
    }

    // Recursive Skia composite layout parser for constructs unsupported natively by CSharpMath 0.5.1:
    // \boxed, \fbox, \fcolorbox, \cancel/\bcancel/\xcancel, \xrightarrow/\xleftarrow/\xrightleftharpoons,
    // \overbrace/\underbrace, \overset/\underset/\stackrel, and \begin{array} with \hline / vertical '|'.
    private static MathBox? BuildCompositeSequence(string src, float fontSize, bool display, SKColor color, bool isDark)
    {
        var items = new List<MathBox>();
        var plain = new StringBuilder();

        bool FlushPlain()
        {
            if (plain.Length == 0) return true;
            var chunk = plain.ToString();
            plain.Clear();
            if (string.IsNullOrWhiteSpace(chunk))
            {
                if (chunk.Length > 0 && items.Count > 0)
                    items.Add(new MathBox(fontSize * 0.22f, fontSize * 0.5f, fontSize * 0.15f, static (_, _, _) => { }));
                return true;
            }
            var leaf = BuildLeafBox(chunk, fontSize, display, color);
            if (leaf is null) return false;
            items.Add(leaf);
            return true;
        }

        var i = 0;
        while (i < src.Length)
        {
            // Check for top-level \color{#RRGGBB}{body} wrapping a composite construct
            if (src[i] == '\\' && TryMatchCompositeCommand(src, i, out var cmd, out var afterCmd))
            {
                if (cmd == "color")
                {
                    var probe = afterCmd;
                    if (LatexPreprocessor.TryReadBraceArg(src, ref probe, out var colorSpec) &&
                        LatexPreprocessor.TryReadBraceArg(src, ref probe, out var body) &&
                        LatexPreprocessor.NeedsCompositeRendering(body))
                    {
                        if (!FlushPlain()) return null;
                        var rgb = LatexPreprocessor.ResolveColorRgb(colorSpec, null, isDark);
                        var nextColor = rgb is { } cVal ? new SKColor(0xFF000000u | (uint)cVal) : color;
                        var inner = BuildMathBox(body, fontSize, display, nextColor, isDark);
                        if (inner is null) return null;
                        items.Add(inner);
                        i = probe;
                        continue;
                    }
                    plain.Append(src[i++]);
                    continue;
                }

                if (cmd == "begin")
                {
                    var probe = afterCmd;
                    if (LatexPreprocessor.TryReadBraceArg(src, ref probe, out var envName))
                    {
                        var endTag = $@"\end{{{envName}}}";
                        var endIdx = FindMatchingEnvironmentEnd(src, i, envName);
                        if (endIdx >= probe)
                        {
                            if (envName == "array")
                            {
                                var specStart = probe;
                                if (LatexPreprocessor.TryReadBraceArg(src, ref specStart, out var colSpec))
                                {
                                    var body = src[specStart..endIdx];
                                    if (colSpec.Contains('|') || body.Contains(@"\hline", StringComparison.Ordinal) ||
                                        LatexPreprocessor.NeedsCompositeRendering(body))
                                    {
                                        if (!FlushPlain()) return null;
                                        var arrBox = BuildRuledArrayBox(colSpec, body, fontSize, display, color, isDark);
                                        if (arrBox is null) return null;
                                        items.Add(arrBox);
                                        i = endIdx + endTag.Length;
                                        continue;
                                    }
                                }
                            }
                            else if (envName is "aligned" or "matrix" or "cases" &&
                                     LatexPreprocessor.NeedsCompositeRendering(src[probe..endIdx]))
                            {
                                if (!FlushPlain()) return null;
                                var alignSpec = envName == "aligned" ? "rlrlrlrl" : envName == "cases" ? "ll" : "";
                                var envBox = BuildRuledArrayBox(alignSpec, src[probe..endIdx], fontSize, display, color, isDark);
                                if (envBox is null) return null;
                                items.Add(envBox);
                                i = endIdx + endTag.Length;
                                continue;
                            }
                            else if (!LatexPreprocessor.NeedsCompositeRendering(src[probe..endIdx]))
                            {
                                plain.Append(src, i, endIdx + endTag.Length - i);
                                i = endIdx + endTag.Length;
                                continue;
                            }
                        }
                    }
                    plain.Append(src[i++]);
                    continue;
                }

                if (!FlushPlain()) return null;
                var pos = afterCmd;
                MathBox? built = cmd switch
                {
                    "boxed" or "fbox" => BuildBoxed(src, ref pos, fontSize, display, color, isDark, borderColor: color, fillColor: null),
                    "fcolorbox" => BuildFColorBox(src, ref pos, fontSize, display, color, isDark),
                    "cancel" or "bcancel" or "xcancel" => BuildCancel(cmd, src, ref pos, fontSize, display, color, isDark),
                    "xrightarrow" or "xleftarrow" or "xrightleftharpoons" or "xleftrightarrow" or "xRightarrow" or "xLeftarrow" =>
                        BuildExtensibleArrow(cmd, src, ref pos, fontSize, display, color, isDark),
                    "overbrace" or "underbrace" => BuildHorizontalBrace(cmd == "overbrace", src, ref pos, fontSize, display, color, isDark),
                    "overset" or "stackrel" => BuildStacked(isOver: true, src, ref pos, fontSize, display, color, isDark),
                    "underset" => BuildStacked(isOver: false, src, ref pos, fontSize, display, color, isDark),
                    _ => null
                };
                if (built is null) return null;
                items.Add(built);
                i = pos;
                continue;
            }

            // Preserve brace groups verbatim when they don't contain composites so CSharpMath sees balanced braces
            if (src[i] == '{')
            {
                var close = UnicodeMath.FindMatchingBrace(src, i);
                if (close > i)
                {
                    var group = src[(i + 1)..close];
                    if (LatexPreprocessor.NeedsCompositeRendering(group))
                    {
                        if (!FlushPlain()) return null;
                        var groupBox = BuildMathBox(group, fontSize, display, color, isDark);
                        if (groupBox is null) return null;
                        items.Add(groupBox);
                        i = close + 1;
                        continue;
                    }
                    plain.Append(src, i, close - i + 1);
                    i = close + 1;
                    continue;
                }
            }

            plain.Append(src[i++]);
        }

        if (!FlushPlain()) return null;
        return CombineHorizontal(items, fontSize);
    }

    private static MathBox CombineHorizontal(List<MathBox> items, float fontSize)
    {
        if (items.Count == 0)
            return new MathBox(0f, fontSize * 0.5f, fontSize * 0.15f, static (_, _, _) => { });
        if (items.Count == 1) return items[0];

        float totalW = 0f, maxAsc = 0f, maxDesc = 0f;
        var offsets = new float[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            offsets[i] = totalW;
            totalW += items[i].Width;
            if (items[i].Ascent > maxAsc) maxAsc = items[i].Ascent;
            if (items[i].Descent > maxDesc) maxDesc = items[i].Descent;
        }
        return new MathBox(totalW, maxAsc, maxDesc, (canvas, x, baselineY) =>
        {
            for (var i = 0; i < items.Count; i++)
                items[i].Draw(canvas, x + offsets[i], baselineY);
        });
    }

    private static MathBox? BuildBoxed(string src, ref int pos, float fontSize, bool display, SKColor color, bool isDark,
        SKColor borderColor, SKColor? fillColor)
    {
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var body)) return null;
        var inner = BuildMathBox(body, fontSize, display, color, isDark);
        if (inner is null) return null;

        var padX = MathF.Max(4f, fontSize * 0.24f);
        var padY = MathF.Max(3f, fontSize * 0.18f);
        var stroke = MathF.Max(1.25f, fontSize * 0.055f);
        var w = inner.Width + padX * 2;
        var asc = inner.Ascent + padY;
        var desc = inner.Descent + padY;
        var radius = MathF.Max(2f, fontSize * 0.08f);

        return new MathBox(w, asc, desc, (canvas, x, baselineY) =>
        {
            var rect = new SKRect(x + stroke * 0.5f, baselineY - asc + stroke * 0.5f,
                x + w - stroke * 0.5f, baselineY + desc - stroke * 0.5f);
            if (fillColor is { } fill)
            {
                using var fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = fill };
                canvas.DrawRoundRect(rect, radius, radius, fillPaint);
            }
            using var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = stroke,
                Color = borderColor
            };
            canvas.DrawRoundRect(rect, radius, radius, borderPaint);
            inner.Draw(canvas, x + padX, baselineY);
        });
    }

    private static MathBox? BuildFColorBox(string src, ref int pos, float fontSize, bool display, SKColor color, bool isDark)
    {
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var borderSpec)) return null;
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var bgSpec)) return null;
        var borderRgb = LatexPreprocessor.ResolveColorRgb(borderSpec, null, isDark, isBackground: false);
        var bgRgb = LatexPreprocessor.ResolveColorRgb(bgSpec, null, isDark, isBackground: true);
        var borderColor = borderRgb is { } b ? new SKColor(0xFF000000u | (uint)b) : color;
        SKColor? fillColor = bgRgb is { } bg ? new SKColor(0xFF000000u | (uint)bg) : null;
        return BuildBoxed(src, ref pos, fontSize, display, color, isDark, borderColor, fillColor);
    }

    private static MathBox? BuildCancel(string cmd, string src, ref int pos, float fontSize, bool display, SKColor color, bool isDark)
    {
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var body)) return null;
        var inner = BuildMathBox(body, fontSize, display, color, isDark);
        if (inner is null) return null;

        var pad = MathF.Max(2f, fontSize * 0.08f);
        var stroke = MathF.Max(1.3f, fontSize * 0.06f);
        var w = inner.Width + pad * 2;
        var asc = inner.Ascent + pad;
        var desc = inner.Descent + pad;
        var slashColor = isDark ? new SKColor(0xF8, 0x71, 0x71, 0xE8) : new SKColor(0xDC, 0x26, 0x26, 0xE8);

        return new MathBox(w, asc, desc, (canvas, x, baselineY) =>
        {
            inner.Draw(canvas, x + pad, baselineY);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = stroke,
                StrokeCap = SKStrokeCap.Round,
                Color = slashColor
            };
            var left = x + pad * 0.4f;
            var right = x + w - pad * 0.4f;
            var top = baselineY - inner.Ascent - pad * 0.35f;
            var bottom = baselineY + inner.Descent + pad * 0.35f;
            if (cmd is "cancel" or "xcancel")
                canvas.DrawLine(left, bottom, right, top, paint);
            if (cmd is "bcancel" or "xcancel")
                canvas.DrawLine(left, top, right, bottom, paint);
        });
    }

    private static MathBox? BuildExtensibleArrow(string cmd, string src, ref int pos, float fontSize, bool display, SKColor color, bool isDark)
    {
        var belowSpec = LatexPreprocessor.TryReadBracketArg(src, ref pos);
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var aboveSpec)) return null;

        var scriptSize = fontSize * 0.68f;
        var above = string.IsNullOrWhiteSpace(aboveSpec) ? null : BuildMathBox(aboveSpec, scriptSize, false, color, isDark);
        var below = string.IsNullOrWhiteSpace(belowSpec) ? null : BuildMathBox(belowSpec, scriptSize, false, color, isDark);
        var labelMaxW = MathF.Max(above?.Width ?? 0f, below?.Width ?? 0f);
        var padSide = MathF.Max(6f, fontSize * 0.32f);
        var arrowW = MathF.Max(fontSize * 1.45f, labelMaxW + padSide * 2.2f);
        var totalW = arrowW + fontSize * 0.28f;
        var mathAxisOffset = fontSize * 0.28f; // mathematical axis sits slightly above baseline
        var gap = MathF.Max(3f, fontSize * 0.16f);
        var stroke = MathF.Max(1.25f, fontSize * 0.055f);

        var asc = mathAxisOffset + gap + (above?.Height ?? fontSize * 0.25f);
        var desc = MathF.Max(fontSize * 0.18f, (below?.Height ?? 0f) + gap - mathAxisOffset + fontSize * 0.15f);

        return new MathBox(totalW, asc, desc, (canvas, x, baselineY) =>
        {
            var x0 = x + fontSize * 0.14f;
            var x1 = x0 + arrowW;
            var axisY = baselineY - mathAxisOffset;
            var head = MathF.Max(4.5f, fontSize * 0.22f);

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = stroke,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                Color = color
            };

            if (cmd == "xrightleftharpoons")
            {
                var sep = MathF.Max(2.2f, fontSize * 0.10f);
                // Top right-pointing harpoon
                canvas.DrawLine(x0, axisY - sep, x1, axisY - sep, paint);
                canvas.DrawLine(x1 - head, axisY - sep - head * 0.55f, x1, axisY - sep, paint);
                // Bottom left-pointing harpoon
                canvas.DrawLine(x0, axisY + sep, x1, axisY + sep, paint);
                canvas.DrawLine(x0 + head, axisY + sep + head * 0.55f, x0, axisY + sep, paint);
            }
            else if (cmd is "xRightarrow" or "xLeftarrow")
            {
                var sep = MathF.Max(1.8f, fontSize * 0.08f);
                var right = cmd == "xRightarrow";
                canvas.DrawLine(right ? x0 : x0 + head * 0.6f, axisY - sep, right ? x1 - head * 0.6f : x1, axisY - sep, paint);
                canvas.DrawLine(right ? x0 : x0 + head * 0.6f, axisY + sep, right ? x1 - head * 0.6f : x1, axisY + sep, paint);
                if (right)
                {
                    canvas.DrawLine(x1 - head, axisY - head * 0.7f, x1, axisY, paint);
                    canvas.DrawLine(x1 - head, axisY + head * 0.7f, x1, axisY, paint);
                }
                else
                {
                    canvas.DrawLine(x0 + head, axisY - head * 0.7f, x0, axisY, paint);
                    canvas.DrawLine(x0 + head, axisY + head * 0.7f, x0, axisY, paint);
                }
            }
            else
            {
                canvas.DrawLine(x0, axisY, x1, axisY, paint);
                if (cmd is "xrightarrow" or "xleftrightarrow")
                {
                    canvas.DrawLine(x1 - head, axisY - head * 0.55f, x1, axisY, paint);
                    canvas.DrawLine(x1 - head, axisY + head * 0.55f, x1, axisY, paint);
                }
                if (cmd is "xleftarrow" or "xleftrightarrow")
                {
                    canvas.DrawLine(x0 + head, axisY - head * 0.55f, x0, axisY, paint);
                    canvas.DrawLine(x0 + head, axisY + head * 0.55f, x0, axisY, paint);
                }
            }

            if (above is not null)
            {
                var ax = x0 + (arrowW - above.Width) * 0.5f;
                var abase = axisY - gap - above.Descent - fontSize * 0.06f;
                above.Draw(canvas, ax, abase);
            }
            if (below is not null)
            {
                var bx = x0 + (arrowW - below.Width) * 0.5f;
                var bbase = axisY + gap + below.Ascent + fontSize * 0.06f;
                below.Draw(canvas, bx, bbase);
            }
        });
    }

    private static MathBox? BuildHorizontalBrace(bool isOver, string src, ref int pos, float fontSize, bool display, SKColor color, bool isDark)
    {
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var bodySpec)) return null;
        var body = BuildMathBox(bodySpec, fontSize, display, color, isDark);
        if (body is null) return null;

        // Read optional ^label (for overbrace) or _label (for underbrace)
        string? labelSpec = null;
        var save = pos;
        while (pos < src.Length && src[pos] == ' ') pos++;
        if (pos < src.Length && ((isOver && src[pos] == '^') || (!isOver && src[pos] == '_')))
        {
            pos++;
            if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var braced))
            {
                while (pos < src.Length && src[pos] == ' ') pos++;
                if (pos < src.Length) braced = src[pos++].ToString();
            }
            labelSpec = braced;
        }
        else pos = save;

        var label = string.IsNullOrWhiteSpace(labelSpec) ? null : BuildMathBox(labelSpec, fontSize * 0.70f, false, color, isDark);
        var braceH = MathF.Max(6f, fontSize * 0.30f);
        var gap = MathF.Max(2.5f, fontSize * 0.12f);
        var totalW = MathF.Max(body.Width, label?.Width ?? 0f);
        var stroke = MathF.Max(1.2f, fontSize * 0.052f);

        var asc = body.Ascent + (isOver ? gap + braceH + (label is not null ? gap + label.Height : 0f) : 0f);
        var desc = body.Descent + (!isOver ? gap + braceH + (label is not null ? gap + label.Height : 0f) : 0f);

        return new MathBox(totalW, asc, desc, (canvas, x, baselineY) =>
        {
            var bx = x + (totalW - body.Width) * 0.5f;
            body.Draw(canvas, bx, baselineY);

            var braceLeft = bx;
            var braceRight = bx + body.Width;
            var midX = (braceLeft + braceRight) * 0.5f;
            var braceY = isOver ? baselineY - body.Ascent - gap : baselineY + body.Descent + gap;
            var tipY = isOver ? braceY - braceH : braceY + braceH;
            var midY = (braceY + tipY) * 0.5f;
            var curl = MathF.Min(body.Width * 0.15f, braceH * 0.9f);

            using var path = new SKPath();
            path.MoveTo(braceLeft, braceY);
            path.CubicTo(braceLeft, midY, braceLeft + curl, midY, braceLeft + curl * 1.4f, midY);
            path.LineTo(midX - curl * 1.1f, midY);
            path.CubicTo(midX - curl * 0.25f, midY, midX, midY, midX, tipY);
            path.CubicTo(midX, midY, midX + curl * 0.25f, midY, midX + curl * 1.1f, midY);
            path.LineTo(braceRight - curl * 1.4f, midY);
            path.CubicTo(braceRight - curl, midY, braceRight, midY, braceRight, braceY);

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = stroke,
                StrokeCap = SKStrokeCap.Round,
                Color = color
            };
            canvas.DrawPath(path, paint);

            if (label is not null)
            {
                var lx = x + (totalW - label.Width) * 0.5f;
                var lbase = isOver ? tipY - gap - label.Descent : tipY + gap + label.Ascent;
                label.Draw(canvas, lx, lbase);
            }
        });
    }

    private static MathBox? BuildStacked(bool isOver, string src, ref int pos, float fontSize, bool display, SKColor color, bool isDark)
    {
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var scriptSpec)) return null;
        if (!LatexPreprocessor.TryReadBraceArg(src, ref pos, out var baseSpec)) return null;

        var baseBox = BuildMathBox(baseSpec, fontSize, display, color, isDark);
        var scriptBox = BuildMathBox(scriptSpec, fontSize * 0.68f, false, color, isDark);
        if (baseBox is null || scriptBox is null) return null;

        var gap = MathF.Max(2f, fontSize * 0.12f);
        var totalW = MathF.Max(baseBox.Width, scriptBox.Width);
        var asc = baseBox.Ascent + (isOver ? gap + scriptBox.Height : 0f);
        var desc = baseBox.Descent + (!isOver ? gap + scriptBox.Height : 0f);

        return new MathBox(totalW, asc, desc, (canvas, x, baselineY) =>
        {
            baseBox.Draw(canvas, x + (totalW - baseBox.Width) * 0.5f, baselineY);
            var sx = x + (totalW - scriptBox.Width) * 0.5f;
            var sbase = isOver
                ? baselineY - baseBox.Ascent - gap - scriptBox.Descent
                : baselineY + baseBox.Descent + gap + scriptBox.Ascent;
            scriptBox.Draw(canvas, sx, sbase);
        });
    }

    private static MathBox? BuildRuledArrayBox(string colSpec, string body, float fontSize, bool display, SKColor color, bool isDark)
    {
        // Parse column alignments (l/c/r) and vertical rule slots between columns.
        var aligns = new List<char>();
        var vRules = new Dictionary<int, int>(); // boundary index (0..colCount) -> rule count (1 or 2)
        foreach (var ch in colSpec)
        {
            if (ch == '|')
            {
                var boundary = aligns.Count;
                vRules[boundary] = vRules.GetValueOrDefault(boundary) + 1;
            }
            else if (ch is 'l' or 'c' or 'r' or 'L' or 'C' or 'R')
            {
                aligns.Add(char.ToLowerInvariant(ch));
            }
        }

        // Split rows on top-level \\ and detect \hline markers.
        var rawRows = SplitTopLevelRows(body);
        var rows = new List<List<MathBox>>();
        var hRules = new HashSet<int>(); // horizontal rule before row index (rows.Count = bottom rule)

        foreach (var rawRow in rawRows)
        {
            var r = rawRow.Trim();
            while (r.StartsWith(@"\hline", StringComparison.Ordinal))
            {
                hRules.Add(rows.Count);
                r = r[@"\hline".Length..].TrimStart();
            }
            if (r.Length == 0) continue;

            var trailingHline = false;
            while (r.EndsWith(@"\hline", StringComparison.Ordinal))
            {
                trailingHline = true;
                r = r[..^@"\hline".Length].TrimEnd();
            }

            var cells = SplitTopLevelColumns(r);
            var rowBoxes = new List<MathBox>(cells.Count);
            foreach (var cellText in cells)
            {
                var box = BuildMathBox(cellText.Trim(), fontSize * 0.92f, false, color, isDark);
                if (box is null) return null;
                rowBoxes.Add(box);
            }
            rows.Add(rowBoxes);
            if (trailingHline) hRules.Add(rows.Count);
        }

        if (rows.Count == 0) return null;
        var colCount = Math.Max(aligns.Count, rows.Max(r => r.Count));
        if (colCount == 0) return null;
        while (aligns.Count < colCount) aligns.Add('c');

        var colWidths = new float[colCount];
        var rowAsc = new float[rows.Count];
        var rowDesc = new float[rows.Count];
        for (var r = 0; r < rows.Count; r++)
        {
            rowAsc[r] = fontSize * 0.65f;
            rowDesc[r] = fontSize * 0.25f;
            for (var c = 0; c < rows[r].Count; c++)
            {
                var b = rows[r][c];
                if (b.Width > colWidths[c]) colWidths[c] = b.Width;
                if (b.Ascent > rowAsc[r]) rowAsc[r] = b.Ascent;
                if (b.Descent > rowDesc[r]) rowDesc[r] = b.Descent;
            }
        }

        var cellPadX = MathF.Max(7f, fontSize * 0.36f);
        var rowGapY = MathF.Max(6f, fontSize * 0.28f);
        var stroke = MathF.Max(1.1f, fontSize * 0.048f);

        var colLeft = new float[colCount + 1];
        float curX = 0f;
        for (var c = 0; c < colCount; c++)
        {
            colLeft[c] = curX;
            curX += colWidths[c] + cellPadX * 2;
        }
        colLeft[colCount] = curX;
        var totalW = curX;

        var rowTop = new float[rows.Count + 1];
        float curY = 0f;
        for (var r = 0; r < rows.Count; r++)
        {
            rowTop[r] = curY;
            curY += rowAsc[r] + rowDesc[r] + rowGapY;
        }
        rowTop[rows.Count] = curY;
        var totalH = curY;

        var mathAxis = fontSize * 0.28f;
        var asc = totalH * 0.5f + mathAxis;
        var desc = totalH - asc;

        return new MathBox(totalW, asc, desc, (canvas, x, baselineY) =>
        {
            var topY = baselineY - asc;
            using var rulePaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = stroke,
                Color = color.WithAlpha(215)
            };

            // Draw cells
            for (var r = 0; r < rows.Count; r++)
            {
                var cellBaseline = topY + rowTop[r] + rowGapY * 0.5f + rowAsc[r];
                for (var c = 0; c < rows[r].Count; c++)
                {
                    var b = rows[r][c];
                    var slotLeft = x + colLeft[c] + cellPadX;
                    var alignOffset = aligns[c] switch
                    {
                        'l' => 0f,
                        'r' => colWidths[c] - b.Width,
                        _ => (colWidths[c] - b.Width) * 0.5f
                    };
                    b.Draw(canvas, slotLeft + alignOffset, cellBaseline);
                }
            }

            // Draw horizontal \hline rules
            foreach (var hr in hRules)
            {
                var ry = topY + rowTop[Math.Clamp(hr, 0, rows.Count)];
                canvas.DrawLine(x, ry, x + totalW, ry, rulePaint);
            }

            // Draw vertical | rules
            foreach (var (boundary, count) in vRules)
            {
                if (boundary < 0 || boundary > colCount) continue;
                var rx = x + colLeft[boundary];
                if (count >= 2)
                {
                    canvas.DrawLine(rx - stroke * 1.1f, topY, rx - stroke * 1.1f, topY + totalH, rulePaint);
                    canvas.DrawLine(rx + stroke * 1.1f, topY, rx + stroke * 1.1f, topY + totalH, rulePaint);
                }
                else
                {
                    canvas.DrawLine(rx, topY, rx, topY + totalH, rulePaint);
                }
            }
        });
    }

    private static bool TryMatchCompositeCommand(string src, int index, out string cmd, out int afterCmd)
    {
        cmd = "";
        afterCmd = index;
        if (index >= src.Length || src[index] != '\\') return false;
        var pos = index + 1;
        var start = pos;
        while (pos < src.Length && char.IsAsciiLetter(src[pos])) pos++;
        if (pos == start) return false;
        var name = src[start..pos];
        if (name is "boxed" or "fbox" or "fcolorbox" or "cancel" or "bcancel" or "xcancel"
            or "xrightarrow" or "xleftarrow" or "xrightleftharpoons" or "xleftrightarrow" or "xRightarrow" or "xLeftarrow"
            or "overbrace" or "underbrace" or "overset" or "underset" or "stackrel" or "begin" or "color")
        {
            cmd = name;
            afterCmd = pos;
            return true;
        }
        return false;
    }

    private static int FindMatchingEnvironmentEnd(string src, int beginIndex, string envName)
    {
        var openTag = $@"\begin{{{envName}}}";
        var closeTag = $@"\end{{{envName}}}";
        var depth = 0;
        var i = beginIndex;
        while (i < src.Length)
        {
            var nextOpen = src.IndexOf(openTag, i, StringComparison.Ordinal);
            var nextClose = src.IndexOf(closeTag, i, StringComparison.Ordinal);
            if (nextClose < 0) return -1;
            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                i = nextOpen + openTag.Length;
                continue;
            }
            depth--;
            if (depth == 0) return nextClose;
            i = nextClose + closeTag.Length;
        }
        return -1;
    }

    private static List<string> SplitTopLevelRows(string body)
    {
        var rows = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '{') { depth++; continue; }
            if (body[i] == '}') { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0 && body[i] == '\\' && i + 1 < body.Length && body[i + 1] == '\\')
            {
                rows.Add(body[start..i]);
                i += 2;
                // Skip optional \\[4pt] spacing argument
                var opt = LatexPreprocessor.TryReadBracketArg(body, ref i);
                _ = opt;
                start = i;
                i--;
            }
        }
        rows.Add(body[start..]);
        return rows;
    }

    private static List<string> SplitTopLevelColumns(string row)
    {
        var cols = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] == '\\') { i++; continue; }
            if (row[i] == '{') { depth++; continue; }
            if (row[i] == '}') { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0 && row[i] == '&')
            {
                cols.Add(row[start..i]);
                start = i + 1;
            }
        }
        cols.Add(row[start..]);
        return cols;
    }
}
