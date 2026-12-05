using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

/// <summary>
/// Model-facing <c>read_image</c> primitive modeled on DeepSeek Harness (<c>read-image.ts</c>) and Pi (<c>read.js</c>).
/// Performs strict route capability gating, magic-byte sniffing (supports extensionless image files while rejecting
/// mismatched/spoofed files), pure-managed header dimension inspection, optional host normalization/downscaling with
/// coordinate multiplier advice, and content-addressed <c>sha256:...</c> attachment references.
/// </summary>
public sealed partial class ProductionToolDispatcher
{
    internal const int MaxReadImageBytes = 10 * 1024 * 1024;
    internal const int MaxReadImageDimension = 16_384;
    internal const long MaxReadImagePixels = 64_000_000;

    /// <summary>
    /// 可选视觉能力门禁：返回 <c>false</c> 时拒绝读取图片并返回明确提示（避免把图片发给纯文本模型）；
    /// 返回 <c>true</c> 或 <c>null</c>（未知/未接入探测）时放行。
    /// </summary>
    public Func<bool?>? ImageInputCapabilityProvider { get; set; }

    /// <summary>
    /// 可选宿主图片规范化器（如 FUI 注入 SkiaSharp 缩放/转码）。返回规范化后的字节、MIME、目标宽高及原始宽高。
    /// </summary>
    public Func<byte[], string, (byte[] Bytes, string MimeType, int Width, int Height, int? OriginalWidth, int? OriginalHeight)>? ImageNormalizer { get; set; }

    private static readonly Primitive ReadImage = new(new(new("read_image",
            "读取本地图片文件（PNG/JPEG/WebP/GIF，支持无扩展名魔数识别）并以多模态图片块返回供模型直接查看。仅当当前模型支持图片输入时可用。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "相对或绝对图片文件路径" }
                },
                "required": ["path"]
            }
            """), ToolEffect.Read, PathArgument: "path") { MaxResultChars = 8 * 1024 },
        static (d, c, t) => d.ExecuteReadImageAsync(c, t));

    private async Task<PureToolResult> ExecuteReadImageAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) ||
            pathElem.ValueKind != JsonValueKind.String ||
            pathElem.GetString() is not { Length: > 0 } rawPath ||
            string.IsNullOrWhiteSpace(rawPath))
        {
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");
        }

        if (ImageInputCapabilityProvider?.Invoke() == false)
        {
            return new PureToolResult(call.Id, false,
                $"无法以图片读取 '{rawPath}'（MODEL_DOES_NOT_SUPPORT_IMAGES）：当前模型未声明图片输入能力，请切换到支持视觉输入的模型后再调用 read_image。");
        }

        var target = ResolveReadablePath(rawPath.Trim(), _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (Directory.Exists(target))
            return new PureToolResult(call.Id, false, $"'{rawPath}' 是目录，不是图片文件。");
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"图片文件不存在：'{rawPath}'。");

        byte[] bytes;
        try
        {
            // 共享读写/删除且有界读取：避免截图工具占用失败，也消除 FileInfo.Length 与读取之间的 TOCTOU 竞态。
            var (readBytes, tooLarge) = await ReadFileBytesBoundedAsync(target, MaxReadImageBytes, ct).ConfigureAwait(false);
            if (tooLarge || readBytes is null)
                return new PureToolResult(call.Id, false,
                    $"图片 '{rawPath}' 大小超过 read_image 上限（{MaxReadImageBytes / 1024 / 1024} MiB）；请先缩小后再读取。");
            if (readBytes.Length == 0)
                return new PureToolResult(call.Id, false, $"图片文件为空：'{rawPath}'。");
            bytes = readBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PureToolResult(call.Id, false, $"无法读取图片 '{rawPath}'：{ex.Message}");
        }
        var declaredMime = DeclaredImageMimeForExtension(Path.GetExtension(target));
        var sniffedMime = SniffNativeImageMediaType(bytes);
        if (sniffedMime is null)
        {
            return new PureToolResult(call.Id, false,
                declaredMime is not null
                    ? $"'{rawPath}' 的文件头与支持的原生图片格式（PNG/JPEG/WebP/GIF）不符，无法作为图片读取。"
                    : $"'{rawPath}' 不是受支持的原生图片格式（PNG/JPEG/WebP/GIF）。若为 BMP/SVG/TIFF/HEIC 等格式，请提示用户在输入框中粘贴或 @ 附加以自动转码。");
        }

        if (declaredMime is not null && !string.Equals(declaredMime, sniffedMime, StringComparison.Ordinal))
        {
            return new PureToolResult(call.Id, false,
                $"'{rawPath}' 扩展名声明为 {declaredMime}，但实际文件头为 {sniffedMime}；已拒绝读取以防格式误判。");
        }

        if (!TryReadImageDimensions(bytes, sniffedMime, out var width, out var height) || width <= 0 || height <= 0)
            return new PureToolResult(call.Id, false, $"无法解析图片 '{rawPath}' 的有效宽高尺寸（文件可能已损坏）。");

        if (width > MaxReadImageDimension || height > MaxReadImageDimension)
            return new PureToolResult(call.Id, false,
                $"图片 '{rawPath}' 尺寸为 {width}x{height} px，超过单边上限 {MaxReadImageDimension} px；请先缩放后再读取。");

        if ((long)width * height > MaxReadImagePixels)
            return new PureToolResult(call.Id, false,
                $"图片 '{rawPath}' 总像素数（{(long)width * height}）超过上限 {MaxReadImagePixels}；请先缩放后再读取。");

        var wireBytes = bytes;
        var wireMime = sniffedMime;
        int? origW = null;
        int? origH = null;

        if (ImageNormalizer is { } normalize)
        {
            try
            {
                var normalized = normalize(bytes, sniffedMime);
                if (normalized.Bytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(normalized.MimeType))
                {
                    if (normalized.Bytes.Length > MaxReadImageBytes)
                        return new PureToolResult(call.Id, false,
                            $"规范化后的图片 '{rawPath}' 大小为 {normalized.Bytes.Length} 字节，超过上限（{MaxReadImageBytes / 1024 / 1024} MiB）。");
                    wireBytes = normalized.Bytes;
                    wireMime = normalized.MimeType;
                    width = normalized.Width > 0 ? normalized.Width : width;
                    height = normalized.Height > 0 ? normalized.Height : height;
                    origW = normalized.OriginalWidth;
                    origH = normalized.OriginalHeight;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new PureToolResult(call.Id, false, $"规范化图片 '{rawPath}' 失败：{ex.Message}");
            }
        }

        var shaHex = Convert.ToHexString(SHA256.HashData(wireBytes)).ToLowerInvariant();
        var attachmentId = $"sha256:{shaHex}";
        var base64 = Convert.ToBase64String(wireBytes);
        var displayPath = IsWithinWorkspace(target) ? Relative(target) : target;

        var scaledNote = "";
        if (origW is > 0 && origH is > 0 && (origW.Value != width || origH.Value != height))
        {
            var rx = ((double)origW.Value / width).ToString("0.00", CultureInfo.InvariantCulture);
            var ry = ((double)origH.Value / height).ToString("0.00", CultureInfo.InvariantCulture);
            var advice = rx == ry
                ? $"multiply coordinates by {rx}"
                : $"multiply x coordinates by {rx} and y coordinates by {ry}";
            scaledNote = $" (downscaled from {origW.Value}x{origH.Value} px; {advice} to locate features in the original file)";
        }

        var envelope =
            $"<path>{displayPath}</path>\n" +
            "<type>image</type>\n" +
            "<content>\n" +
            $"{wireMime} image, {width}x{height} px, {wireBytes.Length} bytes, id={attachmentId}{scaledNote}\n" +
            "</content>";

        var attachment = new PureImageAttachment(base64, wireMime) { AttachmentId = attachmentId };
        return new PureToolResult(call.Id, true, envelope) { Images = [attachment] };
    }

    internal static string? DeclaredImageMimeForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" or ".jpe" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => null
    };

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Identifies PNG/JPEG/GIF/WebP strictly from file magic bytes (no extension required).</summary>
    public static string? SniffNativeImageMediaType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
            return "image/png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }

    internal static bool TryReadImageDimensions(ReadOnlySpan<byte> data, string mimeType, out int width, out int height)
    {
        width = height = 0;
        return mimeType switch
        {
            "image/png" => TryReadPngDimensions(data, out width, out height),
            "image/jpeg" => TryReadJpegDimensions(data, out width, out height),
            "image/gif" => TryReadGifDimensions(data, out width, out height),
            "image/webp" => TryReadWebpDimensions(data, out width, out height),
            _ => false
        };
    }

    private static bool TryReadPngDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 24 || !data[12..16].SequenceEqual("IHDR"u8)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(data[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(data[20..24]);
        return width > 0 && height > 0;
    }

    private static bool TryReadGifDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 10) return false;
        width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]);
        return width > 0 && height > 0;
    }

    private static bool TryReadJpegDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;
        var pos = 2;
        while (pos + 1 < data.Length)
        {
            while (pos < data.Length && data[pos] != 0xFF) pos++;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;
            var marker = data[pos++];
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) continue;
            if (marker is 0xD9 or 0xDA) break;
            if (pos + 2 > data.Length) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[pos..(pos + 2)]);
            if (length < 2 || pos + length > data.Length) break;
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

    private static bool TryReadWebpDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 20) return false;
        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8X"u8) && data.Length >= 30)
        {
            width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return width > 0 && height > 0;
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
            return width > 0 && height > 0;
        }
        return false;
    }
}
