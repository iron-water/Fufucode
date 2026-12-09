using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;
using Fufucode.Core.Reading;

namespace Fufucode.Fui;

// Identify and validate image containers safely before decoding untrusted pixel dimensions.
internal static class ProjectImage
{
    internal const int PreviewWidth = 96, PreviewHeight = 64;
    internal const int MaxRawDibBytes = 128 * 1024 * 1024;
    private const int MaxSourceDimension = 32768;
    private const long MaxSourcePixels = 64_000_000;


    internal static ProjectImagePreview CreatePreview(ReadOnlySpan<byte> data, string mimeType)
    {
        if (!ModelImage.Matches(data, mimeType)) throw new InvalidDataException("图片内容与声明的格式不符。");
        try
        {
            using var stream = new SKMemoryStream(data.ToArray());
            using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("图片编码无法解码。");
            var source = codec.Info;
            if (source.Width <= 0 || source.Height <= 0 || source.Width > MaxSourceDimension ||
                source.Height > MaxSourceDimension || (long)source.Width * source.Height > MaxSourcePixels)
                throw new InvalidDataException("图片尺寸过大，无法安全生成预览。");

            var desiredScale = MathF.Min(PreviewWidth / (float)source.Width, PreviewHeight / (float)source.Height);
            var scaled = codec.GetScaledDimensions(desiredScale);
            var width = Math.Clamp(scaled.Width, 1, source.Width);
            var height = Math.Clamp(scaled.Height, 1, source.Height);
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            // Prefer the codec's supported downscale. Small inputs and codecs that cannot scale
            // fall back to a full decode, still bounded by the source-pixel guard above.
            using var decoded = SKBitmap.Decode(codec, info) ??
                ((long)source.Width * source.Height <= 16_000_000 ? SKBitmap.Decode(data.ToArray()) : null) ??
                throw new InvalidDataException("图片像素无法完整解码。");
            return CreateThumbnail(decoded, source.Width, source.Height);
        }
        catch (Exception error) when (error is not (InvalidDataException or OutOfMemoryException or OperationCanceledException))
        {
            throw new InvalidDataException("图片无法解码，未加入附件。", error);
        }
    }

    internal static ProjectImagePreview CreatePreview(DecodedImage image)
    {
        if (!ImageDecoder.IsSafeDimensions(image.Width, image.Height) ||
            image.Rgba.Length < checked(image.Width * image.Height * 4))
            throw new InvalidDataException("图片尺寸或像素数据无效，无法安全生成预览。");
        using var bitmap = ImageDecoder.CreateBitmapFromRgba(image.Rgba, image.Width, image.Height)
            ?? throw new InvalidDataException("图片像素无法生成预览。");
        return CreateThumbnail(bitmap, image.Width, image.Height);
    }

    private static ProjectImagePreview CreateThumbnail(SKBitmap decoded, int sourceWidth, int sourceHeight)
    {
        using var thumbnail = new SKBitmap(new SKImageInfo(PreviewWidth, PreviewHeight,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(thumbnail))
        {
            canvas.Clear(SKColors.Transparent);
            var fit = MathF.Min(PreviewWidth / (float)decoded.Width, PreviewHeight / (float)decoded.Height);
            var w = Math.Min(PreviewWidth, Math.Max(1, (int)MathF.Round(decoded.Width * fit)));
            var h = Math.Min(PreviewHeight, Math.Max(1, (int)MathF.Round(decoded.Height * fit)));
            var destination = new SKRect((PreviewWidth - w) / 2f, (PreviewHeight - h) / 2f,
                (PreviewWidth + w) / 2f, (PreviewHeight + h) / 2f);
            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
            canvas.DrawBitmap(decoded, destination, paint);
            canvas.Flush();
        }
        return new(PreviewWidth, PreviewHeight, thumbnail.Pixels, sourceWidth, sourceHeight);
    }

    internal static string[]? ReadWindowsClipboardFiles() =>
        OperatingSystem.IsWindows() ? WindowsClipboard.ReadDropFiles(includeDirectories: false, ProjectFiles.MaxAttachments) : null;

    internal static string[]? ReadWindowsClipboardEntries(int maxEntries = ProjectFiles.MaxAttachments) =>
        OperatingSystem.IsWindows() ? WindowsClipboard.ReadDropFiles(includeDirectories: true, maxEntries) : null;

    internal static bool HasWindowsClipboardImage() =>
        OperatingSystem.IsWindows() && WindowsClipboard.HasImageFormat();

    // Clipboard images are converted to the same PNG path used by project attachments. Only PNG,
    // CF_DIBV5 and CF_DIB are accepted; the system clipboard is opened read-only and never cleared.
    internal static byte[]? ReadWindowsClipboardPng(int maxBytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("剪贴板图片当前只支持 Windows。");
        return WindowsClipboard.ReadPng(maxBytes);
    }

    internal static byte[]? DecodeClipboardFormats(byte[]? png, byte[]? dibV5, byte[]? dib, int maxBytes) =>
        WindowsClipboard.DecodeClipboardFormats(png, dibV5, dib, maxBytes);

    internal static byte[] DibToPng(ReadOnlySpan<byte> dib, int maxBytes)
    {
        var rawLimit = Math.Max(maxBytes, MaxRawDibBytes);
        if (dib.Length > rawLimit) throw new IOException($"剪贴板原始位图超过 {rawLimit / 1024 / 1024} MiB。");
        if (dib.Length < 40) throw new InvalidDataException("剪贴板 DIB 数据不完整。");
        var header = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (header is not (40 or 52 or 56 or 108 or 124))
            throw new InvalidDataException("剪贴板 DIB 头格式不受支持。");

        var width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var height = Math.Abs((long)signedHeight);
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(dib[12..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        if (width <= 0 || height is 0 or > MaxSourceDimension || width > MaxSourceDimension ||
            planes != 1 || bits is not (24 or 32) || compression is not (0 or 3) ||
            (long)width * height > MaxSourcePixels)
            throw new InvalidDataException("剪贴板 DIB 的尺寸、位深或压缩格式不受支持。");

        var stride = checked(((width * bits + 31) / 32) * 4);
        var pixels = checked((long)stride * height);
        var maskBytes = compression == 3 && header == 40 ? 12 : 0;
        if (maskBytes != 0 && bits == 32 &&
            dib.Length >= checked(40L + 16L + pixels) &&
            BinaryPrimitives.ReadUInt32LittleEndian(dib[(40 + 12)..]) != 0)
            maskBytes = 16;
        var dibPixelOffset = checked((int)header + maskBytes);
        var pixelOffset = checked(14 + dibPixelOffset);
        if (dibPixelOffset > dib.Length || pixels > dib.Length - dibPixelOffset)
            throw new InvalidDataException("剪贴板 DIB 像素数据不完整。");

        var file = new byte[checked(14 + dib.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(file, 0x4d42);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), pixelOffset);
        dib.CopyTo(file.AsSpan(14));

        using var bitmap = SKBitmap.Decode(file) ?? throw new InvalidDataException("剪贴板 DIB 像素无法解码。");
        // Some Windows apps publish opaque BGRA as CF_DIB with an all-zero alpha channel.
        var colors = bitmap.Pixels;
        if (bits == 32 && !colors.Any(color => color.Alpha != 0))
        {
            for (var i = 0; i < colors.Length; i++)
                colors[i] = new SKColor(colors[i].Red, colors[i].Green, colors[i].Blue, 255);
            bitmap.Pixels = colors;
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ??
            throw new InvalidDataException("剪贴板 DIB 无法编码为 PNG。");
        var png = encoded.ToArray();
        if (png.Length > maxBytes) throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
        return png;
    }


    private static class WindowsClipboard
    {
        private const uint CfDib = 8, CfDibV5 = 17, CfHDrop = 15;
        private static readonly uint CfPng = OperatingSystem.IsWindows() ? RegisterClipboardFormatW("PNG") : 0;
        private static readonly uint CfImagePng = OperatingSystem.IsWindows() ? RegisterClipboardFormatW("image/png") : 0;

        internal static bool HasImageFormat()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                return (CfPng != 0 && IsClipboardFormatAvailable(CfPng))
                    || (CfImagePng != 0 && IsClipboardFormatAvailable(CfImagePng))
                    || IsClipboardFormatAvailable(CfDibV5)
                    || IsClipboardFormatAvailable(CfDib);
            }
            catch { return false; }
        }

        internal static string[]? ReadDropFiles(bool includeDirectories = false, int maxEntries = ProjectFiles.MaxAttachments)
        {
            if (!OperatingSystem.IsWindows() || maxEntries <= 0) return null;
            if (!IsClipboardFormatAvailable(CfHDrop)) return null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (!OpenClipboard(0))
                {
                    if (attempt < 3) { Thread.Sleep(15); continue; }
                    return null;
                }
                try
                {
                    if (!TryRead(CfHDrop, 512 * 1024, out var raw) || raw.Length < 24) return null;
                    var offset = BitConverter.ToInt32(raw, 0);
                    var wide = BitConverter.ToInt32(raw, 16) != 0;
                    if (offset < 20 || offset >= raw.Length) return null;
                    var paths = new List<string>(Math.Min(maxEntries, 16));
                    var pos = offset;
                    if (wide)
                    {
                        while (pos + 2 <= raw.Length && paths.Count < maxEntries)
                        {
                            var end = pos;
                            while (end + 2 <= raw.Length && (raw[end] != 0 || raw[end + 1] != 0)) end += 2;
                            if (end == pos) break;
                            var p = System.Text.Encoding.Unicode.GetString(raw, pos, end - pos);
                            if (p.Length > 0 && (File.Exists(p) || (includeDirectories && Directory.Exists(p))))
                                paths.Add(p);
                            pos = end + 2;
                        }
                    }
                    else
                    {
                        while (pos < raw.Length && paths.Count < maxEntries)
                        {
                            var end = pos;
                            while (end < raw.Length && raw[end] != 0) end++;
                            if (end == pos) break;
                            var p = System.Text.Encoding.Default.GetString(raw, pos, end - pos);
                            if (p.Length > 0 && (File.Exists(p) || (includeDirectories && Directory.Exists(p))))
                                paths.Add(p);
                            pos = end + 1;
                        }
                    }
                    return paths.Count == 0 ? null : [.. paths];
                }
                catch { return null; }
                finally { CloseClipboard(); }
            }
            return null;
        }

        internal static byte[]? ReadPng(int maxBytes)
        {
            for (var attempt = 0; attempt < 6; attempt++)
            {
                if (!OpenClipboard(0))
                {
                    if (attempt < 5) { Thread.Sleep(20); continue; }
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开 Windows 剪贴板；它可能正被其他程序占用。");
                }
                try
                {
                    Exception? firstError = null;
                    byte[]? encoded = null;
                    if (CfPng != 0 && TryReadBestEffort(CfPng, maxBytes, out var clipboardPng, ref firstError))
                    {
                        if (ModelImage.Matches(clipboardPng, "image/png")) return clipboardPng;
                        encoded = clipboardPng;
                    }
                    byte[]? mimePng = null;
                    if (CfImagePng != 0 && TryReadBestEffort(CfImagePng, maxBytes, out var qtPng, ref firstError))
                    {
                        if (ModelImage.Matches(qtPng, "image/png")) return qtPng;
                        mimePng = qtPng;
                    }
                    var rawDibLimit = Math.Max(maxBytes, MaxRawDibBytes);
                    var dibV5 = TryReadBestEffort(CfDibV5, rawDibLimit, out var vector, ref firstError) ? vector : null;
                    var dib = TryReadBestEffort(CfDib, rawDibLimit, out var bitmap, ref firstError) ? bitmap : null;
                    if (encoded is null && mimePng is null && dibV5 is null && dib is null && firstError is not null)
                        throw firstError;
                    return DecodeClipboardFormats(encoded ?? mimePng, dibV5, dib, maxBytes);
                }
                finally { CloseClipboard(); }
            }
            return null;
        }

        internal static byte[]? DecodeClipboardFormats(byte[]? png, byte[]? dibV5, byte[]? dib, int maxBytes)
        {
            if (png is { Length: > 0 } && png.Length > maxBytes)
                throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
            var rawDibLimit = Math.Max(maxBytes, MaxRawDibBytes);
            foreach (var raw in new[] { dibV5, dib })
                if (raw is { Length: > 0 } && raw.Length > rawDibLimit)
                    throw new IOException($"剪贴板原始位图超过 {rawDibLimit / 1024 / 1024} MiB。");
            if (png is { Length: > 0 })
            {
                if (ModelImage.Matches(png, "image/png")) return png;
                if (dibV5 is not { Length: > 0 } && dib is not { Length: > 0 })
                    throw new InvalidDataException("剪贴板 PNG 数据无效。");
            }
            if (dibV5 is { Length: > 0 })
            {
                try { return DibToPng(dibV5, maxBytes); }
                catch (InvalidDataException) when (dib is { Length: > 0 }) { }
            }
            if (dib is { Length: > 0 }) return DibToPng(dib, maxBytes);
            return null;
        }

        private static bool TryReadBestEffort(uint format, int maxBytes, out byte[] bytes, ref Exception? firstError)
        {
            try
            {
                return TryRead(format, maxBytes, out bytes);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or Win32Exception)
            {
                firstError ??= ex;
                bytes = [];
                return false;
            }
        }

        private static bool TryRead(uint format, int maxBytes, out byte[] bytes)
        {
            bytes = [];
            var handle = GetClipboardData(format);
            if (handle == 0) return false;
            var size = GlobalSize(handle);
            if (size == 0) throw new InvalidDataException("剪贴板图片数据为空。");
            if ((ulong)size > (uint)maxBytes) throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
            var pointer = GlobalLock(handle);
            if (pointer == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取 Windows 剪贴板图片。");
            try
            {
                bytes = new byte[checked((int)size)];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                return true;
            }
            finally { GlobalUnlock(handle); }
        }

        [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterClipboardFormatW(string format);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint GlobalSize(nint memory);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint memory);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint memory);
    }
}
