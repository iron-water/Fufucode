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
            "按正则搜索单文件或目录（遵守 .gitignore）。output_mode 默认 content：返回文件、行号和上下文，页内按命中数排序，用 next_cursor 续页；files_with_matches 只列出命中文件路径、count 列出每个文件的命中数，两者最省 token，适合先扫范围再读具体位置。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string" },
                    "path": { "type": "string", "description": "文件或目录，默认工作区根" },
                    "glob": { "type": "string", "description": "如 *.cs" },
                    "case_sensitive": { "type": "boolean", "description": "默认 false" },
                    "output_mode": { "type": "string", "enum": ["content", "files_with_matches", "count"], "description": "content 返回命中行与上下文（默认）；files_with_matches 只列命中文件路径；count 列出每个文件的命中数。后两者不支持 cursor/offset" },
                    "context_lines": { "type": "integer", "description": "前后各 0–20 行，默认 0" },
                    "max_matches": { "type": "integer", "description": "每页命中行数上限，默认 100；也可能因输出预算提前分页" },
                    "cursor": { "type": "string", "description": "上页返回的 next_cursor；保持搜索参数和文件不变" },
                    "offset": { "type": "integer", "description": "旧参数：跳过的命中文件数，默认 0。续页请用 cursor，非零 offset 不能与之同用" }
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

        // 聚合模式没有逐行游标语义：不接受 cursor/offset，避免模型把两种分页方式混用。
        if (outputMode != GrepOutputMode.Content &&
            (doc.RootElement.TryGetProperty("cursor", out _) || doc.RootElement.TryGetProperty("offset", out _)))
            return new PureToolResult(call.Id, false,
                "files_with_matches / count 模式不支持 cursor 与 offset；需要分页请改用 output_mode: content。");

        // 保留旧的文件偏移；常规续页用游标，不跳过文件内的剩余命中。
        var offset = 0;
        if (doc.RootElement.TryGetProperty("offset", out var offElem) && offElem.TryGetInt32(out var off) && off > 0)
            offset = off;

        GrepSearchPage.Cursor? cursor = null;
        if (doc.RootElement.TryGetProperty("cursor", out var cursorElem))
        {
            if (offset != 0) return new PureToolResult(call.Id, false, "cursor 不能和非零 offset 同时使用。");
            if (cursorElem.ValueKind != JsonValueKind.String ||
                !GrepSearchPage.Cursor.TryParse(cursorElem.GetString(), out var next))
                return new PureToolResult(call.Id, false, "cursor 无效；请传入上页的 next_cursor 字符串。");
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
            page = new GrepSearchPage(pattern, caseSensitive, maxMatches, contextLines, offset, cursor, outputMode);
        }
        catch (ArgumentException ex)
        {
            return new PureToolResult(call.Id, false, $"正则表达式无效：{ex.Message}");
        }

        var globRegex = string.IsNullOrEmpty(globPattern) ? null : BuildWildcardRegex(globPattern);
        if (ReferenceEquals(globRegex, NeverMatch))
            return new PureToolResult(call.Id, false, $"无效的 glob 模式：'{globPattern}'。");

        try
        {
            await Task.Run(() =>
            {
                if (singleFile)
                {
                    // 显式单文件不建索引、不并行，直接逐行扫描；glob 仍然生效。
                    var relative = Relative(targetDir);
                    if (globRegex is not null &&
                        !WildcardMatches(globRegex, Path.GetFileName(relative)) && !WildcardMatches(globRegex, relative))
                        return;
                    if (SecurityReadable(targetDir)) page.Scan(targetDir, relative, ct);
                    return;
                }
                if (!IsWorkspaceRoot(targetDir))
                {
                    // 非根路径直接枚举目标子树。工作区根索引在大型主目录下会触碰所有
                    // 兄弟目录，既拖慢 scoped 查询，也让索引 TTL 产生子目录假阴性。
                    ScanCandidates(EnumerateDirectoryCandidates(targetDir, globRegex, IgnoreMatcher(), ct), page, ct);
                    return;
                }

                var inScope = 0;
                ScanCandidates(IndexedCandidates(targetDir, globRegex, () => inScope++, ct), page, ct);
                if (inScope == 0)
                {
                    // 根目录没有可索引文件时仍做一次真实枚举，保证空/刚创建的
                    // 工作区不会被误报为不存在的搜索范围。
                    ScanCandidates(EnumerateDirectoryCandidates(targetDir, globRegex, IgnoreMatcher(), ct), page, ct);
                }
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
    /// 按顺序消费候选文件：先成批并行预筛（<see cref="GrepSearchPage.MayMatch"/>），再按原顺序只把
    /// 可能命中的文件交给串行 <see cref="GrepSearchPage.Scan"/>。预筛只有假阳性，所以输出与逐个
    /// 串行扫描逐字节一致；批量从 32 倍增到 1024，命中多、早停的查询只多读一小批文件。
    /// cursor 未到达前直接串行（Scan 对游标文件之前的文件立即返回，游标文件必须原样扫描）。
    /// </summary>
    private static void ScanCandidates(IEnumerable<(string Full, string Relative)> candidates, GrepSearchPage page,
        CancellationToken ct)
    {
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount };
        var batch = new List<(string Full, string Relative)>(MaxProbeBatch);
        var mayMatch = new bool[MaxProbeBatch];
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
                Parallel.For(0, batch.Count, options, i => mayMatch[i] = page.MayMatch(batch[i].Full, ct));
            }
            catch (AggregateException error) when (error.InnerExceptions.FirstOrDefault(e =>
                e is RegexMatchTimeoutException or OperationCanceledException) is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
            }

            for (var i = 0; i < batch.Count && !page.Done; i++)
                if (mayMatch[i]) page.Scan(batch[i].Full, batch[i].Relative, ct);
            size = Math.Min(size * 2, MaxProbeBatch);
        }
    }

    private const int MaxProbeBatch = 1024;

    /// <summary>
    /// 工作区根检索用 30 秒 TTL 索引。<paramref name="inScope"/> 统计目标子树在索引里的条目数：
    /// 为 0 表示目录是索引建立之后才出现/写入的（比如 run_command 或外部进程刚生成的文件），
    /// 此时索引给不出可信结果，调用方必须回退磁盘真实枚举，否则"未找到匹配项"是假阴性。
    /// 计数在 glob 过滤之前，避免 glob 无命中被误判为目录缺失。
    /// </summary>
    private IEnumerable<(string Full, string Relative)> IndexedCandidates(string targetDir, Regex? globRegex,
        Action inScope, CancellationToken ct)
    {
        var prefix = Relative(targetDir).TrimEnd('/');
        if (prefix == ".") prefix = string.Empty;
        var prefixWithSeparator = prefix.Length == 0 ? string.Empty : prefix + "/";

        foreach (var relative in WorkspaceFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (prefixWithSeparator.Length > 0 &&
                !relative.StartsWith(prefixWithSeparator, StringComparison.Ordinal)) continue;
            inScope();

            var fileName = Path.GetFileName(relative);
            if (globRegex is not null &&
                !WildcardMatches(globRegex, fileName) && !WildcardMatches(globRegex, relative))
                continue;

            var full = Path.Combine(_workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!SecurityReadable(full)) continue;
            yield return (full, relative);
        }
    }

    /// <summary>
    /// 磁盘真实枚举：每层先按序号序给文件，再按序号序深入子目录（深度优先，与旧的递归扫描同序，
    /// cursor 依赖此顺序）。惰性产出，早停时不触碰剩余目录。
    /// </summary>
    private IEnumerable<(string Full, string Relative)> EnumerateDirectoryCandidates(string root, Regex? globRegex,
        GitIgnoreMatcher ignore, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var currentDir = pending.Pop();
            string[] files;
            try
            {
                files = Directory.EnumerateFiles(currentDir).Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception error) when (IsTraversalFailure(error))
            {
                // 目录在遍历中被删除或权限变化：停止该目录，继续其它分支。
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!SecurityReadable(file)) continue;
                var relative = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                if (ignore.IsIgnored(relative)) continue;
                if (globRegex is not null &&
                    !WildcardMatches(globRegex, Path.GetFileName(file)) && !WildcardMatches(globRegex, relative))
                    continue;
                yield return (file, relative);
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir).Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception error) when (IsTraversalFailure(error))
            {
                continue;
            }

            // 栈后进先出：逆序压栈，保证按序号序深入。
            for (var i = subDirs.Length - 1; i >= 0; i--)
                if (IsTraversableDirectory(subDirs[i], ignore)) pending.Push(subDirs[i]);
        }
    }

    private bool IsTraversableDirectory(string subDir, GitIgnoreMatcher ignore)
    {
        try
        {
            if (ExcludedDirectories.Contains(Path.GetFileName(subDir)) || !SecurityReadable(subDir)) return false;
            // 不跟随目录符号链接/联接，避免扫描到工作区外或形成环。
            if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return !ignore.IsIgnored(Relative(subDir) + "/");
        }
        catch (Exception error) when (IsTraversalFailure(error))
        {
            return false;
        }
    }

    private static bool IsTraversalFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
