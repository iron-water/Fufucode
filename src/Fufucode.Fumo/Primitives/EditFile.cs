using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private const int EditFileMaxResultChars = 32 * 1024;
    private const int MaxPreviewLineChars = 500;
    private const int MaxPreviewChangedLines = 8;
    private const int PreviewContextLines = 2;
    private static readonly Regex ReadLinePrefixRegex = new(@"^[ ]*\d+\t", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Primitive EditFile = new(new(new("edit_file",
            "精确替换，成功返回落盘 diff，适配 CRLF/LF。用 old_string/new_string 或批量 edits（二选一）。用相邻原文使锚点唯一，不要包含 read_file 分页输出的 '行号\\t' 前缀；仅全部替换时用 replace_all。批量最多 20 条，均匹配原文件，不得重叠，失败不写盘。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "old_string": { "type": "string" },
                    "new_string": { "type": "string" },
                    "replace_all": { "type": "boolean" },
                    "edits": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "old_string": { "type": "string" },
                                "new_string": { "type": "string" },
                                "replace_all": { "type": "boolean" }
                            },
                            "required": ["old_string", "new_string"]
                        }
                    }
                },
                "required": ["path"]
            }
            """), ToolEffect.Write, PathArgument: "path") { MaxResultChars = EditFileMaxResultChars },
        static (d, c, t) => d.ExecuteEditFileAsync(c, t));

    private async Task<PureToolResult> ExecuteEditFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) ||
            pathElem.ValueKind != JsonValueKind.String ||
            pathElem.GetString() is not { } relPath ||
            string.IsNullOrWhiteSpace(relPath))
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        var hasEdits = doc.RootElement.TryGetProperty("edits", out var editsElem) &&
                       editsElem.ValueKind != JsonValueKind.Null;
        var hasOld = doc.RootElement.TryGetProperty("old_string", out var oldElem) &&
                     oldElem.ValueKind != JsonValueKind.Null;
        var hasNew = doc.RootElement.TryGetProperty("new_string", out var newElem) &&
                     newElem.ValueKind != JsonValueKind.Null;

        if (hasEdits && (hasOld || hasNew))
            return new PureToolResult(call.Id, false, "old_string/new_string 与 edits 不能同时提供，请二选一。");

        if (hasEdits)
            return await ExecuteBatchEditAsync(call, editsElem, relPath, ct).ConfigureAwait(false);

        if (!hasOld || oldElem.ValueKind != JsonValueKind.String || oldElem.GetString() is not { } oldStr)
            return new PureToolResult(call.Id, false, "缺少必需参数 'old_string'。");

        if (!hasNew || newElem.ValueKind != JsonValueKind.String || newElem.GetString() is not { } newStr)
            return new PureToolResult(call.Id, false, "缺少必需参数 'new_string'。");

        var replaceAll = doc.RootElement.TryGetProperty("replace_all", out var repElem) && repElem.ValueKind == JsonValueKind.True;

        var target = ResolveWritablePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (Directory.Exists(target))
            return new PureToolResult(call.Id, false, $"'{relPath}' 是目录，不能用 edit_file 编辑。");
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        if (oldStr.Length == 0)
            return new PureToolResult(call.Id, false, "old_string 不能为空。");

        var loaded = await LoadEditableFileAsync(call.Id, target, relPath, ct).ConfigureAwait(false);
        if (loaded.Error is { } loadError) return loadError;
        var (rawContent, fileEncoding) = (loaded.Content!, loaded.Encoding!);

        if (rawContent.Length == 0)
            return new PureToolResult(call.Id, false, $"文件 '{relPath}' 为空，无法匹配 old_string；请改用 write_file 写入内容。");

        var uniformEol = DetectUniformLineEnding(rawContent);
        var (chosenOld, chosenNew) = ResolveAnchor(rawContent, uniformEol, oldStr, newStr);
        if (chosenOld is null)
            return new PureToolResult(call.Id, false, BuildNoMatchMessage(rawContent, relPath, oldStr));

        if (string.Equals(chosenOld, chosenNew, StringComparison.Ordinal))
            return new PureToolResult(call.Id, false, "old_string 与 new_string 完全相同，无需替换。");

        var lineNumbers = FindLineNumbers(rawContent, chosenOld);
        var count = lineNumbers.Count;

        if (count > 1 && !replaceAll)
        {
            var distinctLines = lineNumbers.Distinct().Take(5).ToArray();
            var lineHint = distinctLines.Length > 0 ? $"（在第 {string.Join("、", distinctLines)} 行）" : "";
            return new PureToolResult(call.Id, false, $"在 '{relPath}' 中找到 {count} 处匹配{lineHint}。请提供更多上下文行使其唯一，或设置 replace_all: true。");
        }

        var replacedContent = replaceAll
            ? rawContent.Replace(chosenOld, chosenNew!, StringComparison.Ordinal)
            : ReplaceFirst(rawContent, chosenOld, chosenNew!);
        if (ValidateStructuredText(target, replacedContent) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        await WriteAllTextAtomicAsync(target, replacedContent, fileEncoding, ct).ConfigureAwait(false);

        var preview = BuildEditPreview(rawContent, chosenOld, chosenNew!, replaceAll ? lineNumbers : null);
        var msg = $"已成功更新 '{relPath}'（替换了 {count} 处）。";
        if (!string.IsNullOrEmpty(preview)) msg += $"\n{preview}";
        return new PureToolResult(call.Id, true, msg);
    }

    private async Task<PureToolResult> ExecuteBatchEditAsync(PureToolCall call, JsonElement editsElem,
        string relPath, CancellationToken ct)
    {
        if (editsElem.ValueKind != JsonValueKind.Array || editsElem.GetArrayLength() == 0)
            return new PureToolResult(call.Id, false, "edits 必须是非空数组。");
        if (editsElem.GetArrayLength() > 20)
            return new PureToolResult(call.Id, false, "单次最多提交 20 条编辑。");

        var edits = new List<(int Index, string Old, string New, bool ReplaceAll)>();
        var index = 0;
        foreach (var edit in editsElem.EnumerateArray())
        {
            if (edit.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, $"edits[{index}] 必须是对象。");
            if (!edit.TryGetProperty("old_string", out var oldElem) ||
                oldElem.ValueKind != JsonValueKind.String ||
                oldElem.GetString() is not { Length: > 0 } oldStr)
                return new PureToolResult(call.Id, false, $"edits[{index}] 缺少非空 old_string。");
            if (!edit.TryGetProperty("new_string", out var newElem) ||
                newElem.ValueKind != JsonValueKind.String ||
                newElem.GetString() is not { } newStr)
                return new PureToolResult(call.Id, false, $"edits[{index}] 缺少 new_string。");
            var replaceAll = edit.TryGetProperty("replace_all", out var repElem) &&
                             repElem.ValueKind == JsonValueKind.True;
            edits.Add((index++, oldStr, newStr, replaceAll));
        }

        var target = ResolveWritablePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);
        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (Directory.Exists(target))
            return new PureToolResult(call.Id, false, $"'{relPath}' 是目录，不能用 edit_file 编辑。");
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        var loaded = await LoadEditableFileAsync(call.Id, target, relPath, ct).ConfigureAwait(false);
        if (loaded.Error is { } loadError) return loadError;
        var (rawContent, fileEncoding) = (loaded.Content!, loaded.Encoding!);

        if (rawContent.Length == 0)
            return new PureToolResult(call.Id, false, $"文件 '{relPath}' 为空，无法匹配 old_string；请改用 write_file 写入内容。");

        var uniformEol = DetectUniformLineEnding(rawContent);
        var ranges = new List<(int Start, int Length, string NewText, int EditIndex)>();
        var applied = new List<(string Old, string New, List<int>? Lines)>();
        foreach (var edit in edits)
        {
            var (chosenOld, chosenNew) = ResolveAnchor(rawContent, uniformEol, edit.Old, edit.New);
            if (chosenOld is null)
                return new PureToolResult(call.Id, false, BuildNoMatchMessage(rawContent, relPath, edit.Old, $"edits[{edit.Index}] "));
            if (string.Equals(chosenOld, chosenNew, StringComparison.Ordinal))
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 的 old_string 与 new_string 完全相同，无需替换。");

            var starts = new List<int>();
            var cursor = 0;
            while ((cursor = rawContent.IndexOf(chosenOld, cursor, StringComparison.Ordinal)) >= 0)
            {
                starts.Add(cursor);
                cursor += chosenOld.Length;
            }

            if (starts.Count > 1 && !edit.ReplaceAll)
            {
                var lineNumbers = FindLineNumbers(rawContent, chosenOld).Distinct().Take(5).ToArray();
                var lineHint = lineNumbers.Length > 0
                    ? $"（在第 {string.Join("、", lineNumbers)} 行）"
                    : "";
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 在 '{relPath}' 中找到 {starts.Count} 处匹配{lineHint}。" +
                    "请提供更多上下文行使其唯一，或设置 replace_all: true。");
            }

            foreach (var start in starts)
                ranges.Add((start, chosenOld.Length, chosenNew!, edit.Index));
            applied.Add((chosenOld, chosenNew!, edit.ReplaceAll && starts.Count > 1 ? FindLineNumbers(rawContent, chosenOld) : null));
        }

        var ordered = ranges.OrderBy(range => range.Start).ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].Start < ordered[i - 1].Start + ordered[i - 1].Length)
                return new PureToolResult(call.Id, false,
                    $"edits[{ordered[i - 1].EditIndex}] 与 edits[{ordered[i].EditIndex}] 的替换范围重叠，" +
                    "请拆成互不重叠的编辑。");
        }

        long replacedLength = rawContent.Length;
        foreach (var range in ordered)
            replacedLength += (long)range.NewText.Length - range.Length;
        if (replacedLength > int.MaxValue)
            return new PureToolResult(call.Id, false,
                $"编辑结果将超过 {int.MaxValue} 个字符，已拒绝以免截断 '{relPath}'。");

        var replacement = new StringBuilder((int)replacedLength);
        var copiedThrough = 0;
        foreach (var range in ordered)
        {
            replacement.Append(rawContent, copiedThrough, range.Start - copiedThrough);
            replacement.Append(range.NewText);
            copiedThrough = range.Start + range.Length;
        }
        replacement.Append(rawContent, copiedThrough, rawContent.Length - copiedThrough);
        var replacedContent = replacement.ToString();

        if (ValidateStructuredText(target, replacedContent) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        await WriteAllTextAtomicAsync(target, replacedContent, fileEncoding, ct).ConfigureAwait(false);

        var preview = new StringBuilder();
        foreach (var (oldText, newText, lines) in applied.Take(3))
        {
            var item = BuildEditPreview(rawContent, oldText, newText, lines);
            if (item.Length > 0) preview.AppendLine().Append(item);
        }
        if (applied.Count > 3)
            preview.AppendLine().Append($"... (其余 {applied.Count - 3} 条编辑已省略预览)");

        var message = $"已成功更新 '{relPath}'（{edits.Count} 条编辑，共替换 {ranges.Count} 处）。";
        if (preview.Length > 0) message += "\n" + preview.ToString().Trim();
        return new PureToolResult(call.Id, true, message);
    }

    private async Task<(string? Content, Encoding? Encoding, PureToolResult? Error)> LoadEditableFileAsync(
        string callId, string target, string relPath, CancellationToken ct)
    {
        if (CheckEditObservationUnread(target, relPath) is { } unread)
            return (null, null, new PureToolResult(callId, false, unread));

        var (bytes, tooLarge) = await ReadFileBytesBoundedAsync(target, MaxEditableFileBytes, ct).ConfigureAwait(false);
        if (tooLarge || bytes is null)
            return (null, null, new PureToolResult(callId, false,
                $"文件 '{relPath}' 超过 edit_file 上限（{MaxEditableFileBytes / 1024 / 1024} MiB），请改用 run_command 处理。"));

        if (CheckObservationStale(target, relPath, bytes, "编辑") is { } stale)
            return (null, null, new PureToolResult(callId, false, stale));

        var decoded = TryDecodeEditable(bytes);
        if (decoded is null)
        {
            var reason = !HasWideBom(bytes) && bytes.AsSpan().Contains((byte)0)
                ? $"'{relPath}' 包含 NUL 字节，疑似二进制文件，已拒绝编辑。"
                : $"'{relPath}' 不是 UTF-8/UTF-16/UTF-32 文本（可能是 GBK/ANSI 编码），为避免损坏文件已拒绝编辑。";
            return (null, null, new PureToolResult(callId, false, reason));
        }

        return (decoded.Value.Text, decoded.Value.Encoding, null);
    }

    private static string? DetectUniformLineEnding(string text)
    {
        var hasCrlf = false;
        var hasBareLf = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') hasCrlf = true;
            else hasBareLf = true;
            if (hasCrlf && hasBareLf) return null;
        }
        return hasCrlf ? "\r\n" : hasBareLf ? "\n" : null;
    }

    /// <summary>
    /// 换行符按文件真实字节匹配：依次尝试原样 / LF / CRLF 三种候选，选中第一个命中者，
    /// 替换时使用同风格的新文本；若单行锚点替换为多行文本且原文件换行风格一致，则沿用原文件风格。
    /// </summary>
    private static (string? Old, string? New) ResolveAnchor(string rawContent, string? uniformEol, string oldStr, string newStr)
    {
        var lfOld = oldStr.Replace("\r\n", "\n");
        var lfNew = newStr.Replace("\r\n", "\n");
        var crlfOld = lfOld.Replace("\n", "\r\n");
        var crlfNew = lfNew.Replace("\n", "\r\n");

        foreach (var (candidateOld, candidateNew) in new[]
                 {
                     (oldStr, newStr),
                     (lfOld, lfNew),
                     (crlfOld, crlfNew),
                 })
        {
            if (candidateOld.Length == 0 || !rawContent.Contains(candidateOld, StringComparison.Ordinal)) continue;
            var adaptedNew = candidateNew;
            if (uniformEol is not null &&
                !candidateOld.Contains('\n') && !candidateOld.Contains('\r') &&
                adaptedNew.Contains('\n'))
            {
                adaptedNew = adaptedNew.Replace("\r\n", "\n").Replace("\n", uniformEol);
            }
            return (candidateOld, adaptedNew);
        }
        return (null, null);
    }

    private static string BuildNoMatchMessage(string rawContent, string relPath, string oldStr, string? prefix = null)
    {
        var head = prefix ?? string.Empty;
        if (TryStripReadLinePrefixes(oldStr, out var stripped, out var hadFooter) &&
            ResolveAnchor(rawContent, null, stripped, string.Empty).Old is not null)
        {
            var extra = hadFooter ? "及续读提示行" : string.Empty;
            return $"{head}在 '{relPath}' 中未找到匹配的 old_string。检测到 old_string 包含类似 read_file 分页输出的 '行号\\t' 前缀{extra}（去掉后可命中原文），请剥离后重试。";
        }
        if (FindTrimmedLineMatch(rawContent, oldStr) is { } nearLine)
        {
            return $"{head}在 '{relPath}' 中未找到匹配的 old_string（第 {nearLine} 行附近存在缩进或行尾空白不同的相似内容）。请使用 read_file 确认最新内容。";
        }
        return $"{head}在 '{relPath}' 中未找到匹配的 old_string。请使用 read_file 确认最新内容。";
    }

    private static bool IsReadFileFooterLine(string line) =>
        line.StartsWith("[已读取至第 ", StringComparison.Ordinal) ||
        line.StartsWith("[本页已达输出上限", StringComparison.Ordinal) ||
        line.StartsWith("[选区输出已达上限", StringComparison.Ordinal) ||
        line.StartsWith("[文件共 ", StringComparison.Ordinal) ||
        line.StartsWith("[文件较长，已按行截断", StringComparison.Ordinal);

    private static bool TryStripReadLinePrefixes(string text, out string stripped, out bool hadFooter)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        hadFooter = false;
        while (lines.Count > 0)
        {
            var last = lines[^1];
            if (IsReadFileFooterLine(last))
            {
                lines.RemoveAt(lines.Count - 1);
                hadFooter = true;
                while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
                continue;
            }
            break;
        }
        var strippedCount = 0;
        var nonEmptyCount = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) continue;
            nonEmptyCount++;
            var match = ReadLinePrefixRegex.Match(lines[i]);
            if (match.Success)
            {
                lines[i] = lines[i][match.Length..];
                strippedCount++;
            }
        }
        if (strippedCount == 0 || nonEmptyCount == 0)
        {
            stripped = string.Empty;
            return false;
        }
        stripped = string.Join('\n', lines);
        return stripped.Length > 0;
    }

    private static int? FindTrimmedLineMatch(string rawContent, string oldStr)
    {
        var needleLines = oldStr.Replace("\r\n", "\n").Split('\n');
        if (needleLines.Length is 0 or > 200) return null;
        var trimmedNeedle = new string[needleLines.Length];
        var hasContent = false;
        for (var i = 0; i < needleLines.Length; i++)
        {
            trimmedNeedle[i] = needleLines[i].Trim();
            if (trimmedNeedle[i].Length > 0) hasContent = true;
        }
        if (!hasContent) return null;

        var hayLines = rawContent.Replace("\r\n", "\n").Split('\n');
        var limit = hayLines.Length - trimmedNeedle.Length;
        for (var i = 0; i <= limit; i++)
        {
            if (!string.Equals(hayLines[i].Trim(), trimmedNeedle[0], StringComparison.Ordinal)) continue;
            var allMatch = true;
            for (var j = 1; j < trimmedNeedle.Length; j++)
            {
                if (!string.Equals(hayLines[i + j].Trim(), trimmedNeedle[j], StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch) return i + 1;
        }
        return null;
    }

    private static List<int> FindLineNumbers(string text, string pattern)
    {
        var lines = new List<int>();
        var lineNo = 1;
        var idx = 0;
        var textLen = text.Length;
        var patLen = Math.Max(1, pattern.Length);
        while (idx < textLen)
        {
            var matchIdx = text.IndexOf(pattern, idx, StringComparison.Ordinal);
            if (matchIdx < 0) break;
            while (idx < matchIdx)
            {
                if (text[idx] == '\n') lineNo++;
                idx++;
            }
            lines.Add(lineNo);
            idx += patLen;
        }
        return lines;
    }

    private static string BuildEditPreview(string original, string oldStr, string newStr, IReadOnlyList<int>? allLines = null)
    {
        var pos = original.IndexOf(oldStr, StringComparison.Ordinal);
        if (pos < 0) return string.Empty;

        var baseLineNo = 1;
        for (var i = 0; i < pos; i++) if (original[i] == '\n') baseLineNo++;

        var oldLines = oldStr.Replace("\r\n", "\n").Split('\n');
        var newLines = newStr.Replace("\r\n", "\n").Split('\n');

        // 剥离首尾完全相同的上下文行，避免长锚点把真正的变更挤到省略号后面。
        var commonPrefix = 0;
        var minLen = Math.Min(oldLines.Length, newLines.Length);
        while (commonPrefix < minLen && string.Equals(oldLines[commonPrefix], newLines[commonPrefix], StringComparison.Ordinal))
            commonPrefix++;

        var commonSuffix = 0;
        while (commonSuffix < minLen - commonPrefix &&
               string.Equals(oldLines[oldLines.Length - 1 - commonSuffix], newLines[newLines.Length - 1 - commonSuffix], StringComparison.Ordinal))
            commonSuffix++;

        var contextStart = Math.Max(0, commonPrefix - PreviewContextLines);
        var oldChangedCount = oldLines.Length - commonPrefix - commonSuffix;
        var newChangedCount = newLines.Length - commonPrefix - commonSuffix;
        var trailingContext = Math.Min(commonSuffix, PreviewContextLines);
        var headerLine = baseLineNo + commonPrefix;

        var multiNote = string.Empty;
        if (allLines is { Count: > 1 })
        {
            var distinct = allLines.Distinct().ToArray();
            multiNote = $"（共 {allLines.Count} 处，位于第 {string.Join("、", distinct.Take(5))}{(distinct.Length > 5 ? "…" : "")} 行）";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"@@ 第 {headerLine} 行附近变更{multiNote} @@");
        for (var i = contextStart; i < commonPrefix; i++)
            sb.AppendLine($"  {ClipPreviewLine(oldLines[i])}");
        for (var i = 0; i < Math.Min(oldChangedCount, MaxPreviewChangedLines); i++)
            sb.AppendLine($"- {ClipPreviewLine(oldLines[commonPrefix + i])}");
        if (oldChangedCount > MaxPreviewChangedLines)
            sb.AppendLine($"- ... (其余 {oldChangedCount - MaxPreviewChangedLines} 行)");
        for (var i = 0; i < Math.Min(newChangedCount, MaxPreviewChangedLines); i++)
            sb.AppendLine($"+ {ClipPreviewLine(newLines[commonPrefix + i])}");
        if (newChangedCount > MaxPreviewChangedLines)
            sb.AppendLine($"+ ... (其余 {newChangedCount - MaxPreviewChangedLines} 行)");
        for (var i = 0; i < trailingContext; i++)
            sb.AppendLine($"  {ClipPreviewLine(oldLines[oldLines.Length - commonSuffix + i])}");
        return sb.ToString().TrimEnd();
    }

    private static string ClipPreviewLine(string line) =>
        line.Length <= MaxPreviewLineChars
            ? line
            : line[..SafeSliceLength(line, MaxPreviewLineChars)] + $" …[共 {line.Length} 字符]";

    private static string ReplaceFirst(string text, string search, string replace)
    {
        var pos = text.IndexOf(search, StringComparison.Ordinal);
        if (pos < 0) return text;
        return text[..pos] + replace + text[(pos + search.Length)..];
    }
}
