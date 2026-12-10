using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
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
    private static readonly Primitive GrepSearch = new(new(new("grep_search",
            "按 ripgrep 语义检索文件内容：默认大小写敏感，遵守 .gitignore（显式指定的被忽略路径照常检索）。output_mode 默认 content，按路径顺序返回文件、行号与上下文；files_with_matches 只列命中文件、count 只给每个文件的命中行数，两者最省 token，适合先扫范围再读具体位置。结果分页时用 next_cursor 续页。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string", "description": "正则；literal 为 true 时按原文匹配" },
                    "literal": { "type": "boolean", "description": "rg -F：把 pattern 当原文，默认 false" },
                    "multiline": { "type": "boolean", "description": "rg -U：整文件匹配，. 匹配换行，^/$ 按行；默认 false（逐行匹配，pattern 不能含换行）" },
                    "path": { "type": "string", "description": "文件或目录，默认工作区根" },
                    "glob": { "type": ["string", "array"], "items": { "type": "string" }, "description": "rg --glob：不含 / 的模式匹配任意深度的文件名，含 / 的模式相对检索起点锚定；前缀 ! 排除；可给字符串数组" },
                    "type": { "type": ["string", "array"], "items": { "type": "string" }, "description": "rg --type：预置类型名，如 cs、ts、json、md、py；可给数组" },
                    "ignore_case": { "type": "boolean", "description": "rg -i：默认 false（大小写敏感）" },
                    "word": { "type": "boolean", "description": "rg -w：命中两侧必须是非单词字符" },
                    "line": { "type": "boolean", "description": "rg -x：整行匹配" },
                    "invert_match": { "type": "boolean", "description": "rg -v：反选，输出不匹配的行" },
                    "only_matching": { "type": "boolean", "description": "rg -o：一行多处时逐处输出命中文本" },
                    "output_mode": { "type": "string", "enum": ["content", "files_with_matches", "count"], "description": "content 返回命中行与上下文（默认）；files_with_matches 只列命中文件路径；count 列出每个文件的命中行数" },
                    "context_lines": { "type": "integer", "description": "rg -C：前后各 0–20 行，默认 0" },
                    "max_matches": { "type": "integer", "description": "每页上限，默认 100：content 为命中处数，另两种为文件数；也可能因输出预算提前分页" },
                    "max_filesize": { "type": ["integer", "string"], "description": "rg --max-filesize：单文件上限，字节数或 5M/500K 写法，默认 5M" },
                    "include_ignored": { "type": "boolean", "description": "rg --no-ignore：也检索 .gitignore 忽略的文件与 bin/obj/node_modules 等默认排除目录，默认 false" },
                    "cursor": { "type": "string", "description": "上页返回的 next_cursor；保持搜索参数和文件不变" }
                },
                "required": ["pattern"]
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => d.ExecuteGrepSearchAsync(c, t));

    /// <summary>接受的全部参数名；改名或移除的参数会命中 <see cref="GrepParameterHints"/> 的迁移提示而不是被静默忽略。</summary>
    private const string GrepParameters =
        "pattern、literal、multiline、path、glob、type、ignore_case、word、line、invert_match、only_matching、" +
        "output_mode、context_lines、max_matches、max_filesize、include_ignored、cursor";

    private static string? GrepParameterHint(string name) => name switch
    {
        "case_sensitive" => "case_sensitive 已移除：默认即大小写敏感（同 ripgrep），需要忽略大小写请传 ignore_case: true。",
        "ignoreCase" => "ignoreCase 已改名为 ignore_case。",
        "offset" => "offset 已移除：续页只用上页返回的 next_cursor，它按「文件:行」精确定位，不会跳过文件内的剩余命中。",
        "include" => "include 已改名为 glob（rg --glob 语义，可用数组与 ! 排除）。",
        "max_results" => "max_results 已改名为 max_matches。",
        "context" => "context 已改名为 context_lines。",
        _ => null,
    };

    private async Task<PureToolResult> ExecuteGrepSearchAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!args.TryGetProperty("pattern", out var patternElement) || patternElement.GetString() is not { Length: > 0 } pattern)
            return new PureToolResult(call.Id, false, "缺少必需参数 'pattern'。");

        // 未知参数必须报错：改名后的旧参数被静默忽略会直接改变检索语义（例如 case_sensitive 失效）。
        foreach (var property in args.EnumerateObject())
        {
            if (IsGrepParameter(property.Name)) continue;
            var hint = GrepParameterHint(property.Name);
            return new PureToolResult(call.Id, false,
                $"未知参数 '{property.Name}'。" + (hint ?? $"支持：{GrepParameters}。"));
        }

        var relPath = args.TryGetProperty("path", out var pathElement) && pathElement.GetString() is { } p ? p : ".";
        var literal = ReadBool(args, "literal");
        var multiline = ReadBool(args, "multiline");
        var ignoreCase = ReadBool(args, "ignore_case");
        var word = ReadBool(args, "word");
        var wholeLine = ReadBool(args, "line");
        var invert = ReadBool(args, "invert_match");
        var onlyMatching = ReadBool(args, "only_matching");
        var includeIgnored = ReadBool(args, "include_ignored");

        if (word && wholeLine)
            return new PureToolResult(call.Id, false, "word 与 line 不能同时使用：整行匹配已经限定了命中边界。");
        if (invert && onlyMatching)
            return new PureToolResult(call.Id, false, "invert_match 与 only_matching 不能同时使用：反选没有可输出的命中文本。");
        if (multiline && (wholeLine || invert || onlyMatching))
            return new PureToolResult(call.Id, false,
                "multiline 只支持 word 边界：line、invert_match、only_matching 都需要逐行语义，请去掉 multiline 后重试。");

        // 逐行匹配时含换行的模式永远不会命中：直接说明原因，不返回误导性的"未找到"。
        if (!multiline && PatternSpansLines(pattern, literal))
            return new PureToolResult(call.Id, false,
                "pattern 含换行，逐行匹配永远不会命中；跨行检索请加 multiline: true。");

        var contextLines = 0;
        if (args.TryGetProperty("context_lines", out var contextElement) && contextElement.TryGetInt32(out var requestedContext) &&
            requestedContext > 0)
            // 上限 20：足够覆盖一个完整函数体，同时仍受 max_matches 与输出预算约束。
            contextLines = Math.Clamp(requestedContext, 0, 20);

        var maxMatches = 100;
        if (args.TryGetProperty("max_matches", out var maxElement) && maxElement.TryGetInt32(out var requestedMax) && requestedMax > 0)
            maxMatches = Math.Min(requestedMax, 1000);

        var maxFileSize = GrepSearchPage.DefaultFileLimit;
        if (args.TryGetProperty("max_filesize", out var sizeElement))
        {
            if (TryReadSize(sizeElement, out var requestedSize)) maxFileSize = requestedSize;
            else return new PureToolResult(call.Id, false,
                "max_filesize 必须是正整数字节数或带 K/M/G 后缀的写法（如 500K、5M）。");
        }

        var outputMode = GrepOutputMode.Content;
        if (args.TryGetProperty("output_mode", out var modeElement) && modeElement.ValueKind == JsonValueKind.String)
        {
            outputMode = modeElement.GetString() switch
            {
                "content" => GrepOutputMode.Content,
                "files_with_matches" => GrepOutputMode.FilesWithMatches,
                "count" => GrepOutputMode.Count,
                _ => (GrepOutputMode)(-1)
            };
            if ((int)outputMode < 0)
                return new PureToolResult(call.Id, false, "output_mode 只能是 content、files_with_matches 或 count。");
        }

        GrepSearchPage.Cursor? cursor = null;
        if (args.TryGetProperty("cursor", out var cursorElement) && cursorElement.ValueKind != JsonValueKind.Null)
        {
            if (cursorElement.ValueKind != JsonValueKind.String ||
                !GrepSearchPage.Cursor.TryParse(cursorElement.GetString(), out var next) ||
                (next.Line == 0) != (outputMode != GrepOutputMode.Content))
                return new PureToolResult(call.Id, false, "cursor 无效；请传入同一 output_mode 上页返回的 next_cursor 字符串。");
            cursor = next;
        }

        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var pathError);
        if (targetDir is null) return new PureToolResult(call.Id, false, pathError);

        var singleFile = File.Exists(targetDir);
        if (!singleFile && !Directory.Exists(targetDir))
            return new PureToolResult(call.Id, false, $"路径不存在：'{relPath}'。");

        GrepSearchPage page;
        try
        {
            page = new GrepSearchPage(
                new GrepQuery(pattern, ignoreCase, literal, multiline, invert, onlyMatching, word, wholeLine),
                maxMatches, contextLines, cursor, outputMode, maxFileSize);
        }
        catch (ArgumentException ex)
        {
            return new PureToolResult(call.Id, false,
                $"正则表达式无效：{ex.Message}\n只想按原文查找（含 ( [ . * 等符号）请加 literal: true。");
        }

        // 显式单文件按工作区相对路径判定 glob/type；目录按检索起点锚定。
        if (!GrepCandidateFilter.TryCreate(ReadStringList(args, "glob"), ReadStringList(args, "type"),
                singleFile ? string.Empty : ScopePrefix(targetDir), out var filter, out var filterError))
            return new PureToolResult(call.Id, false, filterError!);

        try
        {
            await Task.Run(() =>
            {
                if (singleFile)
                {
                    // 显式单文件不建索引、不看 .gitignore；glob/type 仍然生效。
                    var relative = Relative(targetDir);
                    if (!filter.Accept(relative) || !SecurityReadable(targetDir)) return;
                    ScanCandidates([(targetDir, relative)], page, ct);
                    return;
                }
                ScanCandidates(FileCandidates(targetDir, filter, includeIgnored, ct), page, ct);
            }, ct).ConfigureAwait(false);
        }
        catch (RegexMatchTimeoutException)
        {
            return new PureToolResult(call.Id, false,
                "正则匹配超时（灾难性回溯），搜索已中止。请简化正则表达式后重试。");
        }

        if (page.CursorNotReached)
            return new PureToolResult(call.Id, false, "cursor 已失效或不在本次检索范围内；请从第一页重新搜索。");
        if (page.BudgetError)
            return new PureToolResult(call.Id, false, "路径或上下文过长，无法在输出预算内返回一条命中。请减少 context_lines 或使用较短路径。");
        return new PureToolResult(call.Id, true, page.Format());
    }

    private static bool IsGrepParameter(string name) => name is
        "pattern" or "literal" or "multiline" or "path" or "glob" or "type" or "ignore_case" or "word" or "line" or
        "invert_match" or "only_matching" or "output_mode" or "context_lines" or "max_matches" or "max_filesize" or
        "include_ignored" or "cursor";

    private static bool ReadBool(JsonElement args, string name) =>
        args.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.True;

    /// <summary>接受字符串或字符串数组；null 与空串被丢弃。</summary>
    private static List<string> ReadStringList(JsonElement args, string name)
    {
        var values = new List<string>();
        if (!args.TryGetProperty(name, out var element)) return values;
        switch (element.ValueKind)
        {
            case JsonValueKind.String when element.GetString() is { Length: > 0 } single:
                values.Add(single);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                        values.Add(text);
                break;
        }
        return values;
    }

    /// <summary>rg --max-filesize：字节数或 500K / 5M / 1G 写法。</summary>
    internal static bool TryReadSize(JsonElement element, out long bytes)
    {
        bytes = 0;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number))
        {
            if (number <= 0) return false;
            bytes = number;
            return true;
        }
        if (element.ValueKind != JsonValueKind.String) return false;
        var text = element.GetString()!.Trim();
        if (text.Length == 0) return false;
        var multiplier = 1L;
        if (char.ToUpperInvariant(text[^1]) is 'K' or 'M' or 'G')
        {
            multiplier = char.ToUpperInvariant(text[^1]) switch { 'K' => 1L << 10, 'M' => 1L << 20, _ => 1L << 30 };
            text = text[..^1].TrimEnd('B', 'b');
        }
        return long.TryParse(text, out var value) && value > 0 && (bytes = value * multiplier) > 0;
    }

    /// <summary>
    /// 逐行模式下 pattern 能否跨行：原文换行，或正则里未被转义的 <c>\n</c> / <c>\r</c>。
    /// （<c>\s</c> 等字符类在逐行文本里本来就碰不到换行，不算。）
    /// </summary>
    internal static bool PatternSpansLines(string pattern, bool literal)
    {
        if (pattern.AsSpan().IndexOfAny('\n', '\r') >= 0) return true;
        if (literal) return false;
        for (var i = 0; i < pattern.Length - 1; i++)
        {
            if (pattern[i] != '\\') continue;
            if (pattern[i + 1] is 'n' or 'r') return true;
            i++; // 跳过被转义的字符：\\n 是反斜杠 + n
        }
        return false;
    }

    /// <summary>
    /// 按顺序消费候选文件：先成批并行预筛（<see cref="GrepSearchPage.Probe"/>，每个文件只开一次），再按原顺序处理：
    /// content 模式只把可能命中的文件交给串行 <see cref="GrepSearchPage.Scan"/>（预筛只有假阳性，输出与逐个
    /// 串行扫描逐字节一致）；聚合模式预筛已给出精确计数，直接登记，不读第二遍。批量从 32 倍增到 1024，
    /// 命中多、早停的查询只多读一小批文件。cursor 未到达前直接串行（游标文件之前的文件立即返回）。
    /// </summary>
    private static void ScanCandidates(IEnumerable<(string Full, string Relative)> candidates, GrepSearchPage page,
        CancellationToken ct)
    {
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount };
        var batch = new List<(string Full, string Relative)>(MaxProbeBatch);
        var probes = new GrepProbe[MaxProbeBatch];
        var size = 32;
        using var source = candidates.GetEnumerator();
        while (!page.Done)
        {
            batch.Clear();
            while (batch.Count < size && source.MoveNext())
            {
                if (page.CursorNotReached)
                {
                    page.Scan(source.Current.Full, source.Current.Relative, ct, GrepProbe.Unknown);
                    continue;
                }
                batch.Add(source.Current);
            }
            if (batch.Count == 0) return;

            try
            {
                Parallel.For(0, batch.Count, options, i => probes[i] = page.Probe(batch[i].Full, ct));
            }
            catch (AggregateException error) when (error.InnerExceptions.FirstOrDefault(e =>
                e is RegexMatchTimeoutException or OperationCanceledException) is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
            }

            for (var i = 0; i < batch.Count && !page.Done; i++)
            {
                var probe = probes[i];
                if (probe.NonUtf8) page.NoteNonUtf8();
                if (probe.Binary || probe.Oversize) { page.NoteSkipped(probe); continue; }
                if (probe.Scan) page.Scan(batch[i].Full, batch[i].Relative, ct, probe);
                else if (probe.Count > 0) page.AddAggregate(batch[i].Relative, probe.Count);
            }
            size = Math.Min(size * 2, MaxProbeBatch);
        }
    }

    private const int MaxProbeBatch = 1024;
}
