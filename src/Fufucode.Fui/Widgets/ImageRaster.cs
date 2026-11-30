using SkiaSharp;

namespace Fufucode.Fui;

// Decodes any supported raster/vector format, downscales in premultiplied space to avoid
// dark alpha fringes, and encodes into cell-height transparent full-color SIXEL strips.
internal sealed class ImageRaster(string[] strips, int columns, int sourceWidth, int sourceHeight, string formatLabel)
{
    internal const int MaxDisplayWidth = 960;
    internal const int MaxDisplayHeight = 420;

    internal int Columns => columns;
    internal int SourceWidth => sourceWidth;
    internal int SourceHeight => sourceHeight;
    internal string FormatLabel => formatLabel;
    internal IReadOnlyList<string> Strips => strips;

    internal static ImageRaster? Create(ReadOnlySpan<byte> bytes, string? mimeHint, int availableColumns,
        ImageCells cell, int maxRows = 16, DecodedImage? predecoded = null)
    {
        if (bytes.IsEmpty || availableColumns < 1 || maxRows < 1 || cell.Width < 2 || cell.Height < 4) return null;
        var maxW = (int)Math.Min(MaxDisplayWidth, availableColumns * (long)cell.Width);
        var maxH = (int)Math.Min(MaxDisplayHeight, maxRows * (long)cell.Height);
        if (maxW < 1 || maxH < 1) return null;

        var decoded = predecoded ?? ImageDecoder.TryDecode(bytes, mimeHint, maxW, maxH);
        if (decoded is null) return null;

        var rgba = decoded.Rgba;
        var w = decoded.Width;
        var h = decoded.Height;
        if (w > maxW || h > maxH)
        {
            var scale = Math.Min((double)maxW / w, (double)maxH / h);
            var nw = Math.Max(1, (int)Math.Round(w * scale));
            var nh = Math.Max(1, (int)Math.Round(h * scale));
            var resized = ResizePremultiplied(rgba, w, h, nw, nh);
            if (resized is null) return null;
            rgba = resized;
            w = nw;
            h = nh;
        }

        var strips = SixelImage.EncodeColorStrips(rgba, w, h, cell);
        if (strips.Length == 0) return null;
        return new(strips, (w + cell.Width - 1) / cell.Width, decoded.Width, decoded.Height, decoded.FormatLabel);
    }

    // TrueColor Unicode half-block ('▀') fallback when SIXEL is unavailable on the terminal.
    // Packs 2 vertical pixels per terminal row (foreground = upper pixel, background = lower pixel).
    internal static ImageRaster? CreateHalfBlock(ReadOnlySpan<byte> bytes, string? mimeHint, int availableColumns,
        int maxRows = 14, int backgroundRgb = 0x12151C, DecodedImage? predecoded = null)
    {
        if (bytes.IsEmpty || availableColumns < 2 || maxRows < 1) return null;
        var maxCols = Math.Min(availableColumns, 72);
        var maxPixH = Math.Max(2, maxRows * 2);
        var decoded = predecoded ?? ImageDecoder.TryDecode(bytes, mimeHint, maxCols * 4, maxPixH * 4);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) return null;

        // Terminal characters are roughly 1:2 (width:height), and each cell holds 2 vertical pixels -> 1:1 pixel ratio!
        var scale = Math.Min((double)maxCols / decoded.Width, (double)maxPixH / decoded.Height);
        var dstW = Math.Clamp((int)Math.Round(decoded.Width * scale), 2, maxCols);
        var dstH = Math.Clamp((int)Math.Round(decoded.Height * scale), 2, maxPixH);
        if ((dstH & 1) == 1 && dstH < maxPixH) dstH++;

        var rgba = (dstW == decoded.Width && dstH == decoded.Height)
            ? decoded.Rgba
            : ResizePremultiplied(decoded.Rgba, decoded.Width, decoded.Height, dstW, dstH);
        if (rgba is null) return null;

        var bgR = (backgroundRgb >> 16) & 255;
        var bgG = (backgroundRgb >> 8) & 255;
        var bgB = backgroundRgb & 255;

        (byte R, byte G, byte B) Pixel(int x, int y)
        {
            if (y >= dstH) return ((byte)bgR, (byte)bgG, (byte)bgB);
            var idx = (y * dstW + x) * 4;
            var a = rgba[idx + 3];
            if (a == 255) return (rgba[idx], rgba[idx + 1], rgba[idx + 2]);
            if (a == 0) return ((byte)bgR, (byte)bgG, (byte)bgB);
            var inv = 255 - a;
            return (
                (byte)((rgba[idx] * a + bgR * inv + 127) / 255),
                (byte)((rgba[idx + 1] * a + bgG * inv + 127) / 255),
                (byte)((rgba[idx + 2] * a + bgB * inv + 127) / 255));
        }

        var rowCount = (dstH + 1) / 2;
        var strips = new string[rowCount];
        var sb = new System.Text.StringBuilder(dstW * 24 + 16);
        for (var r = 0; r < rowCount; r++)
        {
            sb.Clear();
            int lastFg = -1, lastBg = -1;
            var yTop = r * 2;
            var yBot = yTop + 1;
            for (var x = 0; x < dstW; x++)
            {
                var top = Pixel(x, yTop);
                var bot = Pixel(x, yBot);
                var fg = (top.R << 16) | (top.G << 8) | top.B;
                var bg = (bot.R << 16) | (bot.G << 8) | bot.B;
                if (fg != lastFg || bg != lastBg)
                {
                    sb.Append("\x1b[38;2;").Append(top.R).Append(';').Append(top.G).Append(';').Append(top.B)
                      .Append(";48;2;").Append(bot.R).Append(';').Append(bot.G).Append(';').Append(bot.B).Append('m');
                    lastFg = fg;
                    lastBg = bg;
                }
                sb.Append('▀');
            }
            sb.Append("\x1b[0m");
            strips[r] = sb.ToString();
        }
        return new(strips, dstW, decoded.Width, decoded.Height, decoded.FormatLabel);
    }

    private static byte[]? ResizePremultiplied(byte[] srcRgba, int srcW, int srcH, int dstW, int dstH)
    {
        try
        {
            var byteCount = checked(srcW * srcH * 4);
            var premulInfo = new SKImageInfo(srcW, srcH, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var premulSrc = new SKBitmap(premulInfo);
            var dstPtr = premulSrc.GetPixels();
            if (dstPtr == nint.Zero || premulSrc.ByteCount < byteCount) return null;
            unsafe
            {
                var dstSpan = new Span<byte>((void*)dstPtr, byteCount);
                for (var i = 0; i < byteCount; i += 4)
                {
                    var a = srcRgba[i + 3];
                    if (a == 255)
                    {
                        dstSpan[i] = srcRgba[i];
                        dstSpan[i + 1] = srcRgba[i + 1];
                        dstSpan[i + 2] = srcRgba[i + 2];
                        dstSpan[i + 3] = 255;
                    }
                    else if (a == 0)
                    {
                        dstSpan[i] = dstSpan[i + 1] = dstSpan[i + 2] = dstSpan[i + 3] = 0;
                    }
                    else
                    {
                        dstSpan[i] = (byte)((srcRgba[i] * a + 127) / 255);
                        dstSpan[i + 1] = (byte)((srcRgba[i + 1] * a + 127) / 255);
                        dstSpan[i + 2] = (byte)((srcRgba[i + 2] * a + 127) / 255);
                        dstSpan[i + 3] = a;
                    }
                }
            }

            var resizedInfo = new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var resized = premulSrc.Resize(resizedInfo, SKFilterQuality.High);
            if (resized is null) return null;

            var outRgba = new byte[checked(dstW * dstH * 4)];
            var unpremulInfo = new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            unsafe
            {
                fixed (byte* ptr = outRgba)
                {
                    if (!resized.PeekPixels().ReadPixels(unpremulInfo, (nint)ptr, dstW * 4, 0, 0)) return null;
                }
            }
            return outRgba;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
