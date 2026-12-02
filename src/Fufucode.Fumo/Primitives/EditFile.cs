using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Fufucode.Core.Diagnostics;
using Fufucode.Core.Shell;
namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive EditFile = new(new(new("edit_file",
            "精确替换，成功返回落盘 diff，适配 CRLF/LF。用 old_string/new_string 或批量 edits（二选一）。用相邻原文使锚点唯一，仅全部替换时用 replace_all。批量最多 20 条，均匹配原文件，不得重叠，失败不写盘。",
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
            """), ToolEffect.Write, PathArgument: "path"),
        static (d, c, t) => d.ExecuteEditFileAsync(c, t));

    private async Task<PureToolResult> ExecuteEditFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) || pathElem.GetString() is not { } relPath)
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        if (doc.RootElement.TryGetProperty("edits", out var editsElem))
            return await ExecuteBatchEditAsync(call, editsElem, relPath, ct).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("old_string", out var oldElem) || oldElem.GetString() is not { } oldStr)
            return new PureToolResult(call.Id, false, "缺少必需参数 'old_string'。");

        if (!doc.RootElement.TryGetProperty("new_string", out var newElem) || newElem.GetString() is not { } newStr)
            return new PureToolResult(call.Id, false, "缺少必需参数 'new_string'。");

        var replaceAll = doc.RootElement.TryGetProperty("replace_all", out var repElem) && repElem.ValueKind == JsonValueKind.True;

        var target = ResolveSafePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        if (oldStr.Length == 0)
            return new PureToolResult(call.Id, false, "old_string 不能为空。");

        var decodedFile = TryDecodeEditable(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false));
        if (decodedFile is null)
            return new PureToolResult(call.Id, false,
                $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），为避免损坏文件已拒绝编辑。");
        var (rawContent, fileEncoding) = decodedFile.Value;

        // 换行符按文件真实字节匹配：依次尝试原样 / LF / CRLF 三种候选，选中第一个命中者，
        // 替换时使用同风格的新文本。这样均匀 CRLF、均匀 LF、以及混合换行文件都不会被整体改写。
        var lfOld = oldStr.Replace("\r\n", "\n");
        var lfNew = newStr.Replace("\r\n", "\n");
        var crlfOld = lfOld.Replace("\n", "\r\n");
        var crlfNew = lfNew.Replace("\n", "\r\n");

        string? chosenOld = null;
        string? chosenNew = null;
        foreach (var (candidateOld, candidateNew) in new[]
                 {
                     (oldStr, newStr),
                     (lfOld, lfNew),
                     (crlfOld, crlfNew),
                 })
        {
            if (candidateOld.Length == 0 || !rawContent.Contains(candidateOld, StringComparison.Ordinal)) continue;
            chosenOld = candidateOld;
            chosenNew = candidateNew;
            break;
        }

        if (chosenOld is null)
            return new PureToolResult(call.Id, false, $"在 '{relPath}' 中未找到匹配的 old_string。请使用 read_file 确认最新内容。");

        if (string.Equals(chosenOld, chosenNew, StringComparison.Ordinal))
            return new PureToolResult(call.Id, false, "old_string 与 new_string 完全相同，无需替换。");

        var count = 0;
        var idx = 0;
        while ((idx = rawContent.IndexOf(chosenOld, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += chosenOld.Length;
        }

        if (count > 1 && !replaceAll)
        {
            var lineNumbers = FindLineNumbers(rawContent, chosenOld);
            var lineHint = lineNumbers.Count > 0 ? $"（在第 {string.Join("、", lineNumbers.Take(5))} 行）" : "";
            return new PureToolResult(call.Id, false, $"在 '{relPath}' 中找到 {count} 处匹配{lineHint}。请提供更多上下文行使其唯一，或设置 replace_all: true。");
        }

        var replacedContent = replaceAll
            ? rawContent.Replace(chosenOld, chosenNew!, StringComparison.Ordinal)
            : ReplaceFirst(rawContent, chosenOld, chosenNew!);
        if (ValidateStructuredText(target, replacedContent) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        FileChangeJournal.Capture(call.Id, target);
        await WriteAllTextAtomicAsync(target, replacedContent, fileEncoding, ct).ConfigureAwait(false);

        var preview = BuildEditPreview(rawContent, chosenOld, chosenNew!);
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
                oldElem.GetString() is not { Length: > 0 } oldStr)
                return new PureToolResult(call.Id, false, $"edits[{index}] 缺少非空 old_string。");
            if (!edit.TryGetProperty("new_string", out var newElem) ||
                newElem.GetString() is not { } newStr)
                return new PureToolResult(call.Id, false, $"edits[{index}] 缺少 new_string。");
            var replaceAll = edit.TryGetProperty("replace_all", out var repElem) &&
                             repElem.ValueKind == JsonValueKind.True;
            edits.Add((index++, oldStr, newStr, replaceAll));
        }

        var target = ResolveSafePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);
        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        var decodedFile = TryDecodeEditable(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false));
        if (decodedFile is null)
            return new PureToolResult(call.Id, false,
                $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），为避免损坏文件已拒绝编辑。");
        var (rawContent, fileEncoding) = decodedFile.Value;

        var ranges = new List<(int Start, int Length, string NewText, int EditIndex)>();
        var applied = new List<(string Old, string New)>();
        foreach (var edit in edits)
        {
            var lfOld = edit.Old.Replace("\r\n", "\n");
            var lfNew = edit.New.Replace("\r\n", "\n");
            var crlfOld = lfOld.Replace("\n", "\r\n");
            var crlfNew = lfNew.Replace("\n", "\r\n");

            string? chosenOld = null;
            string? chosenNew = null;
            foreach (var (candidateOld, candidateNew) in new[]
                     {
                         (edit.Old, edit.New),
                         (lfOld, lfNew),
                         (crlfOld, crlfNew),
                     })
            {
                if (candidateOld.Length == 0 ||
                    !rawContent.Contains(candidateOld, StringComparison.Ordinal)) continue;
                chosenOld = candidateOld;
                chosenNew = candidateNew;
                break;
            }

            if (chosenOld is null)
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 在 '{relPath}' 中未找到匹配的 old_string。请使用 read_file 确认最新内容。");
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
                var lineNumbers = FindLineNumbers(rawContent, chosenOld);
                var lineHint = lineNumbers.Count > 0
                    ? $"（在第 {string.Join("、", lineNumbers.Take(5))} 行）"
                    : "";
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 在 '{relPath}' 中找到 {starts.Count} 处匹配{lineHint}。" +
                    "请提供更多上下文行使其唯一，或设置 replace_all: true。");
            }

            foreach (var start in starts)
                ranges.Add((start, chosenOld.Length, chosenNew!, edit.Index));
            applied.Add((chosenOld, chosenNew!));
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

        FileChangeJournal.Capture(call.Id, target);
        await WriteAllTextAtomicAsync(target, replacedContent, fileEncoding, ct).ConfigureAwait(false);

        var preview = new StringBuilder();
        foreach (var (oldText, newText) in applied.Take(3))
        {
            var item = BuildEditPreview(rawContent, oldText, newText);
            if (item.Length > 0) preview.AppendLine().Append(item);
        }

        var message = $"已成功更新 '{relPath}'（{edits.Count} 条编辑，共替换 {ranges.Count} 处）。";
        if (preview.Length > 0) message += "\n" + preview.ToString().Trim();
        return new PureToolResult(call.Id, true, message);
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

    private static string BuildEditPreview(string original, string oldStr, string newStr)
    {
        var pos = original.IndexOf(oldStr, StringComparison.Ordinal);
        if (pos < 0) return string.Empty;

        var lineNo = 1;
        for (var i = 0; i < pos; i++) if (original[i] == '\n') lineNo++;

        var oldLines = oldStr.Replace("\r\n", "\n").Split('\n');
        var newLines = newStr.Replace("\r\n", "\n").Split('\n');

        var sb = new StringBuilder();
        sb.AppendLine($"@@ 第 {lineNo} 行附近变更 @@");
        foreach (var line in oldLines.Take(5)) sb.AppendLine($"- {line}");
        if (oldLines.Length > 5) sb.AppendLine($"- ... (其余 {oldLines.Length - 5} 行)");
        foreach (var line in newLines.Take(5)) sb.AppendLine($"+ {line}");
        if (newLines.Length > 5) sb.AppendLine($"+ ... (其余 {newLines.Length - 5} 行)");
        return sb.ToString().TrimEnd();
    }

    private static string ReplaceFirst(string text, string search, string replace)
    {
        var pos = text.IndexOf(search, StringComparison.Ordinal);
        if (pos < 0) return text;
        return text[..pos] + replace + text[(pos + search.Length)..];
    }
}
