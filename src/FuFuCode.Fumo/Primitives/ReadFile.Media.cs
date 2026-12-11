using System.Globalization;
using System.Security.Cryptography;
using FuFuCode.Core.Reading;

namespace FuFuCode.Core.Backend;

/// <summary>
/// <c>read_file</c> 的非文本分支：图片（作为多模态图片块返回）、文档与归档（抽取文本）、目录（树）、
/// 二进制（元信息卡）。与输入框附件共用 <see cref="ImageFormats"/> / <see cref="DocumentExtractors"/>，
/// 用户 @ 附加与模型自己读取同一文件得到同一种内容。能否把图片发给模型由发送层按模型判断，不在这里拒绝。
/// </summary>
public sealed partial class ProductionToolDispatcher
{
    public const int MaxReadImageBytes = 20 * 1024 * 1024;
    internal const int MaxReadImageDimension = 16_384;
    internal const long MaxReadImagePixels = 64_000_000;
    private const int MaxReadDocumentBytes = 64 * 1024 * 1024;

    /// <summary>
    /// 宿主图片规范化器（FUI / App 注入 SkiaSharp）：非原生格式转码、超限缩放。
    /// 返回规范化后的字节、MIME、目标宽高与原始宽高；未注入时只接受 PNG/JPEG/WebP/GIF 原图。
    /// </summary>
    public Func<byte[], string, (byte[] Bytes, string MimeType, int Width, int Height, int? OriginalWidth, int? OriginalHeight)>? ImageNormalizer { get; set; }

    private enum ReadKind { Text, Image, Document, Binary }

    private static async Task<byte[]> ReadHeadAsync(string path, CancellationToken ct)
    {
        var buffer = new byte[8192];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, useAsync: true);
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return read == buffer.Length ? buffer : buffer[..read];
    }

    /// <summary>
    /// 图片以扩展名为准（文件头只用于识别无扩展名文件与拒绝伪装）；SVG 是 XML 源码，按文本读。
    /// BMP/ICO 的文件头太弱，只认扩展名，避免把以 "BM" 开头的文本当成图片。
    /// </summary>
    private static ReadKind ClassifyRead(string path, ReadOnlySpan<byte> head)
    {
        var declared = ImageFormats.MimeForPath(path);
        if (declared is not null && declared != "image/svg+xml") return ReadKind.Image;
        if (declared is null && ImageFormats.Sniff(head) is { } sniffed && sniffed is not ("image/bmp" or "image/x-icon"))
            return ReadKind.Image;
        if (DocumentExtractors.IsExtractableDocument(path, head)) return ReadKind.Document;
        return LooksBinary(head) ? ReadKind.Binary : ReadKind.Text;
    }

    /// <summary>前缀含 NUL 即二进制；UTF-16/UTF-8 BOM 文本除外。</summary>
    private static bool LooksBinary(ReadOnlySpan<byte> head)
    {
        if (head.Length == 0) return false;
        if (head.Length >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF))) return false;
        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return false;
        return head.Contains((byte)0);
    }

    private string DisplayPath(string target) => IsWithinWorkspace(target) ? Relative(target) : target;

    private async Task<PureToolResult> ReadImageAsync(PureToolCall call, string target, string rawPath, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            var (readBytes, tooLarge) = await ReadFileBytesBoundedAsync(target, MaxReadImageBytes, ct).ConfigureAwait(false);
            if (tooLarge || readBytes is null)
                return new(call.Id, false, $"图片 '{rawPath}' 超过 {MaxReadImageBytes / 1024 / 1024} MiB，请先缩小。");
            if (readBytes.Length == 0) return new(call.Id, false, $"图片文件为空：'{rawPath}'。");
            bytes = readBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(call.Id, false, $"无法读取图片 '{rawPath}'：{ex.Message}");
        }

        var declared = ImageFormats.MimeForPath(target);
        var sniffed = ImageFormats.Sniff(bytes);
        if (declared is not null && ImageFormats.IsNativeModelMime(declared) && sniffed != declared)
            return new(call.Id, false, sniffed is null
                ? $"'{rawPath}' 扩展名是 {declared}，但文件头不是图片（可能已损坏或被改名）。"
                : $"'{rawPath}' 扩展名是 {declared}，实际文件头是 {sniffed}；已拒绝，避免格式误判。");
        var mime = sniffed ?? declared!;

        var wireBytes = bytes;
        var wireMime = mime;
        int width = 0, height = 0;
        int? originalWidth = null, originalHeight = null;
        if (ImageFormats.IsNativeModelMime(mime))
        {
            if (!ImageFormats.TryReadDimensions(bytes, mime, out width, out height))
                return new(call.Id, false, $"无法解析图片 '{rawPath}' 的宽高（文件可能已损坏）。");
            if (width > MaxReadImageDimension || height > MaxReadImageDimension)
                return new(call.Id, false, $"图片 '{rawPath}' 为 {width}x{height} px，超过单边上限 {MaxReadImageDimension} px。");
            if ((long)width * height > MaxReadImagePixels)
                return new(call.Id, false, $"图片 '{rawPath}' 总像素 {(long)width * height} 超过上限 {MaxReadImagePixels}。");
        }
        else if (ImageNormalizer is null)
        {
            return new(call.Id, false,
                $"'{rawPath}' 是 {mime} 图片，当前宿主没有图片转码器，只能读取 PNG/JPEG/WebP/GIF。");
        }

        if (ImageNormalizer is { } normalize)
        {
            try
            {
                var normalized = normalize(bytes, mime);
                if (normalized.Bytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(normalized.MimeType))
                {
                    if (normalized.Bytes.Length > MaxReadImageBytes)
                        return new(call.Id, false, $"规范化后的图片 '{rawPath}' 仍超过 {MaxReadImageBytes / 1024 / 1024} MiB。");
                    wireBytes = normalized.Bytes;
                    wireMime = normalized.MimeType;
                    // 宽高以规范化结果的文件头为准；宿主报告的数值只作兜底。
                    if (!ImageFormats.TryReadDimensions(wireBytes, wireMime, out width, out height))
                        (width, height) = (normalized.Width, normalized.Height);
                    originalWidth = normalized.OriginalWidth;
                    originalHeight = normalized.OriginalHeight;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(call.Id, false, $"图片 '{rawPath}' 转码或缩放失败：{ex.Message}");
            }
        }
        if (!ImageFormats.IsNativeModelMime(wireMime))
            return new(call.Id, false, $"图片 '{rawPath}' 转码后仍是 {wireMime}，模型无法读取。");

        var attachmentId = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(wireBytes));
        var note = $"[图片 {DisplayPath(target)} · {wireMime} · {width}x{height} px · {DocumentExtractors.FormatBytes(wireBytes.Length)} · {attachmentId}]";
        if (originalWidth is > 0 && originalHeight is > 0 && width > 0 && height > 0 &&
            (originalWidth.Value != width || originalHeight.Value != height))
        {
            var rx = ((double)originalWidth.Value / width).ToString("0.###", CultureInfo.InvariantCulture);
            var ry = ((double)originalHeight.Value / height).ToString("0.###", CultureInfo.InvariantCulture);
            note += rx == ry
                ? $"\n[已从 {originalWidth}x{originalHeight} 缩放；在原图中定位时坐标乘以 {rx}]"
                : $"\n[已从 {originalWidth}x{originalHeight} 缩放；在原图中定位时 x 乘以 {rx}、y 乘以 {ry}]";
        }
        var attachment = new PureImageAttachment(Convert.ToBase64String(wireBytes), wireMime) { AttachmentId = attachmentId };
        return new(call.Id, true, note) { Images = [attachment] };
    }

    private async Task<PureToolResult> ReadDocumentAsync(PureToolCall call, string target, string rawPath, string? pages,
        CancellationToken ct)
    {
        var (bytes, tooLarge) = await ReadFileBytesBoundedAsync(target, MaxReadDocumentBytes, ct).ConfigureAwait(false);
        if (tooLarge || bytes is null)
            return new(call.Id, false, $"'{rawPath}' 超过 {MaxReadDocumentBytes / 1024 / 1024} MiB，无法抽取；请用 run_command 处理。");
        var extracted = DocumentExtractors.ExtractFile(DisplayPath(target), bytes, bytes.Length, pageSelector: pages);
        return new(call.Id, true, FormatExtracted(extracted));
    }

    private async Task<PureToolResult> ReadBinaryAsync(PureToolCall call, string target, string rawPath, CancellationToken ct)
    {
        var length = new FileInfo(target).Length;
        if (length > MaxReadDocumentBytes)
        {
            var head = await ReadHeadAsync(target, ct).ConfigureAwait(false);
            var (label, mime) = DocumentExtractors.IdentifyBinarySignature(head, Path.GetExtension(target).ToLowerInvariant());
            return new(call.Id, true,
                $"[二进制文件元信息：{DisplayPath(target)}]\n格式：{label} ({mime})\n大小：{DocumentExtractors.FormatBytes(length)} ({length} bytes)");
        }
        var (bytes, _) = await ReadFileBytesBoundedAsync(target, MaxReadDocumentBytes, ct).ConfigureAwait(false);
        if (bytes is null) return new(call.Id, false, $"无法读取 '{rawPath}'。");
        return new(call.Id, true, DocumentExtractors.ExtractFile(DisplayPath(target), bytes, bytes.Length).Text);
    }

    private PureToolResult ReadDirectory(PureToolCall call, string target, CancellationToken ct)
    {
        var extracted = DocumentExtractors.ExtractDirectory(DisplayPath(target), target, SecurityReadable, ct);
        return new(call.Id, true, FormatExtracted(extracted));
    }

    private static string FormatExtracted(ExtractedDocumentResult extracted) =>
        $"[{extracted.FormatLabel} · {extracted.SummaryBadge}{(extracted.IsTruncated ? " · 已截断" : "")}]\n{extracted.Text}";
}
