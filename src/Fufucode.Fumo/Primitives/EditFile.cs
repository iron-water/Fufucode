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
    private const int EditFileMaxResultChars = 100 * 1024;
    private const int MaxDiffPreviewChars = 48 * 1024;
    private const int MaxPreviewLineChars = 2000;
    private const int MaxPreviewChangedLines = 80;
    private const int PreviewContextLines = 2;
    private const int MaxBatchAggregatedErrors = 5;
    private static readonly Regex ReadLinePrefixRegex = new(@"^[ ]*\d+\t", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Primitive EditFile = new(new(new("edit_file",
            "精准替换或批量修改（成功返回落盘 diff）。支持单处 old_string/new_string、单文件无限条 edits[]、按 start_line/end_line 行范围直接替换、regex: true 正则替换（支持 $1 捕获组）以及多文件 files[] 原子批改；字面匹配失败时自动容错行尾空白、Unicode 标点空格与全块统一缩进平移，支持非 UTF-8 编码与符号链接保留。不要包含 read_file 的 '行号\\t' 前缀；全文件多处一致替换可用 replace_all。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "old_string": { "type": "string" },
                    "new_string": { "type": "string" },
                    "replace_all": { "type": "boolean" },
                    "regex": { "type": "boolean" },
                    "start_line": { "type": "integer", "description": "起始行（1 起，含）；省略 old_string 时可直接按行范围替换" },
                    "end_line": { "type": "integer", "description": "结束行（1 起，含）" },
                    "edits": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "old_string": { "type": "string" },
                                "new_string": { "type": "string" },
                                "replace_all": { "type": "boolean" },
                                "regex": { "type": "boolean" },
                                "start_line": { "type": "integer" },
                                "end_line": { "type": "integer" }
                            },
                            "required": ["new_string"]
                        }
                    },
                    "files": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "path": { "type": "string" },
                                "old_string": { "type": "string" },
                                "new_string": { "type": "string" },
                                "replace_all": { "type": "boolean" },
                                "regex": { "type": "boolean" },
                                "start_line": { "type": "integer" },
                                "end_line": { "type": "integer" },
                                "edits": {
                                    "type": "array",
                                    "items": {
                                        "type": "object",
                                        "properties": {
                                            "old_string": { "type": "string" },
                                            "new_string": { "type": "string" },
                                            "replace_all": { "type": "boolean" },
                                            "regex": { "type": "boolean" },
                                            "start_line": { "type": "integer" },
                                            "end_line": { "type": "integer" }
                                        },
                                        "required": ["new_string"]
                                    }
                                }
                            },
                            "required": ["path"]
                        }
                    }
                }
            }
            """), ToolEffect.Write, PathArgument: "path")
    {
        MaxResultChars = EditFileMaxResultChars,
        CustomClaims = BuildEditFileClaims,
    },
        static (d, c, t) => d.ExecuteEditFileAsync(c, t));

    private static IReadOnlyList<ResourceClaim> BuildEditFileClaims(PureToolCall call, string root)
        => BuildMultiOrSingleWriteClaims(call, root, allowFilesArray: true);

    private sealed record EditOpSpec(
        int Index,
        string? OldString,
        string NewString,
        bool ReplaceAll,
        bool Regex,
        EditLineScope Scope,
        string Prefix,
        bool IsFromBatch);

    private sealed record FileEditRequest(
        string RelPath,
        string Target,
        string WriteTarget,
        IReadOnlyList<EditOpSpec> Operations,
        bool IsBatchArray,
        string Prefix);

    private sealed class StagedEditableBuffer(string relPath, string target, string writeTarget, string rawContent, Encoding encoding)
    {
        public string RelPath { get; } = relPath;
        public string Target { get; } = target;
        public string WriteTarget { get; } = writeTarget;
        public string RawContent { get; set; } = rawContent;
        public Encoding OriginalEncoding { get; } = encoding;
        public string? UniformEol { get; set; } = DetectUniformLineEnding(rawContent);
        public LineSpan[] Lines { get; set; } = BuildLineIndex(rawContent);
        public string? NormalizedRawCache;
        public bool Dirty { get; set; }

        public void RefreshDerived()
        {
            UniformEol = DetectUniformLineEnding(RawContent);
            Lines = BuildLineIndex(RawContent);
            NormalizedRawCache = null;
        }
    }

    private async Task<PureToolResult> ExecuteEditFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

        var hasFiles = root.TryGetProperty("files", out var filesElem) && filesElem.ValueKind != JsonValueKind.Null;
        var requests = new List<FileEditRequest>();

        if (hasFiles)
        {
            if (HasAnyNonNullProperty(root, "path", "old_string", "new_string", "edits", "replace_all", "regex", "start_line", "end_line"))
                return new PureToolResult(call.Id, false, "files 与 path/old_string/new_string/edits 不能同时提供，请二选一。");
            if (filesElem.ValueKind != JsonValueKind.Array || filesElem.GetArrayLength() == 0)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");

            var fIndex = 0;
            foreach (var fileElem in filesElem.EnumerateArray())
            {
                if (fileElem.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"files[{fIndex}] 必须是对象。");
                if (!TryParseFileEditRequest(call.Id, fileElem, $"files[{fIndex}].", out var req, out var parseErr))
                    return parseErr!;
                requests.Add(req!);
                fIndex++;
            }
        }
        else
        {
            if (!TryParseFileEditRequest(call.Id, root, string.Empty, out var singleReq, out var parseErr))
                return parseErr!;
            requests.Add(singleReq!);
        }

        return await ExecuteEditRequestsAsync(call.Id, requests, ct).ConfigureAwait(false);
    }

    private static bool HasAnyNonNullProperty(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind != JsonValueKind.Null)
                return true;
        }
        return false;
    }

    private bool TryParseFileEditRequest(
        string callId, JsonElement obj, string prefix,
        out FileEditRequest? request, out PureToolResult? error)
    {
        request = null;
        error = null;

        if (!obj.TryGetProperty("path", out var pathElem) ||
            pathElem.ValueKind != JsonValueKind.String ||
            pathElem.GetString() is not { } relPath ||
            string.IsNullOrWhiteSpace(relPath))
        {
            error = new PureToolResult(callId, false, $"{prefix}缺少必需参数 'path'。");
            return false;
        }

        if (!TryParseLineScope(obj, default, prefix, out var defaultScope, out var scopeErr))
        {
            error = new PureToolResult(callId, false, scopeErr!);
            return false;
        }

        var hasEdits = obj.TryGetProperty("edits", out var editsElem) && editsElem.ValueKind != JsonValueKind.Null;
        var hasOld = obj.TryGetProperty("old_string", out var oldElem) && oldElem.ValueKind != JsonValueKind.Null;
        var hasNew = obj.TryGetProperty("new_string", out var newElem) && newElem.ValueKind != JsonValueKind.Null;
        var hasTopRegex = obj.TryGetProperty("regex", out var topRegexElem) && topRegexElem.ValueKind != JsonValueKind.Null;

        if (hasEdits && (hasOld || hasNew || hasTopRegex))
        {
            error = new PureToolResult(callId, false, $"{prefix}old_string/new_string 与 edits 不能同时提供，请二选一。");
            return false;
        }

        var ops = new List<EditOpSpec>();
        if (hasEdits)
        {
            if (editsElem.ValueKind != JsonValueKind.Array || editsElem.GetArrayLength() == 0)
            {
                error = new PureToolResult(callId, false, $"{prefix}edits 必须是非空数组。");
                return false;
            }
            var index = 0;
            foreach (var edit in editsElem.EnumerateArray())
            {
                var itemPrefix = $"{prefix}edits[{index}] ";
                if (edit.ValueKind != JsonValueKind.Object)
                {
                    error = new PureToolResult(callId, false, $"{prefix}edits[{index}] 必须是对象。");
                    return false;
                }
                if (!TryParseSingleOp(callId, edit, defaultScope, itemPrefix, index, isFromBatch: true, out var op, out error))
                    return false;
                ops.Add(op!);
                index++;
            }
        }
        else
        {
            if (!TryParseSingleOp(callId, obj, defaultScope, prefix, 0, isFromBatch: false, out var singleOp, out error))
                return false;
            ops.Add(singleOp!);
        }

        var target = ResolveWritablePath(relPath, out var pathErr);
        if (target is null)
        {
            error = new PureToolResult(callId, false, string.IsNullOrEmpty(prefix) ? pathErr : $"{prefix}{pathErr}");
            return false;
        }

        request = new FileEditRequest(relPath, target, ResolveWriteTarget(target), ops, hasEdits, prefix);
        return true;
    }

    private static bool TryParseSingleOp(
        string callId, JsonElement obj, EditLineScope fallbackScope, string prefix, int index, bool isFromBatch,
        out EditOpSpec? op, out PureToolResult? error)
    {
        op = null;
        error = null;

        if (!TryParseLineScope(obj, fallbackScope, prefix, out var scope, out var scopeErr))
        {
            error = new PureToolResult(callId, false, scopeErr!);
            return false;
        }

        var hasOld = obj.TryGetProperty("old_string", out var oldElem) && oldElem.ValueKind != JsonValueKind.Null;
        string? oldStr = null;
        if (hasOld)
        {
            if (oldElem.ValueKind != JsonValueKind.String || oldElem.GetString() is not { } os)
            {
                error = new PureToolResult(callId, false, $"{prefix}参数 'old_string' 必须是字符串。");
                return false;
            }
            oldStr = os;
        }
        else if (!scope.HasBounds)
        {
            error = new PureToolResult(callId, false, $"{prefix}缺少必需参数 'old_string'（或指定 start_line/end_line 按行范围替换）。");
            return false;
        }

        if (!obj.TryGetProperty("new_string", out var newElem) ||
            newElem.ValueKind != JsonValueKind.String ||
            newElem.GetString() is not { } newStr)
        {
            error = new PureToolResult(callId, false, $"{prefix}缺少必需参数 'new_string'。");
            return false;
        }

        var replaceAll = obj.TryGetProperty("replace_all", out var repElem) && repElem.ValueKind == JsonValueKind.True;
        var regex = obj.TryGetProperty("regex", out var regElem) && regElem.ValueKind == JsonValueKind.True;
        if (regex && oldStr is null)
        {
            error = new PureToolResult(callId, false, $"{prefix}启用 regex 时必须提供 old_string 匹配模式。");
            return false;
        }

        op = new EditOpSpec(index, oldStr, newStr, replaceAll, regex, scope, prefix, isFromBatch);
        return true;
    }

    private async Task<PureToolResult> ExecuteEditRequestsAsync(
        string callId, IReadOnlyList<FileEditRequest> requests, CancellationToken ct)
    {
        using var pathLease = await AcquirePathsAsync(requests.Select(r => r.Target), ct).ConfigureAwait(false);

        // 先全量预检与读取，确保任一文件失败时不写任何文件。
        var buffers = new Dictionary<string, StagedEditableBuffer>(PathComparer);
        foreach (var req in requests)
        {
            if (CheckTargetWritableKind(req.WriteTarget, req.RelPath, "编辑") is { } kindErr)
                return new PureToolResult(callId, false, $"{req.Prefix}{kindErr}");
            if (!File.Exists(req.WriteTarget))
                return new PureToolResult(callId, false, $"{req.Prefix}文件不存在：'{req.RelPath}'。");
            if (SecurityEvaluator?.FileAction(req.Target, "write") == Security.SecurityAction.Deny ||
                (!string.Equals(req.WriteTarget, req.Target, PathComparison) &&
                 SecurityEvaluator?.FileAction(req.WriteTarget, "write") == Security.SecurityAction.Deny))
                return new PureToolResult(callId, false, $"{req.Prefix}访问被拒绝：安全策略禁止编辑 '{req.RelPath}'。");

            if (!buffers.ContainsKey(req.WriteTarget))
            {
                var loaded = await LoadEditableFileAsync(callId, req.Target, req.WriteTarget, req.RelPath, ct).ConfigureAwait(false);
                if (loaded.Error is { } loadErr) return loadErr;
                buffers[req.WriteTarget] = new StagedEditableBuffer(req.RelPath, req.Target, req.WriteTarget, loaded.Content!, loaded.Encoding!);
            }
        }

        var allErrors = new List<string>();
        var totalSuppressedErrors = 0;
        var fileSummaries = new List<(string RelPath, int ReplacedCount, List<string> Previews, int OmittedPreviews, bool FilledEmpty)>(requests.Count);

        void AddError(string message)
        {
            if (allErrors.Count < MaxBatchAggregatedErrors) allErrors.Add(message);
            else totalSuppressedErrors++;
        }

        foreach (var req in requests)
        {
            var buf = buffers[req.WriteTarget];
            var raw = buf.RawContent;

            if (raw.Length == 0)
            {
                if (req.Operations.Count == 1 && req.Operations[0] is { OldString: "", Regex: false } fillOp)
                {
                    if (fillOp.NewString.Length == 0)
                    {
                        AddError($"{req.Prefix}old_string 与 new_string 完全相同，无需替换。");
                        continue;
                    }
                    buf.RawContent = fillOp.NewString;
                    buf.RefreshDerived();
                    buf.Dirty = true;
                    fileSummaries.Add((req.RelPath, 1, [], 0, true));
                }
                else
                {
                    AddError($"{req.Prefix}文件 '{req.RelPath}' 为空，无法匹配 old_string（可用 old_string: \"\" 或 write_file 写入内容）。");
                }
                continue;
            }

            var ranges = new List<(int Start, int Length, string Replacement, int OpIndex, int LineNumber)>();
            var appliedPreviews = new List<(int Start, int Length, string Replacement, List<int>? AllLines)>();
            var failedThisReq = false;

            foreach (var op in req.Operations)
            {
                if (op.OldString is null)
                {
                    var (rangeMatch, rangeErr) = ResolveLineRangeMatch(
                        raw, buf.Lines, buf.UniformEol, op.NewString, op.Scope, op.Prefix, req.RelPath);
                    if (rangeErr is not null || rangeMatch is not { } rm)
                    {
                        AddError(rangeErr ?? $"{op.Prefix}无法按行范围替换。");
                        failedThisReq = true;
                        continue;
                    }
                    if (string.Equals(raw.Substring(rm.Start, rm.Length), rm.Replacement, StringComparison.Ordinal))
                    {
                        AddError($"{op.Prefix}替换内容与原范围完全相同，无需替换。");
                        failedThisReq = true;
                        continue;
                    }
                    ranges.Add((rm.Start, rm.Length, rm.Replacement, op.Index, rm.LineNumber));
                    appliedPreviews.Add((rm.Start, rm.Length, rm.Replacement, null));
                    continue;
                }

                if (op.OldString.Length == 0)
                {
                    AddError(op.IsFromBatch ? $"{op.Prefix}缺少非空 old_string。" : $"{op.Prefix}old_string 不能为空。");
                    failedThisReq = true;
                    continue;
                }

                List<ResolvedEditMatch> matches;
                if (op.Regex)
                {
                    var (regexMatches, regexErr) = ResolveRegexMatches(
                        raw, buf.Lines, buf.UniformEol, op.OldString, op.NewString, op.Scope, op.Prefix);
                    if (regexErr is not null)
                    {
                        AddError(regexErr);
                        failedThisReq = true;
                        continue;
                    }
                    matches = regexMatches;
                }
                else
                {
                    matches = ResolveMatches(
                        raw, buf.Lines, buf.UniformEol, op.OldString, op.NewString, op.Scope, ref buf.NormalizedRawCache);
                }

                if (matches.Count == 0)
                {
                    AddError(BuildNoMatchMessage(raw, buf.Lines, buf.UniformEol, req.RelPath, op.OldString, op.Scope, op.Regex, op.Prefix));
                    failedThisReq = true;
                    continue;
                }

                if (matches.Count > 1 && !op.ReplaceAll)
                {
                    var distinctLines = matches.Select(m => m.LineNumber).Distinct().Take(5).ToArray();
                    var lineHint = distinctLines.Length > 0 ? $"（在第 {string.Join("、", distinctLines)} 行）" : string.Empty;
                    AddError($"{op.Prefix}在 '{req.RelPath}' 中找到 {matches.Count} 处匹配{lineHint}。请提供更多上下文行、使用 start_line/end_line 限定范围，或设置 replace_all: true。");
                    failedThisReq = true;
                    continue;
                }

                var hasAnyChange = false;
                foreach (var m in matches)
                {
                    if (!string.Equals(raw.Substring(m.Start, m.Length), m.Replacement, StringComparison.Ordinal))
                    {
                        hasAnyChange = true;
                        break;
                    }
                }
                if (!hasAnyChange)
                {
                    AddError($"{op.Prefix}old_string 与 new_string 完全相同，无需替换。");
                    failedThisReq = true;
                    continue;
                }

                foreach (var m in matches)
                    ranges.Add((m.Start, m.Length, m.Replacement, op.Index, m.LineNumber));

                appliedPreviews.Add((
                    matches[0].Start,
                    matches[0].Length,
                    matches[0].Replacement,
                    op.ReplaceAll && matches.Count > 1 ? matches.Select(m => m.LineNumber).ToList() : null));
            }

            if (failedThisReq) continue;

            var ordered = ranges.OrderBy(r => r.Start).ThenBy(r => r.Length).ToArray();
            var overlapFound = false;
            for (var i = 1; i < ordered.Length; i++)
            {
                if (ordered[i].Start < ordered[i - 1].Start + ordered[i - 1].Length)
                {
                    var leftPrefix = req.IsBatchArray ? $"{req.Prefix}edits[{ordered[i - 1].OpIndex}]" : req.Prefix + "前一条编辑";
                    var rightPrefix = req.IsBatchArray ? $"edits[{ordered[i].OpIndex}]" : "后一条编辑";
                    AddError($"{leftPrefix} 与 {rightPrefix} 的替换范围重叠，请拆成互不重叠的编辑。");
                    overlapFound = true;
                    break;
                }
            }
            if (overlapFound) continue;

            long replacedLength = raw.Length;
            foreach (var r in ordered)
                replacedLength += (long)r.Replacement.Length - r.Length;
            if (replacedLength > int.MaxValue)
            {
                AddError($"{req.Prefix}编辑结果超过 {int.MaxValue} 个字符，无法在单次字符串中表示 '{req.RelPath}'。");
                continue;
            }

            var sb = new StringBuilder((int)replacedLength);
            var copiedThrough = 0;
            foreach (var r in ordered)
            {
                sb.Append(raw, copiedThrough, r.Start - copiedThrough);
                sb.Append(r.Replacement);
                copiedThrough = r.Start + r.Length;
            }
            sb.Append(raw, copiedThrough, raw.Length - copiedThrough);

            // 使用本步原文件内容构建 diff 预览（无 3 条截断，仅受总预览字符预算控制）。
            var previews = new List<string>(appliedPreviews.Count);
            var omitted = 0;
            var previewBudgetLeft = MaxDiffPreviewChars / Math.Max(1, requests.Count);
            foreach (var (mStart, mLen, mRep, mLines) in appliedPreviews)
            {
                if (previewBudgetLeft <= 0)
                {
                    omitted++;
                    continue;
                }
                var item = BuildEditPreview(raw, mStart, mLen, mRep, mLines);
                if (item.Length > 0)
                {
                    previews.Add(item);
                    previewBudgetLeft -= item.Length;
                }
            }

            buf.RawContent = sb.ToString();
            buf.RefreshDerived();
            buf.Dirty = true;
            fileSummaries.Add((req.RelPath, ranges.Count, previews, omitted, false));
        }

        if (allErrors.Count > 0)
        {
            if (totalSuppressedErrors > 0)
                allErrors.Add($"... 另有 {totalSuppressedErrors} 条编辑未通过，已整体取消写盘。");
            return new PureToolResult(callId, false, string.Join("\n", allErrors));
        }

        var encodingNotes = new List<string>();
        foreach (var buf in buffers.Values)
        {
            if (!buf.Dirty) continue;
            var commit = await WriteTextAtomicWithTargetAsync(
                buf.Target, buf.RawContent, buf.OriginalEncoding, existedHint: true, ct).ConfigureAwait(false);
            if (commit.UpgradedToUtf8)
                encodingNotes.Add($"{buf.RelPath}: 原 {DescribeEncodingName(buf.OriginalEncoding)} 无法无损容纳新增字符，已转为无 BOM UTF-8");
        }

        if (requests.Count == 1)
        {
            var req = requests[0];
            var fs = fileSummaries[0];
            string header;
            if (fs.FilledEmpty)
                header = $"已成功写入空文件 '{fs.RelPath}'（{CountTextLines(buffers[req.WriteTarget].RawContent)} 行）。";
            else if (req.IsBatchArray)
                header = $"已成功更新 '{fs.RelPath}'（{req.Operations.Count} 条编辑，共替换 {fs.ReplacedCount} 处）。";
            else
                header = $"已成功更新 '{fs.RelPath}'（替换了 {fs.ReplacedCount} 处）。";

            if (encodingNotes.Count > 0)
                header += "\n注：" + encodingNotes[0];

            if (fs.Previews.Count == 0 && fs.OmittedPreviews == 0)
                return new PureToolResult(callId, true, header);

            var body = new StringBuilder(header);
            foreach (var p in fs.Previews)
                body.AppendLine().Append(p);
            if (fs.OmittedPreviews > 0)
                body.AppendLine().Append($"... (其余 {fs.OmittedPreviews} 条预览超出展示预算，已全部落盘)");
            return new PureToolResult(callId, true, body.ToString());
        }

        var totalReplaced = fileSummaries.Sum(s => s.ReplacedCount);
        var multiOut = new StringBuilder($"已成功编辑 {requests.Count} 项请求（共 {buffers.Values.Count(b => b.Dirty)} 个文件，替换 {totalReplaced} 处）：");
        if (encodingNotes.Count > 0)
        {
            foreach (var note in encodingNotes)
                multiOut.AppendLine().Append($"注：{note}");
        }
        foreach (var fs in fileSummaries)
        {
            multiOut.AppendLine().Append($"- {fs.RelPath}: {(fs.FilledEmpty ? "写入空文件" : $"替换 {fs.ReplacedCount} 处")}");
            foreach (var p in fs.Previews)
                multiOut.AppendLine().Append(p);
            if (fs.OmittedPreviews > 0)
                multiOut.AppendLine().Append($"... (该文件其余 {fs.OmittedPreviews} 条预览超出展示预算)");
        }
        return new PureToolResult(callId, true, multiOut.ToString());
    }

    private static async Task<(string? Content, Encoding? Encoding, PureToolResult? Error)> LoadEditableFileAsync(
        string callId, string target, string writeTarget, string relPath, CancellationToken ct)
    {
        var (bytes, tooLarge) = await ReadFileBytesBoundedAsync(writeTarget, MaxEditableFileBytes, ct).ConfigureAwait(false);
        if (tooLarge || bytes is null)
            return (null, null, new PureToolResult(callId, false,
                $"文件 '{relPath}' 超过单次内存数组上限（约 2 GiB），请改用 run_command 处理。"));

        var decoded = TryDecodeEditable(bytes);
        if (decoded is null)
        {
            var reason = !HasWideBom(bytes) && bytes.AsSpan().Contains((byte)0)
                ? $"'{relPath}' 包含 NUL 字节，疑似二进制文件，已拒绝编辑。"
                : $"'{relPath}' 无法作为 UTF-8/UTF-16/UTF-32 或兼容文本编码（如 GB18030/GBK/Windows-1252）无损解码，已拒绝编辑。";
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

    private static string BuildNoMatchMessage(
        string rawContent, LineSpan[] lines, string? uniformEol, string relPath,
        string oldStr, EditLineScope scope, bool isRegex, string? prefix = null)
    {
        var head = prefix ?? string.Empty;
        if (!isRegex &&
            TryStripReadLinePrefixes(oldStr, out var stripped, out var hadFooter))
        {
            string? dummyCache = null;
            if (ResolveMatches(rawContent, lines, uniformEol, stripped, string.Empty, scope, ref dummyCache).Count > 0)
            {
                var extra = hadFooter ? "及续读提示行" : string.Empty;
                return $"{head}在 '{relPath}' 中未找到匹配的 old_string。检测到 old_string 包含类似 read_file 分页输出的 '行号\\t' 前缀{extra}（去掉后可命中原文），请剥离后重试。";
            }
        }

        if (!isRegex && FindTrimmedLineMatch(rawContent, lines, oldStr, scope) is { } nearLine)
        {
            return $"{head}在 '{relPath}' 中未找到匹配的 old_string（第 {nearLine} 行附近存在缩进或行尾空白不同的相似内容）。请使用 read_file 确认最新内容。";
        }

        if (scope.HasBounds)
        {
            if (lines.Length > 0 && (scope.StartLine ?? 1) > lines.Length)
                return $"{head}在 '{relPath}' 指定的 {scope.FormatRange()}（超出总行数 {lines.Length}）中未找到匹配。";

            string? fullCache = null;
            var wholeMatches = isRegex
                ? ResolveRegexMatches(rawContent, lines, uniformEol, oldStr, string.Empty, default, string.Empty).Matches
                : ResolveMatches(rawContent, lines, uniformEol, oldStr, string.Empty, default, ref fullCache);
            if (wholeMatches.Count > 0)
            {
                var elsewhere = string.Join("、", wholeMatches.Select(m => m.LineNumber).Distinct().Take(5));
                return $"{head}在 '{relPath}' 的指定 {scope.FormatRange()} 内未找到匹配（但在第 {elsewhere} 行存在匹配，不在指定范围内）。";
            }
            return $"{head}在 '{relPath}' 的指定 {scope.FormatRange()} 内未找到匹配。";
        }

        return $"{head}在 '{relPath}' 中未找到匹配的 {(isRegex ? "regex 模式" : "old_string")}。请使用 read_file 确认最新内容。";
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

    private static int? FindTrimmedLineMatch(string rawContent, LineSpan[] haySpans, string oldStr, EditLineScope scope)
    {
        var needleLines = oldStr.Replace("\r\n", "\n").Split('\n');
        if (needleLines.Length is 0 or > 200 || haySpans.Length < needleLines.Length) return null;
        var trimmedNeedle = new string[needleLines.Length];
        var hasContent = false;
        for (var i = 0; i < needleLines.Length; i++)
        {
            trimmedNeedle[i] = needleLines[i].Trim();
            if (trimmedNeedle[i].Length > 0) hasContent = true;
        }
        if (!hasContent) return null;

        var first = Math.Max(0, (scope.StartLine ?? 1) - 1);
        var last = Math.Min(haySpans.Length - 1, (scope.EndLine ?? haySpans.Length) - 1);
        var limit = last - trimmedNeedle.Length + 1;
        for (var i = first; i <= limit; i++)
        {
            var firstLineSpan = haySpans[i];
            if (!rawContent.AsSpan(firstLineSpan.ContentStart, firstLineSpan.ContentEnd - firstLineSpan.ContentStart)
                    .Trim().Equals(trimmedNeedle[0], StringComparison.Ordinal))
                continue;

            var allMatch = true;
            for (var j = 1; j < trimmedNeedle.Length; j++)
            {
                var lineSpan = haySpans[i + j];
                if (!rawContent.AsSpan(lineSpan.ContentStart, lineSpan.ContentEnd - lineSpan.ContentStart)
                        .Trim().Equals(trimmedNeedle[j], StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch) return i + 1;
        }
        return null;
    }

    private static string BuildEditPreview(
        string original, int matchStart, int matchLength, string newStr, IReadOnlyList<int>? allLines = null)
    {
        if (matchStart < 0 || matchStart + matchLength > original.Length)
            return string.Empty;

        var oldStr = original.Substring(matchStart, matchLength);
        var baseLineNo = 1;
        for (var i = 0; i < matchStart; i++) if (original[i] == '\n') baseLineNo++;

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
}
