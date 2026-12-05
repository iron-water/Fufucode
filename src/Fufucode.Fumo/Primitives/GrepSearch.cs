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
                if (!singleFile && !IsWorkspaceRoot(targetDir))
                {
                    // 非根路径直接扫描目标子树。工作区根索引在大型主目录下会触碰所有
                    // 兄弟目录，既拖慢 scoped 查询，也让索引 TTL 产生子目录假阴性。
                    SearchDirectoryRecursive(targetDir, globRegex, page, IgnoreMatcher(), ct);
                    return;
                }

                var indexed = SearchIndexedFiles(targetDir, globRegex, page, ct, singleFile);
                if (!singleFile && !indexed)
                {
                    // 根目录没有可索引文件时仍做一次真实枚举，保证空/刚创建的
                    // 工作区不会被误报为不存在的搜索范围。
                    SearchDirectoryRecursive(targetDir, globRegex, page, IgnoreMatcher(), ct);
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
    /// 按 30 秒 TTL 的工作区索引检索。返回 false 表示目标子树在索引里**完全没有条目**
    /// （目录是索引建立之后才出现/写入的，比如 run_command 或外部进程刚生成的文件）：
    /// 此时索引给不出可信的"跳过了哪些大文件"，调用方必须回退磁盘真实枚举，
    /// 否则"未找到匹配项"是假阴性。前缀判定在 glob 过滤之前，避免 glob 无命中被误判为目录缺失。
    /// </summary>
    private bool SearchIndexedFiles(string targetDir, Regex? globRegex, GrepSearchPage page,
        CancellationToken ct, bool singleFile = false)
    {
        var prefix = Relative(targetDir).TrimEnd('/');
        if (prefix == ".") prefix = string.Empty;
        var prefixWithSeparator = prefix.Length == 0 ? string.Empty : prefix + "/";
        var inScope = 0;

        // Explicit file searches must not build/enumerate the whole workspace index.
        foreach (var relative in singleFile ? new[] { Relative(targetDir) } : WorkspaceFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (page.Done) break;
            if (!singleFile && prefixWithSeparator.Length > 0 &&
                !relative.StartsWith(prefixWithSeparator, StringComparison.Ordinal)) continue;
            inScope++;

            var fileName = Path.GetFileName(relative);
            if (globRegex is not null &&
                !WildcardMatches(globRegex, fileName) && !WildcardMatches(globRegex, relative))
                continue;

            var full = Path.Combine(_workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!SecurityReadable(full)) continue;
            page.Scan(full, relative, ct);
        }

        return inScope > 0;
    }

    private void SearchDirectoryRecursive(string currentDir, Regex? globRegex, GrepSearchPage page,
        GitIgnoreMatcher ignore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (page.Done) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Done) return;

                if (!SecurityReadable(file)) continue;
                var fileName = Path.GetFileName(file);
                var relative = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                if (ignore.IsIgnored(relative)) continue;
                if (globRegex is not null &&
                    !WildcardMatches(globRegex, fileName) && !WildcardMatches(globRegex, relative))
                    continue;

                page.Scan(file, relative, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (RegexMatchTimeoutException) { throw; }
        catch
        {
            // 目录在遍历中被删除或权限变化：停止该目录，继续其它分支。
            return;
        }

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(currentDir).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Done) return;

                var dirName = Path.GetFileName(subDir);
                if (ExcludedDirectories.Contains(dirName) || !SecurityReadable(subDir)) continue;
                // 不跟随目录符号链接/联接，避免扫描到工作区外或形成环。
                if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (ignore.IsIgnored(Relative(subDir) + "/")) continue;

                SearchDirectoryRecursive(subDir, globRegex, page, ignore, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (RegexMatchTimeoutException) { throw; }
        catch { }
    }
}
