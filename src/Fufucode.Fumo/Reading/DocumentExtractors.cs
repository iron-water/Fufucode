using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Fufucode.Core.Reading;

public enum FileAttachmentKind
{
    Text,
    Image,
    Document,
    Directory,
    Archive,
    Binary
}

public sealed record ExtractedDocumentResult(
    FileAttachmentKind Kind,
    string Text,
    string FormatLabel,
    string SummaryBadge,
    string? DetectedMime = null,
    bool IsTruncated = false,
    int? TotalLines = null);

/// <summary>
/// Zero-dependency, bounded-memory content extractors for non-image attachments:
/// large UTF-8/UTF-16 text with line slicing, CSV/TSV previews, Office OpenXML
/// (<c>.docx</c>/<c>.xlsx</c>/<c>.pptx</c>), Jupyter Notebooks (<c>.ipynb</c>),
/// PDF text + page slicing, archives (<c>.zip</c>/<c>.tar</c>/<c>.tgz</c>/<c>.epub</c>/etc.),
/// directory trees, and magic-byte metadata cards for true binary files.
/// </summary>
public static partial class DocumentExtractors
{
    public const int MaxExtractedChars = 56_000;
    /// <summary>不超过该字节数、无选区的 UTF-8 文本原样返回（保留 CRLF 与原始字节）。</summary>
    public const int VerbatimTextBytes = 64 * 1024;
    private const long MaxZipEntryReadBytes = 4 * 1024 * 1024;
    private const int MaxZipEntriesListed = 200;
    private const int MaxDirectoryDepth = 4;
    private const int MaxDirectoryEntries = 240;
    private const int MaxSpreadsheetRowsPerSheet = 80;
    private const int MaxSpreadsheetColsPerRow = 24;
    private const int MaxSpreadsheetSheets = 12;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> HiddenDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".svn", ".hg", "bin", "obj", "node_modules", ".venv", "__pycache__", ".vs", ".idea", "dist", "target" };

    [GeneratedRegex(@"/Type\s*/Page(?![sA-Za-z])")]
    private static partial Regex PdfPageObjectRegex();

    [GeneratedRegex(@"/Title\s*\(([^)]{1,240})\)")]
    private static partial Regex PdfTitleRegex();

    [GeneratedRegex(@"/Author\s*\(([^)]{1,160})\)")]
    private static partial Regex PdfAuthorRegex();

    [GeneratedRegex(@"<([0-9A-Fa-f]{2,8})>\s*<([0-9A-Fa-f]{2,16})>")]
    private static partial Regex CMapBfCharPairRegex();

    [GeneratedRegex(@"<([0-9A-Fa-f]{2,8})>\s*<([0-9A-Fa-f]{2,8})>\s*<([0-9A-Fa-f]{2,16})>")]
    private static partial Regex CMapBfRangeTripleRegex();

    /// <summary>
    /// Extracts structured text or metadata from a non-image file buffer.
    /// Small (&lt;= 64 KiB) plain UTF-8 files without a line selector return their exact verbatim content
    /// so existing text attachment wire contracts remain byte-for-byte intact.
    /// </summary>
    public static ExtractedDocumentResult ExtractFile(
        string displayPath,
        byte[] bytes,
        long actualFileSize,
        string? lineSelector = null,
        string? pageSelector = null)
    {
        var ext = Path.GetExtension(displayPath).ToLowerInvariant();
        var lowerName = Path.GetFileName(displayPath).ToLowerInvariant();

        // 1. Office OpenXML documents (ZIP magic PK\x03\x04)
        if (ext is ".docx" or ".xlsx" or ".pptx" && LooksLikeZip(bytes))
        {
            var office = ext switch
            {
                ".docx" => TryExtractDocx(bytes),
                ".xlsx" => TryExtractXlsx(bytes),
                ".pptx" => TryExtractPptx(bytes),
                _ => null
            };
            if (office is not null) return office;
        }

        // 2. Jupyter Notebook (.ipynb)
        if (ext == ".ipynb" && TryExtractNotebook(bytes) is { } nb)
            return nb;

        // 3. PDF documents
        if ((ext == ".pdf" || LooksLikePdf(bytes)) && TryExtractPdf(displayPath, bytes, actualFileSize, pageSelector) is { } pdf)
            return pdf;

        // 4. Archives (.zip / .nupkg / .jar / .whl / .epub / .tar / .tgz / .tar.gz)
        if (lowerName.EndsWith(".tar.gz", StringComparison.Ordinal) || ext is ".tgz" or ".tar")
        {
            if (TryExtractTar(displayPath, bytes, actualFileSize, gzip: ext == ".tgz" || lowerName.EndsWith(".tar.gz", StringComparison.Ordinal)) is { } tar)
                return tar;
        }
        if ((ext is ".zip" or ".nupkg" or ".jar" or ".whl" or ".epub" or ".apk" or ".vsix" or ".docx" or ".xlsx" or ".pptx") && LooksLikeZip(bytes))
        {
            if (TryExtractZipListing(bytes, ext, actualFileSize) is { } zip)
                return zip;
        }

        // 5. UTF-8 / UTF-16 text (including >64 KiB smart head+tail window & explicit line selectors!)
        if (TryDecodeText(bytes, out var decodedText))
        {
            var normalized = decodedText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var totalLines = CountLines(normalized);

            // Exact verbatim fast path for <= 64 KiB plain UTF-8 without selector (preserves CRLF/exact bytes in tests).
            if (string.IsNullOrWhiteSpace(lineSelector) && actualFileSize <= VerbatimTextBytes && bytes.Length == actualFileSize)
            {
                var badge = ext is ".csv" or ".tsv" ? BuildCsvBadge(normalized, ext == ".tsv" ? '\t' : ',', totalLines) : $"{totalLines} 行";
                return new(FileAttachmentKind.Text, decodedText, FormatLabelForTextExt(ext), badge,
                    DetectedMime: "text/plain", IsTruncated: false, TotalLines: totalLines);
            }

            if (!string.IsNullOrWhiteSpace(lineSelector))
            {
                var sliced = SliceTextBySelector(normalized, lineSelector, totalLines, out var selBadge, out var selTrunc);
                return new(FileAttachmentKind.Text, sliced, FormatLabelForTextExt(ext), selBadge,
                    DetectedMime: "text/plain", IsTruncated: selTrunc, TotalLines: totalLines);
            }

            // Large text file: smart head + tail window within budget (never crash with "超过 64 KiB"!).
            if (ext is ".csv" or ".tsv")
                return ExtractLargeDelimited(normalized, ext == ".tsv" ? '\t' : ',', ext == ".tsv" ? "TSV" : "CSV", totalLines, actualFileSize);

            var windowed = BuildHeadTailWindow(displayPath, normalized, totalLines, actualFileSize);
            return new(FileAttachmentKind.Text, windowed, FormatLabelForTextExt(ext), $"截断 · {totalLines} 行",
                DetectedMime: "text/plain", IsTruncated: true, TotalLines: totalLines);
        }

        // 6. True binary file -> clean metadata card instead of fatal InvalidDataException.
        var (binFormat, binMime) = IdentifyBinarySignature(bytes, ext);
        var shaPrefix = Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 8)).ToLowerInvariant();
        var metaText = new StringBuilder()
            .AppendLine($"[二进制文件元信息：{displayPath}]")
            .AppendLine($"格式：{binFormat} ({binMime})")
            .AppendLine($"大小：{FormatBytes(actualFileSize)} ({actualFileSize} bytes)")
            .AppendLine($"SHA-256 前缀：{shaPrefix}")
            .Append("说明：该文件为非文本二进制格式，已附加结构化元信息；如需深入解析请通过命令行/专用工具处理。")
            .ToString();
        return new(FileAttachmentKind.Binary, metaText, binFormat, "仅元信息", DetectedMime: binMime, IsTruncated: false);
    }

    /// <summary>
    /// 是否该走文档/归档抽取而不是按文本行读：Office、PDF（扩展名或文件头）、Notebook、ZIP 系与 TAR 系归档。
    /// </summary>
    public static bool IsExtractableDocument(string path, ReadOnlySpan<byte> head)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".pdf" or ".ipynb" or ".tar" or ".tgz" || path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return true;
        if (head.Length >= 5 && head[..5].SequenceEqual("%PDF-"u8)) return true;
        var zip = head.Length >= 4 && head[0] == (byte)'P' && head[1] == (byte)'K' && head[2] == 3 && head[3] == 4;
        return zip && ext is ".docx" or ".xlsx" or ".pptx" or ".zip" or ".nupkg" or ".jar" or ".whl" or ".epub" or ".apk" or ".vsix";
    }

    public static ExtractedDocumentResult ExtractDirectory(
        string displayPath,
        string fullDirPath,
        Func<string, bool> isReadable,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        var rootName = displayPath.TrimEnd('/', '\\');
        if (rootName.Length == 0) rootName = Path.GetFileName(fullDirPath);
        sb.Append(rootName).AppendLine("/");

        var fileCount = 0;
        var dirCount = 0;
        var omitted = 0;
        var maxDepthSeen = 0;
        long totalBytes = 0;

        void Walk(string currentDir, string prefix, int depth)
        {
            if (depth > MaxDirectoryDepth)
            {
                omitted++;
                return;
            }
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(currentDir)
                    .EnumerateFileSystemInfos()
                    .OrderByDescending(e => e.Attributes.HasFlag(FileAttributes.Directory))
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sb.Append(prefix).AppendLine("└── [无权读取]");
                return;
            }

            var visible = new List<FileSystemInfo>(entries.Length);
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    var isDir = entry.Attributes.HasFlag(FileAttributes.Directory);
                    if (isDir && HiddenDirectories.Contains(entry.Name)) continue;
                    if (!isReadable(entry.FullName)) continue;
                    visible.Add(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            for (var i = 0; i < visible.Count; i++)
            {
                if (fileCount + dirCount >= MaxDirectoryEntries || sb.Length >= MaxExtractedChars - 256)
                {
                    omitted += visible.Count - i;
                    break;
                }
                var entry = visible[i];
                var isLast = i == visible.Count - 1;
                var branch = isLast ? "└── " : "├── ";
                var childPrefix = prefix + (isLast ? "    " : "│   ");
                var isDir = entry.Attributes.HasFlag(FileAttributes.Directory);
                if (depth > maxDepthSeen) maxDepthSeen = depth;
                if (isDir)
                {
                    dirCount++;
                    sb.Append(prefix).Append(branch).Append(entry.Name).AppendLine("/");
                    Walk(entry.FullName, childPrefix, depth + 1);
                }
                else
                {
                    fileCount++;
                    var size = entry is FileInfo fi ? fi.Length : 0;
                    totalBytes += size;
                    sb.Append(prefix).Append(branch).Append(entry.Name)
                        .Append(" (").Append(FormatBytes(size)).AppendLine(")");
                }
            }
        }

        Walk(fullDirPath, "", 1);
        var truncated = omitted > 0;
        sb.AppendLine();
        sb.Append($"统计：{fileCount} 个文件，{dirCount} 个目录，累计 {FormatBytes(totalBytes)}");
        if (truncated) sb.Append($"（已省略其余 {omitted}+ 项，深度上限 {MaxDirectoryDepth}）");

        var badge = truncated ? $"{fileCount}+ 文件" : $"{fileCount} 文件";
        return new(FileAttachmentKind.Directory, sb.ToString().TrimEnd(), "DIR", badge,
            DetectedMime: "inode/directory", IsTruncated: truncated, TotalLines: CountLines(sb.ToString()));
    }

    private static bool TryDecodeText(byte[] bytes, out string text)
    {
        text = "";
        if (bytes.Length == 0) return true;

        // Check UTF-16 LE / BE BOM before rejecting NUL bytes.
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE && (bytes.Length < 4 || bytes[2] != 0 || bytes[3] != 0))
        {
            try
            {
                text = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true)
                    .GetString(bytes, 2, bytes.Length - 2);
                return !HasDisallowedControlChars(text);
            }
            catch (DecoderFallbackException) { return false; }
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            try
            {
                text = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true)
                    .GetString(bytes, 2, bytes.Length - 2);
                return !HasDisallowedControlChars(text);
            }
            catch (DecoderFallbackException) { return false; }
        }

        // Quick NUL byte reject in prefix.
        var probe = Math.Min(bytes.Length, 8192);
        if (bytes.AsSpan(0, probe).IndexOf((byte)0) >= 0) return false;

        try
        {
            text = StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
            return !HasDisallowedControlChars(text);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool HasDisallowedControlChars(string text)
    {
        var limit = Math.Min(text.Length, 128 * 1024);
        for (var i = 0; i < limit; i++)
        {
            var c = text[i];
            if (char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f'))
                return true;
        }
        return false;
    }

    private static string SliceTextBySelector(string normalized, string selector, int totalLines,
        out string badge, out bool truncated)
    {
        var lines = normalized.Split('\n');
        var rawSpec = selector.TrimStart(':');
        if (rawSpec.StartsWith("#L", StringComparison.OrdinalIgnoreCase))
            rawSpec = rawSpec[2..].Replace("-L", "-", StringComparison.OrdinalIgnoreCase);

        var ranges = ParseLineRanges(rawSpec, totalLines);
        if (ranges.Count == 0)
        {
            badge = $"{totalLines} 行";
            truncated = normalized.Length > MaxExtractedChars;
            return truncated ? BuildHeadTailWindow("文件", normalized, totalLines, Encoding.UTF8.GetByteCount(normalized)) : normalized;
        }

        var sb = new StringBuilder();
        truncated = false;
        var selectedCount = 0;
        for (var r = 0; r < ranges.Count; r++)
        {
            var (start, end) = ranges[r];
            if (r > 0) sb.AppendLine("…");
            for (var lineNo = start; lineNo <= end && lineNo <= lines.Length; lineNo++)
            {
                var line = lines[lineNo - 1];
                if (sb.Length + line.Length + 16 > MaxExtractedChars)
                {
                    sb.AppendLine($"… [选区输出达到 {MaxExtractedChars} 字符上限，已截断]");
                    truncated = true;
                    break;
                }
                sb.Append(lineNo.ToString(CultureInfo.InvariantCulture)).Append(" | ").AppendLine(line);
                selectedCount++;
            }
            if (truncated) break;
        }
        badge = ranges.Count == 1
            ? (ranges[0].Start == ranges[0].End ? $"L{ranges[0].Start}" : $"L{ranges[0].Start}-{ranges[0].End}")
            : $"{selectedCount} 行选区";
        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static List<(int Start, int End)> ParseLineRanges(string spec, int totalLines)
    {
        var result = new List<(int Start, int End)>();
        if (totalLines <= 0) return result;
        foreach (var rawPart in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawPart.StartsWith('-') && int.TryParse(rawPart[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var tailN) && tailN > 0)
            {
                result.Add((Math.Max(1, totalLines - tailN + 1), totalLines));
                continue;
            }
            var plus = rawPart.IndexOf('+');
            if (plus > 0 &&
                int.TryParse(rawPart[..plus], NumberStyles.None, CultureInfo.InvariantCulture, out var pStart) &&
                int.TryParse(rawPart[(plus + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var pCount) &&
                pStart >= 1 && pCount >= 0)
            {
                result.Add((Math.Min(pStart, totalLines), Math.Min(pStart + pCount, totalLines)));
                continue;
            }
            var dash = rawPart.IndexOf('-');
            if (dash > 0 &&
                int.TryParse(rawPart[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var a) &&
                int.TryParse(rawPart[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var b) &&
                a >= 1 && b >= a)
            {
                result.Add((Math.Min(a, totalLines), Math.Min(b, totalLines)));
                continue;
            }
            if (int.TryParse(rawPart, NumberStyles.None, CultureInfo.InvariantCulture, out var single) && single >= 1)
            {
                var clamped = Math.Min(single, totalLines);
                result.Add((clamped, clamped));
            }
        }
        return result;
    }

    private static string BuildHeadTailWindow(string displayPath, string normalized, int totalLines, long actualFileSize)
    {
        var lines = normalized.Split('\n');
        var headBudget = (int)(MaxExtractedChars * 0.65);
        var tailBudget = (int)(MaxExtractedChars * 0.25);

        var head = new StringBuilder();
        var headCount = 0;
        while (headCount < lines.Length)
        {
            var line = lines[headCount];
            if (line.Length > 4000) line = line[..4000] + "… [长行截断]";
            if (head.Length + line.Length + 12 > headBudget && headCount > 0) break;
            head.Append(headCount + 1).Append(" | ").AppendLine(line);
            headCount++;
        }

        var tailLines = new List<string>();
        var tailChars = 0;
        var tailIdx = lines.Length - 1;
        while (tailIdx >= headCount)
        {
            var line = lines[tailIdx];
            if (line.Length > 4000) line = line[..4000] + "… [长行截断]";
            if (tailChars + line.Length + 12 > tailBudget && tailLines.Count > 0) break;
            tailLines.Add($"{tailIdx + 1} | {line}");
            tailChars += line.Length + 12;
            tailIdx--;
        }
        tailLines.Reverse();

        var omitted = Math.Max(0, (tailIdx + 1) - headCount);
        if (omitted == 0) return head.ToString().TrimEnd();

        head.AppendLine();
        head.AppendLine($"… [已省略中间 {omitted} 行（总计 {totalLines} 行 · {FormatBytes(actualFileSize)}）；可使用 read_file(\"{displayPath}\", offset={headCount + 1}) 查阅完整内容] …");
        head.AppendLine();
        foreach (var tl in tailLines) head.AppendLine(tl);
        return head.ToString().TrimEnd();
    }

    private static string BuildCsvBadge(string normalized, char delimiter, int totalLines)
    {
        var firstNl = normalized.IndexOf('\n');
        var header = firstNl >= 0 ? normalized[..firstNl] : normalized;
        var cols = header.Length == 0 ? 0 : header.Count(c => c == delimiter) + 1;
        return cols > 1 ? $"{totalLines}行·{cols}列" : $"{totalLines} 行";
    }

    private static ExtractedDocumentResult ExtractLargeDelimited(string normalized, char delimiter, string label, int totalLines, long actualFileSize)
    {
        var lines = normalized.Split('\n');
        var header = lines.Length > 0 ? lines[0] : "";
        var cols = header.Length == 0 ? 0 : header.Count(c => c == delimiter) + 1;
        var sb = new StringBuilder();
        sb.AppendLine($"[{label} 预览：共 {totalLines} 行，{cols} 列，{FormatBytes(actualFileSize)}]");
        var taken = 0;
        for (var i = 0; i < lines.Length && taken < 120 && sb.Length < MaxExtractedChars - 2048; i++)
        {
            sb.AppendLine(lines[i].Length > 1000 ? lines[i][..1000] + "…" : lines[i]);
            taken++;
        }
        if (taken < lines.Length)
        {
            sb.AppendLine($"… [已省略其余 {lines.Length - taken} 行] …");
            for (var i = Math.Max(taken, lines.Length - 10); i < lines.Length; i++)
                sb.AppendLine(lines[i].Length > 1000 ? lines[i][..1000] + "…" : lines[i]);
        }
        return new(FileAttachmentKind.Document, sb.ToString().TrimEnd(), label, $"{totalLines}行·{cols}列",
            DetectedMime: label == "CSV" ? "text/csv" : "text/tab-separated-values",
            IsTruncated: taken < lines.Length, TotalLines: totalLines);
    }

    private static ExtractedDocumentResult? TryExtractDocx(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            var docEntry = archive.GetEntry("word/document.xml");
            if (docEntry is null) return null;
            var doc = LoadBoundedXml(docEntry);
            if (doc?.Root is null) return null;

            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var body = doc.Root.Element(w + "body");
            if (body is null) return null;

            var sb = new StringBuilder();
            var paraCount = 0;
            var tableCount = 0;
            var truncated = false;

            foreach (var child in body.Elements())
            {
                if (sb.Length >= MaxExtractedChars) { truncated = true; break; }
                if (child.Name == w + "p")
                {
                    var text = ExtractWordParagraphText(child, w).Trim();
                    if (text.Length == 0) continue;
                    paraCount++;
                    var style = child.Element(w + "pPr")?.Element(w + "pStyle")?.Attribute(w + "val")?.Value ?? "";
                    if (style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) &&
                        style.Length > 7 && char.IsAsciiDigit(style[7]))
                    {
                        var level = Math.Clamp(style[7] - '0', 1, 6);
                        sb.Append(new string('#', level)).Append(' ').AppendLine(text);
                    }
                    else
                    {
                        sb.AppendLine(text);
                    }
                }
                else if (child.Name == w + "tbl")
                {
                    tableCount++;
                    var rows = child.Elements(w + "tr").Take(60).ToList();
                    var firstRow = true;
                    foreach (var tr in rows)
                    {
                        if (sb.Length >= MaxExtractedChars) { truncated = true; break; }
                        var cells = tr.Elements(w + "tc")
                            .Take(20)
                            .Select(tc => string.Join(" ", tc.Elements(w + "p")
                                .Select(p => ExtractWordParagraphText(p, w).Trim())
                                .Where(s => s.Length > 0))
                                .Replace("|", "\\|", StringComparison.Ordinal))
                            .ToList();
                        if (cells.Count == 0) continue;
                        sb.Append("| ").Append(string.Join(" | ", cells)).AppendLine(" |");
                        if (firstRow)
                        {
                            sb.Append('|');
                            for (var c = 0; c < cells.Count; c++) sb.Append(" --- |");
                            sb.AppendLine();
                            firstRow = false;
                        }
                    }
                    sb.AppendLine();
                }
            }

            if (truncated) sb.AppendLine("… [DOCX 内容超过预览上限，已截断]");
            var result = sb.ToString().Trim();
            if (result.Length == 0) result = "[DOCX 文档无可见文本内容]";
            var badge = tableCount > 0 ? $"{paraCount}段·{tableCount}表" : $"{paraCount} 段";
            return new(FileAttachmentKind.Document, result, "DOCX", badge,
                DetectedMime: "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                IsTruncated: truncated, TotalLines: CountLines(result));
        }
        catch { return null; }
    }

    private static string ExtractWordParagraphText(XElement paragraph, XNamespace w)
    {
        var sb = new StringBuilder();
        foreach (var node in paragraph.Descendants())
        {
            if (node.Name == w + "t") sb.Append(node.Value);
            else if (node.Name == w + "tab") sb.Append('\t');
            else if (node.Name == w + "br" || node.Name == w + "cr") sb.Append('\n');
        }
        return sb.ToString();
    }

    private static ExtractedDocumentResult? TryExtractXlsx(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            var sharedStrings = ReadXlsxSharedStrings(archive);
            var sheetInfos = ReadXlsxSheetList(archive);
            if (sheetInfos.Count == 0) return null;

            XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var sb = new StringBuilder();
            var truncated = sheetInfos.Count > MaxSpreadsheetSheets;
            var processed = 0;
            foreach (var (name, entryPath) in sheetInfos.Take(MaxSpreadsheetSheets))
            {
                if (sb.Length >= MaxExtractedChars) { truncated = true; break; }
                var entry = archive.GetEntry(entryPath);
                if (entry is null) continue;
                var sheetDoc = LoadBoundedXml(entry);
                var sheetData = sheetDoc?.Root?.Element(s + "sheetData");
                if (sheetData is null) continue;
                processed++;
                sb.Append("## Sheet: ").AppendLine(name);
                var allRows = sheetData.Elements(s + "row").ToList();
                var rowLimit = Math.Min(allRows.Count, MaxSpreadsheetRowsPerSheet);
                for (var r = 0; r < rowLimit; r++)
                {
                    if (sb.Length >= MaxExtractedChars) { truncated = true; break; }
                    var values = new List<string>();
                    foreach (var cell in allRows[r].Elements(s + "c").Take(MaxSpreadsheetColsPerRow))
                    {
                        var val = ReadXlsxCellValue(cell, s, sharedStrings)
                            .Replace('\n', ' ')
                            .Replace('\r', ' ')
                            .Replace("|", "\\|", StringComparison.Ordinal);
                        values.Add(val);
                    }
                    if (values.Count == 0) continue;
                    sb.Append("| ").Append(string.Join(" | ", values)).AppendLine(" |");
                    if (r == 0)
                    {
                        sb.Append('|');
                        for (var c = 0; c < values.Count; c++) sb.Append(" --- |");
                        sb.AppendLine();
                    }
                }
                if (allRows.Count > rowLimit)
                {
                    truncated = true;
                    sb.AppendLine($"… [Sheet \"{name}\" 共 {allRows.Count} 行，仅展示前 {rowLimit} 行]");
                }
                sb.AppendLine();
            }
            if (processed == 0) return null;
            var text = sb.ToString().Trim();
            return new(FileAttachmentKind.Document, text, "XLSX", $"{sheetInfos.Count} 表",
                DetectedMime: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                IsTruncated: truncated, TotalLines: CountLines(text));
        }
        catch { return null; }
    }

    private static List<string> ReadXlsxSharedStrings(ZipArchive archive)
    {
        var list = new List<string>();
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return list;
        var doc = LoadBoundedXml(entry);
        if (doc?.Root is null) return list;
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        foreach (var si in doc.Root.Elements(s + "si"))
            list.Add(string.Concat(si.Descendants(s + "t").Select(t => t.Value)));
        return list;
    }

    private static List<(string Name, string EntryPath)> ReadXlsxSheetList(ZipArchive archive)
    {
        var result = new List<(string, string)>();
        var wbEntry = archive.GetEntry("xl/workbook.xml");
        var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
        var relMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (relsEntry is not null && LoadBoundedXml(relsEntry)?.Root is { } relRoot)
        {
            foreach (var rel in relRoot.Elements())
            {
                var id = rel.Attribute("Id")?.Value;
                var target = rel.Attribute("Target")?.Value;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
                {
                    target = target.TrimStart('/');
                    if (!target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                        target = "xl/" + target;
                    relMap[id] = target;
                }
            }
        }
        if (wbEntry is not null && LoadBoundedXml(wbEntry)?.Root is { } wbRoot)
        {
            XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            var idx = 1;
            foreach (var sh in wbRoot.Descendants(s + "sheet"))
            {
                var name = sh.Attribute("name")?.Value ?? $"Sheet{idx}";
                var rid = sh.Attribute(r + "id")?.Value;
                var path = rid is not null && relMap.TryGetValue(rid, out var mapped)
                    ? mapped
                    : $"xl/worksheets/sheet{idx}.xml";
                result.Add((name, path));
                idx++;
            }
        }
        if (result.Count == 0)
        {
            foreach (var entry in archive.Entries
                         .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                                     e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(e => ExtractTrailingNumber(e.FullName)))
            {
                result.Add((Path.GetFileNameWithoutExtension(entry.Name), entry.FullName));
            }
        }
        return result;
    }

    private static string ReadXlsxCellValue(XElement cell, XNamespace s, List<string> sharedStrings)
    {
        var type = cell.Attribute("t")?.Value;
        if (type == "inlineStr")
            return string.Concat(cell.Descendants(s + "t").Select(t => t.Value));
        var raw = cell.Element(s + "v")?.Value ?? "";
        if (type == "s" && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) &&
            idx >= 0 && idx < sharedStrings.Count)
            return sharedStrings[idx];
        if (type == "b") return raw == "1" ? "TRUE" : "FALSE";
        return raw;
    }

    private static ExtractedDocumentResult? TryExtractPptx(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            var slides = archive.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) &&
                            e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => ExtractTrailingNumber(e.FullName))
                .ToList();
            if (slides.Count == 0) return null;

            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            var sb = new StringBuilder();
            var truncated = false;
            for (var i = 0; i < slides.Count; i++)
            {
                if (sb.Length >= MaxExtractedChars) { truncated = true; break; }
                var doc = LoadBoundedXml(slides[i]);
                if (doc?.Root is null) continue;
                var slideNo = ExtractTrailingNumber(slides[i].FullName);
                if (slideNo <= 0) slideNo = i + 1;
                sb.Append("## Slide ").Append(slideNo).AppendLine();
                foreach (var p in doc.Root.Descendants(a + "p"))
                {
                    var line = string.Concat(p.Descendants(a + "t").Select(t => t.Value)).Trim();
                    if (line.Length > 0) sb.AppendLine(line);
                }
                var noteEntry = archive.GetEntry($"ppt/notesSlides/notesSlide{slideNo}.xml");
                if (noteEntry is not null && LoadBoundedXml(noteEntry)?.Root is { } noteRoot)
                {
                    var notes = string.Join(" ", noteRoot.Descendants(a + "p")
                        .Select(p => string.Concat(p.Descendants(a + "t").Select(t => t.Value)).Trim())
                        .Where(s => s.Length > 0 && s != slideNo.ToString(CultureInfo.InvariantCulture)));
                    if (notes.Length > 0) sb.Append("> 讲稿备注：").AppendLine(notes);
                }
                sb.AppendLine();
            }
            if (truncated) sb.AppendLine("… [PPTX 幻灯片超过预览上限，已截断]");
            var text = sb.ToString().Trim();
            return new(FileAttachmentKind.Document, text, "PPTX", $"{slides.Count} 页",
                DetectedMime: "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                IsTruncated: truncated, TotalLines: CountLines(text));
        }
        catch { return null; }
    }

    private static ExtractedDocumentResult? TryExtractNotebook(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (!doc.RootElement.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array)
                return null;
            var sb = new StringBuilder();
            var cellCount = 0;
            var truncated = false;
            foreach (var cell in cells.EnumerateArray())
            {
                cellCount++;
                if (sb.Length >= MaxExtractedChars) { truncated = true; continue; }
                var cellType = cell.TryGetProperty("cell_type", out var ct) ? ct.GetString() ?? "cell" : "cell";
                sb.Append($"### Cell {cellCount} [{cellType}]").AppendLine();
                if (cell.TryGetProperty("source", out var src))
                {
                    var body = ReadJsonStringOrLines(src);
                    if (cellType == "code")
                        sb.AppendLine("```").AppendLine(body.TrimEnd('\r', '\n')).AppendLine("```");
                    else
                        sb.AppendLine(body.TrimEnd('\r', '\n'));
                }
                if (cell.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var output in outputs.EnumerateArray())
                    {
                        var outType = output.TryGetProperty("output_type", out var ot) ? ot.GetString() : null;
                        if (outType == "stream" && output.TryGetProperty("text", out var streamText))
                        {
                            var s = ReadJsonStringOrLines(streamText);
                            if (s.Length > 1500) { s = s[..1500] + "\n…[输出截断]"; truncated = true; }
                            sb.AppendLine("[输出] " + s.TrimEnd());
                        }
                        else if (outType == "error")
                        {
                            var ename = output.TryGetProperty("ename", out var en) ? en.GetString() : "Error";
                            var evalue = output.TryGetProperty("evalue", out var ev) ? ev.GetString() : "";
                            sb.AppendLine($"[错误] {ename}: {evalue}");
                        }
                        else if (output.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                        {
                            if (data.TryGetProperty("text/plain", out var plain))
                            {
                                var p = ReadJsonStringOrLines(plain);
                                if (p.Length > 1200) { p = p[..1200] + "…"; truncated = true; }
                                sb.AppendLine("[结果] " + p.TrimEnd());
                            }
                            foreach (var imgKey in new[] { "image/png", "image/jpeg", "image/svg+xml" })
                            {
                                if (data.TryGetProperty(imgKey, out var imgVal))
                                {
                                    var approxBytes = (ReadJsonStringOrLines(imgVal).Length * 3) / 4;
                                    sb.AppendLine($"[内嵌图表输出: {imgKey}, ~{FormatBytes(approxBytes)}]");
                                }
                            }
                        }
                    }
                }
                sb.AppendLine();
            }
            if (truncated) sb.AppendLine($"… [Notebook 共 {cellCount} 个 cell，部分内容已截断]");
            var text = sb.ToString().Trim();
            return new(FileAttachmentKind.Document, text, "IPYNB", $"{cellCount} cells",
                DetectedMime: "application/x-ipynb+json", IsTruncated: truncated, TotalLines: CountLines(text));
        }
        catch { return null; }
    }

    private static string ReadJsonStringOrLines(JsonElement elem) => elem.ValueKind switch
    {
        JsonValueKind.String => elem.GetString() ?? "",
        JsonValueKind.Array => string.Concat(elem.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
        _ => ""
    };

    private static ExtractedDocumentResult? TryExtractPdf(string displayPath, byte[] bytes, long actualFileSize, string? pageSelector)
    {
        if (!LooksLikePdf(bytes)) return null;
        try
        {
            var latin = Encoding.Latin1.GetString(bytes);
            var pageCount = Math.Max(1, PdfPageObjectRegex().Matches(latin).Count);
            var isEncrypted = latin.Contains("/Encrypt", StringComparison.Ordinal);
            var title = PdfTitleRegex().Match(latin) is { Success: true } tm ? DecodePdfLiteral(tm.Groups[1].Value) : null;
            var author = PdfAuthorRegex().Match(latin) is { Success: true } am ? DecodePdfLiteral(am.Groups[1].Value) : null;

            var header = new StringBuilder();
            header.Append($"[PDF 元信息：{displayPath} · {pageCount} 页 · {FormatBytes(actualFileSize)}]");
            if (!string.IsNullOrWhiteSpace(title)) header.Append($"\n标题：{title.Trim()}");
            if (!string.IsNullOrWhiteSpace(author)) header.Append($"\n作者：{author.Trim()}");

            if (isEncrypted)
            {
                header.Append("\n说明：该 PDF 已加密，无法直接抽取明文。");
                return new(FileAttachmentKind.Document, header.ToString(), "PDF", $"{pageCount}页·加密",
                    DetectedMime: "application/pdf", IsTruncated: false);
            }

            // Collect streams: first harvest ToUnicode CMap mappings, then extract text streams.
            var streams = ExtractPdfStreams(bytes, latin);
            var cmap = new Dictionary<int, string>();
            foreach (var s in streams)
            {
                if (s.Contains("begincmap", StringComparison.Ordinal) || s.Contains("beginbfchar", StringComparison.Ordinal))
                    MergePdfCMap(s, cmap);
            }

            var pageTexts = new List<string>();
            foreach (var s in streams)
            {
                if (!s.Contains("BT", StringComparison.Ordinal) || (!s.Contains("Tj", StringComparison.Ordinal) && !s.Contains("TJ", StringComparison.Ordinal)))
                    continue;
                var extracted = ExtractPdfStreamText(s, cmap).Trim();
                if (extracted.Length > 0) pageTexts.Add(extracted);
            }

            if (pageTexts.Count == 0)
            {
                header.Append("\n说明：未检测到可提取的嵌入式文本层（可能是扫描图片 PDF 或使用自定义字体压缩）。");
                return new(FileAttachmentKind.Document, header.ToString(), "PDF", $"{pageCount}页·无文本层",
                    DetectedMime: "application/pdf", IsTruncated: false);
            }

            // Apply optional ?pages=1-5 selector across extracted text blocks.
            var selectedIndices = ResolvePdfPageSelection(pageSelector, pageTexts.Count);
            var body = new StringBuilder(header.ToString()).AppendLine().AppendLine();
            var truncated = false;
            foreach (var idx in selectedIndices)
            {
                if (body.Length >= MaxExtractedChars) { truncated = true; break; }
                body.Append($"--- Page/Block {idx + 1} ---").AppendLine();
                var chunk = pageTexts[idx];
                var avail = MaxExtractedChars - body.Length;
                if (chunk.Length > avail)
                {
                    body.AppendLine(chunk[..Math.Max(0, avail)]);
                    truncated = true;
                    break;
                }
                body.AppendLine(chunk).AppendLine();
            }
            if (truncated) body.AppendLine($"… [PDF 文本超过 {MaxExtractedChars} 字符上限，可用 ?pages=A-B 指定页段]");
            var badge = !string.IsNullOrWhiteSpace(pageSelector)
                ? $"{pageSelector.Replace("?pages=", "P", StringComparison.OrdinalIgnoreCase)}/{pageCount}页"
                : $"{pageCount} 页";
            var text = body.ToString().TrimEnd();
            return new(FileAttachmentKind.Document, text, "PDF", badge,
                DetectedMime: "application/pdf", IsTruncated: truncated, TotalLines: CountLines(text));
        }
        catch { return null; }
    }

    private static List<int> ResolvePdfPageSelection(string? pageSelector, int totalBlocks)
    {
        if (string.IsNullOrWhiteSpace(pageSelector))
            return Enumerable.Range(0, totalBlocks).ToList();
        var spec = pageSelector;
        var eq = spec.IndexOf('=');
        if (eq >= 0) spec = spec[(eq + 1)..];
        spec = spec.TrimStart(':', 'p', 'P');
        var ranges = ParseLineRanges(spec, totalBlocks);
        if (ranges.Count == 0) return Enumerable.Range(0, totalBlocks).ToList();
        var set = new SortedSet<int>();
        foreach (var (start, end) in ranges)
            for (var p = start; p <= end && p <= totalBlocks; p++) set.Add(p - 1);
        return [.. set];
    }

    private static List<string> ExtractPdfStreams(byte[] bytes, string latin)
    {
        var results = new List<string>();
        var pos = 0;
        long decodedBudget = 4 * 1024 * 1024;
        while (pos < latin.Length && results.Count < 160 && decodedBudget > 0)
        {
            var streamKw = latin.IndexOf("stream", pos, StringComparison.Ordinal);
            if (streamKw < 0) break;
            // Ensure keyword boundary (not "endstream" or "/Substream")
            if (streamKw > 0 && char.IsAsciiLetter(latin[streamKw - 1]))
            {
                pos = streamKw + 6;
                continue;
            }
            var dataStart = streamKw + 6;
            if (dataStart < bytes.Length && bytes[dataStart] == '\r' && dataStart + 1 < bytes.Length && bytes[dataStart + 1] == '\n')
                dataStart += 2;
            else if (dataStart < bytes.Length && bytes[dataStart] == '\n')
                dataStart += 1;
            else
            {
                pos = streamKw + 6;
                continue;
            }
            var endKw = latin.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (endKw < 0) break;
            var dataEnd = endKw;
            while (dataEnd > dataStart && bytes[dataEnd - 1] is (byte)'\r' or (byte)'\n') dataEnd--;
            var length = dataEnd - dataStart;
            pos = endKw + 9;
            if (length is <= 0 or > 2 * 1024 * 1024) continue;

            var dictStart = Math.Max(0, streamKw - 256);
            var dict = latin[dictStart..streamKw];
            if (dict.Contains("/DCTDecode", StringComparison.Ordinal) ||
                dict.Contains("/JPXDecode", StringComparison.Ordinal) ||
                dict.Contains("/Subtype /Image", StringComparison.Ordinal) ||
                dict.Contains("/Subtype/Image", StringComparison.Ordinal))
                continue;

            byte[]? raw = null;
            if (dict.Contains("/FlateDecode", StringComparison.Ordinal))
                raw = TryInflatePdf(bytes, dataStart, length, (int)Math.Min(512 * 1024, decodedBudget));
            else if (!dict.Contains("/Filter", StringComparison.Ordinal))
                raw = bytes[dataStart..dataEnd];

            if (raw is { Length: > 0 })
            {
                decodedBudget -= raw.Length;
                results.Add(Encoding.Latin1.GetString(raw));
            }
        }
        return results;
    }

    private static byte[]? TryInflatePdf(byte[] source, int offset, int length, int maxOutput)
    {
        try
        {
            using var input = new MemoryStream(source, offset, length, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            return ReadStreamBounded(zlib, maxOutput);
        }
        catch
        {
            try
            {
                using var input = new MemoryStream(source, offset, length, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                return ReadStreamBounded(deflate, maxOutput);
            }
            catch { return null; }
        }
    }

    private static byte[] ReadStreamBounded(Stream stream, int maxBytes)
    {
        using var output = new MemoryStream();
        var buf = new byte[8192];
        int read;
        while ((read = stream.Read(buf, 0, Math.Min(buf.Length, maxBytes - (int)output.Length))) > 0)
        {
            output.Write(buf, 0, read);
            if (output.Length >= maxBytes) break;
        }
        return output.ToArray();
    }

    private static void MergePdfCMap(string stream, Dictionary<int, string> cmap)
    {
        var idx = 0;
        while (cmap.Count < 16384 && (idx = stream.IndexOf("beginbfchar", idx, StringComparison.Ordinal)) >= 0)
        {
            var end = stream.IndexOf("endbfchar", idx, StringComparison.Ordinal);
            if (end < 0) break;
            foreach (Match m in CMapBfCharPairRegex().Matches(stream[idx..end]))
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                    cmap[code] = DecodeHexUnicode(m.Groups[2].Value);
            }
            idx = end + 9;
        }
        idx = 0;
        while (cmap.Count < 16384 && (idx = stream.IndexOf("beginbfrange", idx, StringComparison.Ordinal)) >= 0)
        {
            var end = stream.IndexOf("endbfrange", idx, StringComparison.Ordinal);
            if (end < 0) break;
            foreach (Match m in CMapBfRangeTripleRegex().Matches(stream[idx..end]))
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lo) &&
                    int.TryParse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hi) &&
                    int.TryParse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var dst) &&
                    hi >= lo && hi - lo <= 512)
                {
                    for (var c = lo; c <= hi; c++)
                        cmap[c] = char.ConvertFromUtf32(Math.Clamp(dst + (c - lo), 0x20, 0x10FFFF));
                }
            }
            idx = end + 10;
        }
    }

    private static string ExtractPdfStreamText(string stream, Dictionary<int, string> cmap)
    {
        var sb = new StringBuilder();
        var i = 0;
        var inText = false;
        while (i < stream.Length && sb.Length < MaxExtractedChars)
        {
            if (!inText)
            {
                var bt = stream.IndexOf("BT", i, StringComparison.Ordinal);
                if (bt < 0) break;
                var prevOk = bt == 0 || char.IsWhiteSpace(stream[bt - 1]);
                var nextOk = bt + 2 >= stream.Length || char.IsWhiteSpace(stream[bt + 2]);
                i = bt + 2;
                if (prevOk && nextOk) inText = true;
                continue;
            }
            var ch = stream[i];
            if (ch == '(')
            {
                var lit = ReadPdfLiteralString(stream, ref i);
                if (lit.Length > 0) sb.Append(lit);
                continue;
            }
            if (ch == '<' && i + 1 < stream.Length && stream[i + 1] != '<')
            {
                var close = stream.IndexOf('>', i + 1);
                if (close > i)
                {
                    var hex = stream[(i + 1)..close];
                    sb.Append(DecodePdfHex(hex, cmap));
                    i = close + 1;
                    continue;
                }
            }
            if (ch == '[')
            {
                i++;
                while (i < stream.Length && stream[i] != ']')
                {
                    if (stream[i] == '(') sb.Append(ReadPdfLiteralString(stream, ref i));
                    else if (stream[i] == '<' && i + 1 < stream.Length && stream[i + 1] != '<')
                    {
                        var close = stream.IndexOf('>', i + 1);
                        if (close > i) { sb.Append(DecodePdfHex(stream[(i + 1)..close], cmap)); i = close + 1; }
                        else break;
                    }
                    else if (stream[i] == '-' && i + 1 < stream.Length && char.IsAsciiDigit(stream[i + 1]))
                    {
                        var ns = i + 1;
                        while (ns < stream.Length && (char.IsAsciiDigit(stream[ns]) || stream[ns] == '.')) ns++;
                        if (double.TryParse(stream[(i + 1)..ns], NumberStyles.Float, CultureInfo.InvariantCulture, out var kern) && kern > 180)
                            sb.Append(' ');
                        i = ns;
                    }
                    else i++;
                }
                if (i < stream.Length) i++;
                continue;
            }
            if (ch == 'T' && i + 1 < stream.Length && stream[i + 1] is '*' or 'd' or 'D')
            {
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                i += 2;
                continue;
            }
            if (ch == 'E' && i + 1 < stream.Length && stream[i + 1] == 'T' &&
                (i + 2 >= stream.Length || char.IsWhiteSpace(stream[i + 2])))
            {
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                inText = false;
                i += 2;
                continue;
            }
            i++;
        }
        // Filter out non-printable noise from garbled custom encodings.
        var text = sb.ToString();
        var printable = text.Count(c => !char.IsControl(c) || c is '\n' or '\t');
        if (text.Length > 20 && printable < text.Length * 0.7) return "";
        return string.Join('\n', text.Split('\n').Select(l => l.TrimEnd())).Trim();
    }

    private static string ReadPdfLiteralString(string s, ref int i)
    {
        i++; // skip '('
        var depth = 1;
        var raw = new StringBuilder();
        while (i < s.Length && depth > 0)
        {
            var c = s[i++];
            if (c == '\\' && i < s.Length)
            {
                var esc = s[i++];
                switch (esc)
                {
                    case 'n': raw.Append('\n'); break;
                    case 'r': raw.Append('\r'); break;
                    case 't': raw.Append('\t'); break;
                    case 'b': raw.Append('\b'); break;
                    case 'f': raw.Append('\f'); break;
                    case '(' or ')' or '\\': raw.Append(esc); break;
                    case '\r': if (i < s.Length && s[i] == '\n') i++; break;
                    case '\n': break;
                    default:
                        if (esc is >= '0' and <= '7')
                        {
                            var oct = esc - '0';
                            for (var k = 0; k < 2 && i < s.Length && s[i] is >= '0' and <= '7'; k++)
                                oct = oct * 8 + (s[i++] - '0');
                            raw.Append((char)(oct & 0xFF));
                        }
                        else raw.Append(esc);
                        break;
                }
            }
            else if (c == '(') { depth++; raw.Append(c); }
            else if (c == ')') { depth--; if (depth > 0) raw.Append(c); }
            else raw.Append(c);
        }
        return DecodePdfLiteral(raw.ToString());
    }

    private static string DecodePdfLiteral(string s)
    {
        if (s.Length >= 2 && s[0] == '\xFE' && s[1] == '\xFF')
            return Encoding.BigEndianUnicode.GetString(Encoding.Latin1.GetBytes(s[2..]));
        return s;
    }

    private static string DecodePdfHex(string hex, Dictionary<int, string> cmap)
    {
        var clean = new StringBuilder(hex.Length);
        foreach (var ch in hex) if (char.IsAsciiHexDigit(ch)) clean.Append(ch);
        if (clean.Length < 2) return "";
        if (clean.Length % 2 == 1) clean.Append('0');
        var hs = clean.ToString();
        if (hs.StartsWith("FEFF", StringComparison.OrdinalIgnoreCase) && hs.Length >= 8)
            return DecodeHexUnicode(hs[4..]);
        if (cmap.Count > 0 && hs.Length % 4 == 0)
        {
            var mapped = new StringBuilder(hs.Length / 4);
            var hits = 0;
            for (var p = 0; p < hs.Length; p += 4)
            {
                var code = int.Parse(hs.AsSpan(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (cmap.TryGetValue(code, out var u)) { mapped.Append(u); hits++; }
                else if (code is >= 0x20 and <= 0x7E) mapped.Append((char)code);
            }
            if (hits > 0) return mapped.ToString();
        }
        var bytes = Convert.FromHexString(hs);
        if (bytes.All(b => b is >= 0x20 and <= 0x7E or (byte)'\t' or (byte)'\n' or (byte)'\r'))
            return Encoding.ASCII.GetString(bytes);
        return "";
    }

    private static string DecodeHexUnicode(string hex)
    {
        try
        {
            if (hex.Length % 2 == 1) hex = "0" + hex;
            var bytes = Convert.FromHexString(hex);
            return bytes.Length % 2 == 0
                ? Encoding.BigEndianUnicode.GetString(bytes)
                : Encoding.Latin1.GetString(bytes);
        }
        catch { return ""; }
    }

    private static ExtractedDocumentResult? TryExtractZipListing(byte[] bytes, string ext, long actualFileSize)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            var entries = archive.Entries;
            var label = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "ZIP";
            var sb = new StringBuilder();
            long totalUncompressed = 0;
            foreach (var e in entries) totalUncompressed += e.Length;
            sb.AppendLine($"[{label} 压缩包清单：共 {entries.Count} 项 · 压缩 {FormatBytes(actualFileSize)} · 解压约 {FormatBytes(totalUncompressed)}]");
            var shown = 0;
            foreach (var entry in entries.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
            {
                if (shown >= MaxZipEntriesListed || sb.Length >= MaxExtractedChars - 128) break;
                sb.Append("  ").Append(entry.FullName);
                if (!entry.FullName.EndsWith('/'))
                    sb.Append(" (").Append(FormatBytes(entry.Length)).Append(')');
                sb.AppendLine();
                shown++;
            }
            var truncated = shown < entries.Count;
            if (truncated) sb.AppendLine($"… [已省略其余 {entries.Count - shown} 项]");
            return new(FileAttachmentKind.Archive, sb.ToString().TrimEnd(), label, $"{entries.Count} 项",
                DetectedMime: ext == ".epub" ? "application/epub+zip" : "application/zip",
                IsTruncated: truncated, TotalLines: CountLines(sb.ToString()));
        }
        catch { return null; }
    }

    private static ExtractedDocumentResult? TryExtractTar(string displayPath, byte[] bytes, long actualFileSize, bool gzip)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using Stream stream = gzip ? new GZipStream(ms, CompressionMode.Decompress) : ms;
            using var reader = new TarReader(stream);
            var list = new List<(string Name, long Size, bool IsDir)>();
            long totalUncompressed = 0;
            var totalCount = 0;
            while (reader.GetNextEntry(copyData: false) is { } entry)
            {
                totalCount++;
                totalUncompressed += entry.Length;
                if (list.Count < MaxZipEntriesListed)
                    list.Add((entry.Name, entry.Length, entry.EntryType == TarEntryType.Directory));
                if (totalCount >= 5000) break;
            }
            var label = gzip ? "TGZ" : "TAR";
            var sb = new StringBuilder();
            sb.AppendLine($"[{label} 归档清单 ({displayPath})：{totalCount} 项 · 体积 {FormatBytes(actualFileSize)} · 解包约 {FormatBytes(totalUncompressed)}]");
            foreach (var (name, size, isDir) in list)
            {
                sb.Append("  ").Append(name);
                if (!isDir) sb.Append(" (").Append(FormatBytes(size)).Append(')');
                sb.AppendLine();
            }
            var truncated = list.Count < totalCount;
            if (truncated) sb.AppendLine($"… [已省略其余 {totalCount - list.Count} 项]");
            return new(FileAttachmentKind.Archive, sb.ToString().TrimEnd(), label, $"{totalCount} 项",
                DetectedMime: gzip ? "application/gzip" : "application/x-tar",
                IsTruncated: truncated, TotalLines: CountLines(sb.ToString()));
        }
        catch { return null; }
    }

    private static XDocument? LoadBoundedXml(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxZipEntryReadBytes) return null;
        using var stream = entry.Open();
        var data = ReadStreamBounded(stream, (int)MaxZipEntryReadBytes);
        using var ms = new MemoryStream(data, writable: false);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = MaxZipEntryReadBytes
        };
        using var reader = XmlReader.Create(ms, settings);
        return XDocument.Load(reader);
    }

    private static int ExtractTrailingNumber(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var end = stem.Length;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(stem[start - 1])) start--;
        return start < end && int.TryParse(stem[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    private static bool LooksLikeZip(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K' && bytes[2] is 3 or 5 or 7 && bytes[3] is 4 or 6 or 8;

    private static bool LooksLikePdf(byte[] bytes) =>
        bytes.Length >= 5 && bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8);

    public static (string Label, string Mime) IdentifyBinarySignature(ReadOnlySpan<byte> data, string ext)
    {
        if (data.Length >= 16 && data[..16].SequenceEqual("SQLite format 3\0"u8))
            return ("SQLite", "application/vnd.sqlite3");
        if (data.Length >= 2 && data[0] == (byte)'M' && data[1] == (byte)'Z')
            return (ext == ".dll" ? "DLL" : "EXE", "application/vnd.microsoft.portable-executable");
        if (data.Length >= 4 && data[..4].SequenceEqual((ReadOnlySpan<byte>)[0x7F, (byte)'E', (byte)'L', (byte)'F']))
            return ("ELF", "application/x-elf");
        if (data.Length >= 4 && data[..4].SequenceEqual((ReadOnlySpan<byte>)[0x00, (byte)'a', (byte)'s', (byte)'m']))
            return ("WASM", "application/wasm");
        if (data.Length >= 6 && data[..6].SequenceEqual((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
            return ("7Z", "application/x-7z-compressed");
        if (data.Length >= 7 && data[..7].SequenceEqual((ReadOnlySpan<byte>)[(byte)'R', (byte)'a', (byte)'r', (byte)'!', 0x1A, 0x07, 0x00]))
            return ("RAR", "application/vnd.rar");
        if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
            return ("GZIP", "application/gzip");
        if (data.Length >= 4 && data[..4].SequenceEqual((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD]))
            return ("ZSTD", "application/zstd");
        if (data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8))
            return (ext.Length > 1 ? ext[1..].ToUpperInvariant() : "MP4", "video/mp4");
        if (data.Length >= 3 && data[..3].SequenceEqual("ID3"u8))
            return ("MP3", "audio/mpeg");
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WAVE"u8))
            return ("WAV", "audio/wav");
        if (data.Length >= 4 && data[..4].SequenceEqual("fLaC"u8))
            return ("FLAC", "audio/flac");
        if (data.Length >= 4 && data[..4].SequenceEqual("OggS"u8))
            return ("OGG", "audio/ogg");
        if (data.Length >= 4 && data[..4].SequenceEqual("wOF2"u8))
            return ("WOFF2", "font/woff2");
        if (data.Length >= 4 && data[..4].SequenceEqual("OTTO"u8))
            return ("OTF", "font/otf");
        var label = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "BIN";
        return (label, "application/octet-stream");
    }

    private static string FormatLabelForTextExt(string ext) => ext switch
    {
        ".cs" or ".csx" => "C#",
        ".ts" or ".tsx" => "TS",
        ".js" or ".jsx" or ".mjs" or ".cjs" => "JS",
        ".py" => "Python",
        ".json" or ".jsonc" => "JSON",
        ".md" or ".markdown" => "Markdown",
        ".ps1" => "PowerShell",
        ".sh" or ".bash" or ".zsh" => "Shell",
        ".rs" => "Rust",
        ".go" => "Go",
        ".xml" or ".axaml" or ".csproj" or ".props" => "XML",
        ".yaml" or ".yml" => "YAML",
        ".toml" => "TOML",
        ".sql" => "SQL",
        ".csv" => "CSV",
        ".tsv" => "TSV",
        ".diff" or ".patch" => "Diff",
        ".log" => "Log",
        ".txt" => "文本",
        _ => ext.Length > 1 ? ext[1..].ToUpperInvariant() : "文本"
    };

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var count = 1;
        foreach (var ch in text) if (ch == '\n') count++;
        return count;
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB"
    };
}
