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
    private static readonly Primitive ReadFile = new(new(new("read_file",
            "已知路径直接读文本，改前先读。独立文件可同轮并行读取。按行分页（带行号）或在路径后选行（:N、:A-B、:A+C、:-N、:1-3,8），二选一。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "相对或绝对文件路径" },
                    "offset": { "type": "integer", "description": "起始行，1 起" },
                    "limit": { "type": "integer", "description": "分页行数，默认 2000，上限 5000" }
                },
                "required": ["path"]
            }
            """), ToolEffect.Read, PathArgument: "path", LineSelector: true),
        static (d, c, t) => d.ExecuteReadFileAsync(c, t));

    private async Task<PureToolResult> ExecuteReadFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) || pathElem.GetString() is not { } rawPath)
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        // OMP 风格行选区：file:10-20、file:10+5（第 10 行再带 5 行）、file:-50、
        // file:5-16,960-973。选区与 offset/limit 二选一，避免两种游标语义冲突。
        var (relPath, selector) = SplitReadSelector(rawPath);
        var hasOffset = doc.RootElement.TryGetProperty("offset", out var offsetElem);
        var hasLimit = doc.RootElement.TryGetProperty("limit", out var limitElem);
        if (selector is not null && (hasOffset || hasLimit))
            return new PureToolResult(call.Id, false, "行选区（path:N 或 path:A-B）不能与 offset/limit 同时使用。");

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        // 二进制文件不读入上下文：检测前缀中的 NUL 字节。
        if (await LooksBinaryAsync(target, ct).ConfigureAwait(false))
        {
            if (Path.GetExtension(target).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".ico" or ".tiff" or ".tif" or ".avif" or ".heic")
            {
                var visionHint = ImageInputCapabilityProvider?.Invoke() == false
                    ? $"当前模型不支持图片输入；请切换视觉模型后调用 read_image，或提示用户在输入框中使用 @'{relPath}' 或 Ctrl+V 粘贴图片。"
                    : $"请改用 read_image 工具直接读取（PNG/JPEG/WebP/GIF），或提示用户在输入框中使用 @'{relPath}' 或 Ctrl+V 粘贴图片以便模型直接查看。";
                return new PureToolResult(call.Id, false, $"'{relPath}' 是图片文件，read_file 仅支持文本。{visionHint}");
            }
            return new PureToolResult(call.Id, false, $"'{relPath}' 看起来是二进制文件，read_file 只读取文本。");
        }

        var offset = 1;
        var limit = 2000;
        if (hasOffset && (!offsetElem.TryGetInt32(out offset) || offset < 1))
            return new PureToolResult(call.Id, false, "参数 'offset' 必须是大于 0 的整数。");
        if (hasLimit && (!limitElem.TryGetInt32(out limit) || limit < 1))
            return new PureToolResult(call.Id, false, "参数 'limit' 必须是大于 0 的整数。");
        limit = Math.Min(limit, 5000);

        if (selector is not null)
            return await ExecuteReadSelectionAsync(call, target, relPath, selector, ct).ConfigureAwait(false);

        // 兼容未提供 offset/limit 时的纯文本返回契约：整文件读取按行有界返回。
        // 以前这里会整篇返回，再由 Agent 循环从中间硬截断——既切断行边界，也不给续读指引。
        // 现在在工具层按行边界截断并显式给出下一次 offset，模型可以直接续读。
        if (!hasOffset && !hasLimit)
        {
            var fileInfo = new FileInfo(target);
            if (fileInfo.Length > 10 * 1024 * 1024)
                return new PureToolResult(call.Id, false,
                    $"文件大于 10MB，请使用 offset/limit 分页读取：'{relPath}'。");
            try
            {
                // UTF-8 的字符数不会超过字节数：文件在上限内时必然不会截断，
                // 直接读原文即可，既保留原始换行字节，也避免扫描两遍。
                if (fileInfo.Length <= FullReadCharLimit)
                {
                    using var strictReader = OpenStrictText(target);
                    var whole = await strictReader.ReadToEndAsync(ct).ConfigureAwait(false);
                    return new PureToolResult(call.Id, true, whole.Length == 0 ? "（文件为空）" : whole);
                }

                var full = new StringBuilder();
                var readLines = 0;
                var truncated = false;
                using (var reader = OpenStrictText(target))
                {
                    while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    {
                        if (full.Length + line.Length > FullReadCharLimit)
                        {
                            // 单行本身就超过整读上限时，返回“前 0 行 + offset 1”会让模型无限重试；
                            // 必须明确告知改用分页或命令处理。
                            if (readLines == 0)
                                return new PureToolResult(call.Id, false,
                                    $"第 1 行长度超过整读上限（{line.Length} 字符）。" +
                                    "请使用 offset/limit 分页读取，或用 run_command 处理该行。");
                            truncated = true;
                            break;
                        }
                        full.Append(line).Append('\n');
                        readLines++;
                    }
                }

                if (!truncated)
                    return new PureToolResult(call.Id, true, full.ToString());

                full.Append($"\n[文件较长，已按行截断到前 {readLines} 行。使用 offset: {readLines + 1} 继续读取]");
                return new PureToolResult(call.Id, true, full.ToString());
            }
            catch (DecoderFallbackException)
            {
                return NotUtf8(call, relPath);
            }
        }

        var sb = new StringBuilder();
        var lineNo = 0;
        var emitted = 0;
        var hasMore = false;
        var budgetHit = false;
        // 越界回退用：跳过 offset 之前的行时顺带保留最后 TailLines 行，不必再读第二遍。
        var tail = new Queue<(int Number, string Text)>();
        try
        {
            using var reader = OpenStrictText(target);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                lineNo++;
                if (lineNo < offset)
                {
                    if (tail.Count == TailLines) tail.Dequeue();
                    tail.Enqueue((lineNo, CapLine(line)));
                    continue;
                }
                if (emitted >= limit)
                {
                    hasMore = true;
                    break;
                }
                // 分页同样必须截断超长单行：整读分支会指引模型"改用 offset/limit 分页"，
                // 若分页原样吐出 60K 字符的单行，等于把整读要防的上下文爆炸换了条路放行。
                var row = CapLine(line);
                // 页字符预算：超出就在行边界停下给续读 offset，而不是让循环层把中段折叠掉。
                if (emitted > 0 && sb.Length + row.Length + 8 > FullReadCharLimit)
                {
                    hasMore = budgetHit = true;
                    break;
                }
                emitted++;
                sb.Append(lineNo).Append('\t').Append(row).Append('\n');
            }
        }
        catch (DecoderFallbackException)
        {
            return NotUtf8(call, relPath);
        }

        if (lineNo == 0)
            return new PureToolResult(call.Id, true, "（文件为空）");
        if (emitted == 0)
        {
            // 越界不再简单报错：模型多半是照着截断提示猜的行号。钳回文件末尾并给出
            // 有效区间，让它当轮就能读到最后几行确认边界，省掉一次往返。同样受页预算约束。
            var rows = tail.ToArray();
            var first = rows.Length;
            var chars = 0;
            while (first > 0 && (chars + rows[first - 1].Text.Length + 8 <= FullReadCharLimit || first == rows.Length))
                chars += rows[--first].Text.Length + 8;
            var tailSb = new StringBuilder();
            for (var i = first; i < rows.Length; i++)
                tailSb.Append(rows[i].Number).Append('\t').Append(rows[i].Text).Append('\n');
            return new PureToolResult(call.Id, true,
                $"[offset {offset} 超出文件总行数（共 {lineNo} 行），已自动返回最后 {rows.Length - first} 行：]\n" +
                tailSb.ToString().TrimEnd('\n'));
        }

        var lastRead = offset + emitted - 1;
        if (hasMore)
            sb.Append(budgetHit
                ? $"\n[本页已达输出上限，读取至第 {lastRead} 行。使用 offset: {lastRead + 1} 继续查看]"
                : $"\n[已读取至第 {lastRead} 行。使用 offset: {lastRead + 1} 继续查看]");

        // 只去掉追加的末尾换行，保留每一行原有的尾部空白。
        return new PureToolResult(call.Id, true, sb.ToString().TrimEnd('\n'));
    }

    // 越界 offset 时回退返回的末尾行数。
    private const int TailLines = 200;

    private static string CapLine(string line) => line.Length > MaxPagedLineChars
        ? line[..MaxPagedLineChars] + $" …[本行共 {line.Length} 字符，已截断]"
        : line;

    /// <summary>
    /// 严格 UTF-8（非法字节抛 <see cref="DecoderFallbackException"/>）+ BOM 识别；共享读写/删除，
    /// 正被其它进程写入的日志也能读。
    /// </summary>
    private static StreamReader OpenStrictText(string path) => new(
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024),
        new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);

    private static PureToolResult NotUtf8(PureToolCall call, string relPath) => new(call.Id, false,
        $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），请改用 run_command 处理。");

    // 分页读取时单行最多返回的字符数；超出部分标注截断，保证行号游标仍能前进。
    private const int MaxPagedLineChars = 8 * 1024;

    // 单次整文件读取的字符上限：按行边界截断，避免把超长文件整篇塞进上下文后
    // 再被循环层从中间切断。必须明显小于 NativeAgentLoop 的 64KiB 工具结果预算，
    // 否则工具层刚排好的行边界又会被循环层二次截断，续读提示也会被切掉。
    private const int FullReadCharLimit = 48 * 1024;

    private static async Task<bool> LooksBinaryAsync(string path, CancellationToken ct)
    {
        var buffer = new byte[8192];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 4096, useAsync: true);
        var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (read == 0) return false;

        // UTF-16/UTF-32 文本天然含 NUL 字节：先按 BOM 判定为文本，否则大量合法的
        // Windows 文本文件会被当成二进制拒绝，而 write_file/edit_file 却明确支持它们。
        if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
            return false;
        if (read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            return false;

        return buffer.AsSpan(0, read).Contains((byte)0);
    }

    /// <summary>
    /// 按 BOM 严格识别可编辑文本的编码；无法识别的非 UTF-8 文本返回 null，
    /// 由调用方拒绝编辑，避免把 GBK/ANSI 文件静默写坏。
    /// </summary>
    private static readonly Regex ReadSelectorPattern = new(
        @"^(?<path>.+):(?<sel>-?\d+(?:[-+]\d+)?(?:,-?\d+(?:[-+]\d+)?)*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static (string Path, string? Selector) SplitReadSelector(string raw)
    {
        var match = ReadSelectorPattern.Match(raw);
        if (!match.Success) return (raw, null);
        var path = match.Groups["path"].Value;
        return string.IsNullOrWhiteSpace(path) ? (raw, null) : (path, match.Groups["sel"].Value);
    }

    private async Task<PureToolResult> ExecuteReadSelectionAsync(PureToolCall call, string target, string relPath,
        string selector, CancellationToken ct)
    {
        var info = new FileInfo(target);
        if (info.Length > 10 * 1024 * 1024)
            return new PureToolResult(call.Id, false,
                $"文件大于 10MB，请缩小选区：'{relPath}:{selector}'。");

        var lines = new List<string>();
        try
        {
            using var reader = OpenStrictText(target);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                lines.Add(line);
        }
        catch (DecoderFallbackException)
        {
            return NotUtf8(call, relPath);
        }

        if (lines.Count == 0) return new PureToolResult(call.Id, true, "（文件为空）");
        if (!TryParseReadRanges(selector, lines.Count, out var ranges, out var rangeError))
            return new PureToolResult(call.Id, false, rangeError);

        var sb = new StringBuilder();
        string? stopNote = null;
        foreach (var (start, end) in ranges)
        {
            if (ranges.Count > 1) sb.Append($"--- 第 {start}-{end} 行 ---\n");
            for (var lineNo = start; lineNo <= end; lineNo++)
            {
                var row = CapLine(lines[lineNo - 1]);
                // 选区同样受页预算约束：在行边界停下并给出剩余选区，避免循环层折叠中段。
                if (sb.Length > 0 && sb.Length + row.Length + 8 > FullReadCharLimit)
                {
                    stopNote = $"[选区输出已达上限，读取至第 {lineNo - 1} 行。继续请读 {relPath}:{lineNo}-{end}]\n";
                    break;
                }
                sb.Append(lineNo).Append('\t').Append(row).Append('\n');
            }
            if (stopNote is not null) break;
        }
        if (stopNote is not null) sb.Append(stopNote);
        var totalChars = lines.Sum(line => (long)line.Length + 1);
        sb.Append($"[文件共 {lines.Count} 行，{totalChars} 字符]");
        return new PureToolResult(call.Id, true, sb.ToString());
    }

    private static bool TryParseReadRanges(string selector, int totalLines,
        out List<(int Start, int End)> ranges, out string error)
    {
        ranges = new List<(int, int)>();
        error = string.Empty;
        foreach (var token in selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int start;
            int end;
            if (token.StartsWith('-') && int.TryParse(token[1..], out var tail))
            {
                if (tail <= 0) { error = $"选区 '{token}' 无效：行数必须大于 0。"; return false; }
                start = Math.Max(1, totalLines - tail + 1);
                end = totalLines;
            }
            else if (token.Contains('+', StringComparison.Ordinal))
            {
                var parts = token.Split('+');
                if (parts.Length != 2 || !int.TryParse(parts[0], out start) ||
                    !int.TryParse(parts[1], out var extra) || start < 1 || extra < 0)
                { error = $"选区 '{token}' 无效：格式应为 A+C。"; return false; }
                end = start + extra;
            }
            else if (token.Contains('-', StringComparison.Ordinal))
            {
                var parts = token.Split('-');
                if (parts.Length != 2 || !int.TryParse(parts[0], out start) ||
                    !int.TryParse(parts[1], out end) || start < 1 || end < start)
                { error = $"选区 '{token}' 无效：格式应为 A-B 且 A<=B。"; return false; }
            }
            else if (int.TryParse(token, out var single) && single >= 1)
            {
                start = end = single;
            }
            else
            {
                error = $"选区 '{token}' 无效：支持 N、A-B、A+C、-N，可用逗号组合。";
                return false;
            }

            // 起点越界是真错误；终点越界（模型按估计行数写的 A-B / A+C）钳到末行。
            if (start > totalLines)
            {
                error = $"选区 {start}-{end} 超出文件总行数（共 {totalLines} 行）。";
                return false;
            }
            ranges.Add((start, Math.Min(end, totalLines)));
        }

        if (ranges.Count == 0) { error = "至少需要一个行选区。"; return false; }
        return true;
    }

    /// <summary>
    /// 批量编辑：所有锚点都先对原始文件求值，再检查替换区间是否重叠，最后从后往前应用。
    /// 这样前一条编辑不会让后一条的 old_string 失效；任何一条失败都不会写盘。
    /// </summary>
}
