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
            "按正则搜索单文件或目录（遵守 .gitignore；显式指定的被忽略路径照常检索）。output_mode 默认 content：按路径顺序返回文件、行号和上下文；files_with_matches 只列出命中文件路径、count 列出每个文件的命中数，两者最省 token，适合先扫范围再读具体位置。结果分页时用 next_cursor 续页。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string", "description": ".NET 正则；literal 为 true 时按原文匹配" },
                    "literal": { "type": "boolean", "description": "把 pattern 当作原文而非正则，默认 false" },
                    "multiline": { "type": "boolean", "description": "允许匹配跨行：整文件匹配，. 匹配换行，^/$ 按行；默认 false（逐行匹配，pattern 不能含换行）" },
                    "path": { "type": "string", "description": "文件或目录，默认工作区根" },
                    "glob": { "type": "string", "description": "如 *.cs、*.{ts,tsx}；可相对 path 书写" },
                    "case_sensitive": { "type": "boolean", "description": "默认 false" },
                    "output_mode": { "type": "string", "enum": ["content", "files_with_matches", "count"], "description": "content 返回命中行与上下文（默认）；files_with_matches 只列命中文件路径；count 列出每个文件的命中数" },
                    "context_lines": { "type": "integer", "description": "前后各 0–20 行，默认 0" },
                    "max_matches": { "type": "integer", "description": "每页上限，默认 100：content 为命中处数，另两种为文件数；也可能因输出预算提前分页" },
                    "include_ignored": { "type": "boolean", "description": "也检索 .gitignore 忽略的文件与 bin/obj/node_modules 等默认排除目录，默认 false" },
                    "cursor": { "type": "string", "description": "上页返回的 next_cursor；保持搜索参数和文件不变" },
                    "offset": { "type": "integer", "description": "旧参数（仅 content）：跳过的命中文件数，默认 0。续页请用 cursor，非零 offset 不能与之同用" }
                },
                "required": ["pattern"]
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => d.ExecuteGrepSearchAsync(c, t));

    private async Task<PureToolResult> ExecuteGrepSearchAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("pattern", out var patElem) || patElem.GetString() is not { } pattern || string.IsNullOrEmpty(pattern))
            return new PureToolResult(call.Id, false, "缺少必需参数 'pattern'。");

        var relPath = ".";
        if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } p)
            relPath = p;

        string? globPattern = null;
        if (doc.RootElement.TryGetProperty("glob", out var globElem) && globElem.GetString() is { } g)
            globPattern = g;

        var caseSensitive = doc.RootElement.TryGetProperty("case_sensitive", out var csElem) && csElem.ValueKind == JsonValueKind.True;
        var literal = doc.RootElement.TryGetProperty("literal", out var litElem) && litElem.ValueKind == JsonValueKind.True;
        var multiline = doc.RootElement.TryGetProperty("multiline", out var mlElem) && mlElem.ValueKind == JsonValueKind.True;
        var includeIgnored = doc.RootElement.TryGetProperty("include_ignored", out var igElem) && igElem.ValueKind == JsonValueKind.True;

        // 逐行匹配时含换行的模式永远不会命中：直接说明原因，不返回误导性的"未找到"。
        if (!multiline && PatternSpansLines(pattern, literal))
            return new PureToolResult(call.Id, false,
                "pattern 含换行，逐行匹配永远不会命中；跨行检索请加 multiline: true。");

        var contextLines = 0;
        if (doc.RootElement.TryGetProperty("context_lines", out var clElem) && clElem.TryGetInt32(out var cl) && cl > 0)
            // 上限 20：足够覆盖一个完整函数体，同时仍受 max_matches 与输出预算约束。
            contextLines = Math.Clamp(cl, 0, 20);

        var maxMatches = 100;
        if (doc.RootElement.TryGetProperty("max_matches", out var mmElem) && mmElem.TryGetInt32(out var mm) && mm > 0)
            maxMatches = Math.Min(mm, 1000);

        var outputMode = GrepOutputMode.Content;
        if (doc.RootElement.TryGetProperty("output_mode", out var modeElem) && modeElem.ValueKind == JsonValueKind.String)
        {
            outputMode = modeElem.GetString() switch
            {
                "content" => GrepOutputMode.Content,
                "files_with_matches" => GrepOutputMode.FilesWithMatches,
                "count" => GrepOutputMode.Count,
                _ => GrepOutputMode.Content
            };
            if (modeElem.GetString() is not ("content" or "files_with_matches" or "count"))
                return new PureToolResult(call.Id, false, "output_mode 只能是 content、files_with_matches 或 count。");
        }

        // 保留旧的文件偏移；常规续页用游标，不跳过文件内的剩余命中。
        var offset = 0;
        if (doc.RootElement.TryGetProperty("offset", out var offElem) && offElem.TryGetInt32(out var off) && off > 0)
            offset = off;
        // offset 是按命中文件跳过的旧分页，只保留在 content 模式；聚合模式用 cursor。
        if (outputMode != GrepOutputMode.Content && offset != 0)
            return new PureToolResult(call.Id, false, "files_with_matches / count 模式不支持 offset；续页请用 next_cursor。");

        GrepSearchPage.Cursor? cursor = null;
        if (doc.RootElement.TryGetProperty("cursor", out var cursorElem) && cursorElem.ValueKind != JsonValueKind.Null)
        {
            if (offset != 0) return new PureToolResult(call.Id, false, "cursor 不能和非零 offset 同时使用。");
            if (cursorElem.ValueKind != JsonValueKind.String ||
                !GrepSearchPage.Cursor.TryParse(cursorElem.GetString(), out var next) ||
                (next.Line == 0) != (outputMode != GrepOutputMode.Content))
                return new PureToolResult(call.Id, false, "cursor 无效；请传入同一 output_mode 上页返回的 next_cursor 字符串。");
            cursor = next;
        }

        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (targetDir is null) return new PureToolResult(call.Id, false, error);

        var singleFile = File.Exists(targetDir);
        if (!singleFile && !Directory.Exists(targetDir))
            return new PureToolResult(call.Id, false, $"路径不存在：'{relPath}'。");

        GrepSearchPage page;
        try
        {
            page = new GrepSearchPage(new GrepQuery(pattern, caseSensitive, literal, multiline),
                maxMatches, contextLines, offset, cursor, outputMode);
        }
        catch (ArgumentException ex)
        {
            return new PureToolResult(call.Id, false,
                $"正则表达式无效：{ex.Message}\n只想按原文查找（含 ( [ . * 等符号）请加 literal: true。");
        }

        var globMatcher = string.IsNullOrEmpty(globPattern) ? null : BuildWildcardMatcher(globPattern);
        if (ReferenceEquals(globMatcher, NeverMatch))
            return new PureToolResult(call.Id, false, $"无效的 glob 模式：'{globPattern}'。");

        try
        {
            await Task.Run(() =>
            {
                if (singleFile)
                {
                    // 显式单文件不建索引、不看 .gitignore；glob 仍然生效。
                    var relative = Relative(targetDir);
                    if (!GlobAccepts(globMatcher, relative, string.Empty) || !SecurityReadable(targetDir)) return;
                    ScanCandidates([(targetDir, relative)], page, ct);
                    return;
                }
                ScanCandidates(FileCandidates(targetDir, globMatcher, includeIgnored, ct), page, ct);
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
    /// 按顺序消费候选文件：先成批并行预筛（<see cref="GrepSearchPage.Probe"/>），再按原顺序处理：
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
                if (page.CursorNotReached) { page.Scan(source.Current.Full, source.Current.Relative, ct); continue; }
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
                if (probe.Scan) page.Scan(batch[i].Full, batch[i].Relative, ct);
                else if (probe.Count > 0) page.AddAggregate(batch[i].Relative, probe.Count);
            }
            size = Math.Min(size * 2, MaxProbeBatch);
        }
    }

    private const int MaxProbeBatch = 1024;
}
