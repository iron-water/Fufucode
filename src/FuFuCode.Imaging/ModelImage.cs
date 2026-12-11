using System.Buffers.Binary;
using SkiaSharp;
using FuFuCode.Core.Reading;

namespace FuFuCode.Imaging;

/// <summary>
/// 发给视觉模型的图片：校验文件头、解析宽高、非原生格式转 PNG、超限等比缩放压缩。
/// FUI 附件与 FumoHost 的 <c>read_file</c> 转码共用这一份。
/// </summary>
internal static class ModelImage
{
    /// <summary>
    /// <c>read_file</c> 读图片的转码与缩放器：非原生格式转 PNG，超限缩小；缩放过时带回原始宽高供坐标换算。
    /// </summary>
    internal static (byte[] Bytes, string MimeType, int Width, int Height, int? OriginalWidth, int? OriginalHeight) Normalize(
        byte[] sourceBytes, string sourceMime)
    {
        TryInspect(sourceBytes, sourceMime, out var originalWidth, out var originalHeight, out _, out var decoded);
        var (wireBytes, wireMime) = PrepareModelImage("read_file", sourceBytes, sourceMime, decoded, ImageDecoder.MaxInputBytes);
        TryInspect(wireBytes, wireMime, out var width, out var height, out _, out _);
        var resized = originalWidth > 0 && originalHeight > 0 && width > 0 && height > 0 &&
                      (originalWidth != width || originalHeight != height);
        return (wireBytes, wireMime, width > 0 ? width : originalWidth, height > 0 ? height : originalHeight,
            resized ? originalWidth : null, resized ? originalHeight : null);
    }

    internal const int MaxModelImageDimension = 2048;
    internal const int MaxModelImageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// 规范化发送给视觉模型的图片字节：非原生格式转为 PNG；超过尺寸或体积上限时等比缩放并压缩，
    /// 对已经满足约束的原生小图原样透传字节（保持哈希和无损测试契约）。
    /// </summary>
    internal static (byte[] Bytes, string MimeType) PrepareModelImage(string path, byte[] sourceBytes,
        string sourceMime, DecodedImage? decoded, int maxBytes)
    {
        var wireBytes = sourceBytes;
        var wireMime = sourceMime;
        if (!ImageFormats.IsNativeModelMime(wireMime))
        {
            decoded ??= ImageDecoder.TryDecode(wireBytes, wireMime)
                ?? throw new InvalidDataException($"{path} 无法解码为模型图片。");
            wireBytes = ImageDecoder.EncodePng(decoded)
                ?? throw new InvalidDataException($"{path} 无法转换为 PNG 图片。");
            wireMime = "image/png";
        }
        var needsDownscale = wireBytes.Length > MaxModelImageBytes ||
            (TryInspect(wireBytes, wireMime, out var w, out var h, out _, out _) &&
             (w > MaxModelImageDimension || h > MaxModelImageDimension));
        if (needsDownscale)
        {
            if (TryDownscale(wireBytes, wireMime, MaxModelImageDimension, Math.Min(maxBytes, MaxModelImageBytes),
                    out var scaledBytes, out var scaledMime))
            {
                wireBytes = scaledBytes;
                wireMime = scaledMime;
            }
        }
        if (wireBytes.Length > maxBytes)
            throw new IOException($"每条消息的附件总量最多 {maxBytes / 1024 / 1024} MiB。");
        return (wireBytes, wireMime);
    }

    private static bool TryDownscale(byte[] bytes, string mimeType, int maxDimension, int targetMaxBytes,
        out byte[] resultBytes, out string resultMime)
    {
        resultBytes = bytes;
        resultMime = mimeType;
        try
        {
            using var bitmap = SKBitmap.Decode(bytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return false;
            var scale = Math.Min(1f, Math.Min((float)maxDimension / bitmap.Width, (float)maxDimension / bitmap.Height));
            var targetW = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            var targetH = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
            SKBitmap? ownedResized = null;
            if (targetW != bitmap.Width || targetH != bitmap.Height)
            {
                ownedResized = new SKBitmap(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul));
                using var canvas = new SKCanvas(ownedResized);
                using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
                canvas.DrawBitmap(bitmap, new SKRect(0, 0, targetW, targetH), paint);
                canvas.Flush();
            }
            using var guard = ownedResized;
            var resized = ownedResized ?? bitmap;
            using var image = SKImage.FromBitmap(resized);
            if (mimeType == "image/png")
            {
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                if (png is not null && png.Size <= targetMaxBytes)
                {
                    resultBytes = png.ToArray();
                    resultMime = "image/png";
                    return true;
                }
            }
            foreach (var quality in new[] { 85, 75, 60 })
            {
                using var jpg = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (jpg is null) continue;
                if (jpg.Size <= targetMaxBytes || quality == 60)
                {
                    resultBytes = jpg.ToArray();
                    resultMime = "image/jpeg";
                    return resultBytes.Length <= targetMaxBytes;
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public static bool Matches(ReadOnlySpan<byte> data, string mimeType) => mimeType switch
    {
        "image/png" => IsPng(data),
        "image/jpeg" => IsJpeg(data),
        _ => HasSignature(data, mimeType) && ImageDecoder.TryDecode(data, mimeType) is not null
    };

    public static bool TryInspect(ReadOnlySpan<byte> data, string mimeType, out int width, out int height,
        out string formatLabel, out DecodedImage? decoded)
    {
        width = height = 0;
        formatLabel = "";
        decoded = null;
        if (mimeType is "image/png" or "image/jpeg")
        {
            if (!Matches(data, mimeType)) return false;
            if (TrySkiaDimensions(data, out width, out height))
            {
                formatLabel = mimeType == "image/png" ? "PNG" : "JPEG";
                return true;
            }
            return false;
        }
        if (!HasSignature(data, mimeType)) return false;
        decoded = ImageDecoder.TryDecode(data, mimeType);
        if (decoded is null) return false;
        width = decoded.Width;
        height = decoded.Height;
        formatLabel = decoded.FormatLabel;
        return true;
    }

    private static bool TrySkiaDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        try
        {
            using var skData = SKData.CreateCopy(data);
            using var codec = SKCodec.Create(skData);
            if (codec is null || !ImageDecoder.IsSafeDimensions(codec.Info.Width, codec.Info.Height)) return false;
            var swap = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            width = swap ? codec.Info.Height : codec.Info.Width;
            height = swap ? codec.Info.Width : codec.Info.Height;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool HasSignature(ReadOnlySpan<byte> data, string mimeType) => mimeType switch
    {
        "image/webp" => data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8),
        "image/gif" => data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)),
        "image/bmp" => (data.Length >= 18 && data[0] == (byte)'B' && data[1] == (byte)'M') || ImageDecoder.LooksLikeDib(data),
        "image/tiff" => ImageFormats.IsTiffHeader(data),
        "image/x-icon" => data.Length >= 22 && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0,
        "image/x-win-bitmap" => ImageDecoder.IsCur(data),
        "image/svg+xml" => ImageDecoder.LooksLikeSvg(data) || (data.Length >= 10 && data[0] == 0x1f && data[1] == 0x8b),
        "image/x-tga" => ImageDecoder.LooksLikeTga(data),
        "image/qoi" => ImageDecoder.IsQoi(data),
        "image/x-portable-pixmap" => ImageDecoder.IsNetpbm(data) && data[1] is (byte)'3' or (byte)'6',
        "image/x-portable-graymap" => ImageDecoder.IsNetpbm(data) && data[1] is (byte)'2' or (byte)'5',
        "image/x-portable-bitmap" => ImageDecoder.IsNetpbm(data) && data[1] is (byte)'1' or (byte)'4',
        "image/x-portable-anymap" => ImageDecoder.IsNetpbm(data),
        "image/x-portable-arbitrarymap" => ImageDecoder.IsNetpbm(data) && data[1] == (byte)'7',
        "image/x-farbfeld" => ImageDecoder.IsFarbfeld(data),
        "image/vnd.radiance" => ImageDecoder.IsHdr(data),
        "image/vnd.wap.wbmp" => data.Length >= 4 && data[0] == 0 && data[1] == 0,
        "image/heic" or "image/heif" => ImageFormats.HasIsoBrand(data, "heic", "heix", "hevc", "hevx", "mif1", "msf1", "heim", "heis"),
        "image/avif" => ImageFormats.HasIsoBrand(data, "avif", "avis", "mif1", "msf1"),
        "image/jxl" => (data.Length >= 2 && data[0] == 0xff && data[1] == 0x0a) ||
            (data.Length >= 12 && data[..12].SequenceEqual(ImageDecoder.JxlContainerSignature)),
        "image/vnd.ms-photo" => data.Length >= 4 && data[0] == 0x49 && data[1] == 0x49 && data[2] == 0xbc,
        "image/vnd.ms-dds" => data.Length >= 128 && data[..4].SequenceEqual("DDS "u8),
        "image/x-adobe-dng" => ImageFormats.IsTiffHeader(data),
        "image/x-raw" => data.Length >= 16,
        _ => false
    };

    private static bool IsPng(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!data.StartsWith(signature) || data.Length < 33 ||
            BinaryPrimitives.ReadInt32BigEndian(data[8..]) != 13 || !data[12..16].SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(data[16..]) <= 0 || BinaryPrimitives.ReadInt32BigEndian(data[20..]) <= 0)
            return false;

        var hasImageData = false;
        var chunks = data[33..];
        while (chunks.Length >= 12)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(chunks);
            if (length < 0 || length > chunks.Length - 12) return false;
            var type = chunks[4..8];
            if (type.SequenceEqual("IEND"u8)) return hasImageData && length == 0 && chunks.Length == 12;
            if (type.SequenceEqual("IHDR"u8)) return false;
            if (type.SequenceEqual("IDAT"u8) && length != 0) hasImageData = true;
            chunks = chunks[(length + 12)..];
        }
        return false;
    }

    private static bool IsJpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xff || data[1] != 0xd8) return false;
        var hasFrame = false;
        var hasScan = false;
        var offset = 2;
        while (offset < data.Length && data[offset++] == 0xff)
        {
            while (offset < data.Length && data[offset] == 0xff) offset++;
            if (offset == data.Length) return false;
            var marker = data[offset++];
            if (marker == 0xd9) return hasScan && offset == data.Length;
            if (marker is 0 or 0xd8 or >= 0xd0 and <= 0xd7 || data.Length - offset < 2) return false;
            if (marker == 0x01) continue;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            if (length < 2 || length > data.Length - offset) return false;
            var segment = data.Slice(offset, length);
            offset += length;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (length < 8 || segment[7] == 0 || length != 8 + 3 * segment[7] ||
                    BinaryPrimitives.ReadUInt16BigEndian(segment[3..]) == 0 ||
                    BinaryPrimitives.ReadUInt16BigEndian(segment[5..]) == 0) return false;
                hasFrame = true;
            }
            if (marker != 0xda) continue;
            if (!hasFrame || length < 6 || segment[2] == 0 || length != 6 + 2 * segment[2]) return false;
            var scanStart = offset;
            // In compressed scan data FF 00 is a literal FF, and restart markers do not end the scan.
            while (offset < data.Length)
            {
                var next = data[offset..].IndexOf((byte)0xff);
                if (next < 0) return false;
                offset += next;
                while (offset + 1 < data.Length && data[offset + 1] == 0xff) offset++;
                if (offset + 1 >= data.Length || data[offset + 1] is not (0 or >= 0xd0 and <= 0xd7)) break;
                offset += 2;
            }
            if (offset == scanStart) return false;
            hasScan = true;
        }
        return false;
    }
}
