using System.Buffers.Binary;
using System.Text;

namespace Fufucode.Core.Reading;

/// <summary>
/// 图片格式识别的唯一事实源（纯托管、无解码依赖）：扩展名表、文件头嗅探、原生模型格式判定与文件头尺寸解析。
/// 解码、转码与缩放需要原生库，由宿主注入（见 <c>ProductionToolDispatcher.ImageNormalizer</c>）。
/// </summary>
public static class ImageFormats
{
    /// <summary>按扩展名推断图片 MIME；不是图片扩展名返回 null。</summary>
    public static string? MimeForPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" or ".apng" => "image/png",
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" or ".dib" => "image/bmp",
        ".tif" or ".tiff" => "image/tiff",
        ".ico" => "image/x-icon",
        ".cur" => "image/x-win-bitmap",
        ".svg" or ".svgz" => "image/svg+xml",
        ".tga" => "image/x-tga",
        ".qoi" => "image/qoi",
        ".ppm" => "image/x-portable-pixmap",
        ".pgm" => "image/x-portable-graymap",
        ".pbm" => "image/x-portable-bitmap",
        ".pnm" => "image/x-portable-anymap",
        ".pam" => "image/x-portable-arbitrarymap",
        ".ff" => "image/x-farbfeld",
        ".hdr" => "image/vnd.radiance",
        ".wbmp" => "image/vnd.wap.wbmp",
        ".heic" => "image/heic",
        ".heif" or ".hif" => "image/heif",
        ".avif" => "image/avif",
        ".jxl" => "image/jxl",
        ".jxr" or ".wdp" or ".hdp" => "image/vnd.ms-photo",
        ".dds" => "image/vnd.ms-dds",
        ".dng" => "image/x-adobe-dng",
        ".cr2" or ".cr3" or ".nef" or ".arw" or ".orf" or ".rw2" or ".raf" or ".pef" or ".srw" => "image/x-raw",
        _ => null
    };

    /// <summary>模型 API 普遍直接接受的四种格式；其余必须先由宿主转码。</summary>
    public static bool IsNativeModelMime(string mimeType) => mimeType is
        "image/png" or "image/jpeg" or "image/webp" or "image/gif";

    /// <summary>
    /// 只凭文件头识别图片（无扩展名文件、剪贴板缓冲）。有图片扩展名的文件仍须核对文件头，
    /// 拒绝改名伪装（如文本改成 <c>.jpg</c>）。
    /// </summary>
    public static string? Sniff(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> pngSig = [137, 80, 78, 71, 13, 10, 26, 10];
        if (data.Length >= 8 && data[..8].SequenceEqual(pngSig))
            return "image/png";
        if (data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff)
            return "image/jpeg";
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";
        if (data.Length >= 18 && data[0] == (byte)'B' && data[1] == (byte)'M')
            return "image/bmp";
        if (IsTiffHeader(data))
            return "image/tiff";
        if (data.Length >= 22 && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0)
            return "image/x-icon";
        if (HasIsoBrand(data, "avif", "avis"))
            return "image/avif";
        if (HasIsoBrand(data, "heic", "heix", "hevc", "hevx"))
            return "image/heic";
        return null;
    }

    public static bool IsTiffHeader(ReadOnlySpan<byte> data) => data.Length >= 8 && (
        (data[0] == 0x49 && data[1] == 0x49 && data[2] == 0x2a && data[3] == 0x00) ||
        (data[0] == 0x4d && data[1] == 0x4d && data[2] == 0x00 && data[3] == 0x2a) ||
        (data[0] == 0x49 && data[1] == 0x49 && data[2] == 0x2b && data[3] == 0x00) ||
        (data[0] == 0x4d && data[1] == 0x4d && data[2] == 0x00 && data[3] == 0x2b));

    public static bool HasIsoBrand(ReadOnlySpan<byte> data, params string[] brands)
    {
        if (data.Length < 16 || !data[4..8].SequenceEqual("ftyp"u8)) return false;
        var boxSize = (int)Math.Min(data.Length, BinaryPrimitives.ReadUInt32BigEndian(data));
        if (boxSize < 12) return false;
        var major = Encoding.ASCII.GetString(data[8..12]);
        if (brands.Contains(major, StringComparer.OrdinalIgnoreCase)) return true;
        for (var pos = 16; pos + 4 <= boxSize; pos += 4)
        {
            var compat = Encoding.ASCII.GetString(data.Slice(pos, 4));
            if (brands.Contains(compat, StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>从文件头解析原生四格式的宽高（不解码像素）。</summary>
    public static bool TryReadDimensions(ReadOnlySpan<byte> data, string mimeType, out int width, out int height)
    {
        width = height = 0;
        return mimeType switch
        {
            "image/png" => TryReadPng(data, out width, out height),
            "image/jpeg" => TryReadJpeg(data, out width, out height),
            "image/gif" => TryReadGif(data, out width, out height),
            "image/webp" => TryReadWebp(data, out width, out height),
            _ => false
        };
    }

    private static bool TryReadPng(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 24 || !data[12..16].SequenceEqual("IHDR"u8)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(data[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(data[20..24]);
        return width > 0 && height > 0;
    }

    private static bool TryReadGif(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 10) return false;
        width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]);
        return width > 0 && height > 0;
    }

    private static bool TryReadJpeg(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;
        var pos = 2;
        while (pos + 1 < data.Length)
        {
            // 段之间只允许 0xFF 填充；遇到其它字节说明结构已损坏，不再向后猜。
            if (data[pos] != 0xFF) return false;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) return false;
            var marker = data[pos++];
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue; // 无长度的独立标记
            if (marker is 0xD8 or 0xD9 or 0xDA) return false;        // 在帧头之前遇到 SOI/EOI/SOS
            if (pos + 2 > data.Length) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[pos..(pos + 2)]);
            if (length < 2 || pos + length > data.Length) return false;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 7) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 3)..(pos + 5)]);
                width = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 5)..(pos + 7)]);
                return width > 0 && height > 0;
            }
            pos += length;
        }
        return false;
    }

    private static bool TryReadWebp(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 20) return false;
        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8X"u8) && data.Length >= 30)
        {
            width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return true;
        }
        if (chunk.SequenceEqual("VP8 "u8) && data.Length >= 30 &&
            data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data[26..28]) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data[28..30]) & 0x3FFF;
            return width > 0 && height > 0;
        }
        if (chunk.SequenceEqual("VP8L"u8) && data.Length >= 25 && data[20] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..25]);
            width = (int)(bits & 0x3FFF) + 1;
            height = (int)((bits >> 14) & 0x3FFF) + 1;
            return true;
        }
        return false;
    }
}
