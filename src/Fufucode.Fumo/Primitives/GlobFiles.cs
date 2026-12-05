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
    private static readonly Primitive GlobFiles = new(new(new("glob_files",
            "递归按通配符找文件，遵守 .gitignore，返回相对路径。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string", "description": "如 **/*.cs" },
                    "path": { "type": "string", "description": "起始目录，默认工作区根" },
                    "max_results": { "type": "integer", "description": "默认 100" }
                },
                "required": ["pattern"]
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => Task.Run(() => d.ExecuteGlobFiles(c, t), t));

    private PureToolResult ExecuteGlobFiles(PureToolCall call, CancellationToken ct)
    {
        using var span = PerfTracer.Step("tool.glob", "tool", "glob_files");
        var relPath = ".";
        var pattern = "*";
        var maxResults = 100;

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("pattern", out var patElem) && patElem.GetString() is { } p && !string.IsNullOrWhiteSpace(p))
                pattern = p;
            if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } path)
                relPath = path;
            if (doc.RootElement.TryGetProperty("max_results", out var mrElem) && mrElem.TryGetInt32(out var mr) && mr > 0)
                maxResults = Math.Min(mr, 1000);
        }
        catch (JsonException ex)
        {
            span.Fail("invalid_arguments");
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        span.Tag("path", relPath);
        span.Tag("pattern", pattern);
        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (targetDir is null) { span.Fail("path_rejected"); return new PureToolResult(call.Id, false, error); }

        if (!Directory.Exists(targetDir))
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");

        var globRegex = BuildWildcardRegex(pattern);
        if (ReferenceEquals(globRegex, NeverMatch))
            return new PureToolResult(call.Id, false, $"无效的通配符模式：'{pattern}'。");

        var matched = new List<string>();
        {
            using var scanSpan = PerfTracer.Step("tool.glob.scan");
            if (IsWorkspaceRoot(targetDir))
            {
                foreach (var relative in WorkspaceFiles(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (matched.Count >= maxResults) break;
                    if (!SecurityReadable(Path.Combine(_workspaceRoot, relative))) continue;
                    var fileName = Path.GetFileName(relative);
                    if (WildcardMatches(globRegex, fileName) || WildcardMatches(globRegex, relative))
                        matched.Add(relative);
                }
            }
            else
            {
                // 指定子目录时只枚举该子树；不先构建工作区根索引。
                EnumerateGlobRecursive(targetDir, globRegex, maxResults, matched, IgnoreMatcher(), ct);
            }
            matched.Sort(StringComparer.Ordinal);
            scanSpan.Tag("matched", matched.Count);
            scanSpan.Tag("truncated", matched.Count >= maxResults);
        }

        if (matched.Count == 0)
            return new PureToolResult(call.Id, true, "未找到匹配文件。");

        var output = string.Join("\n", matched);
        if (matched.Count >= maxResults)
            output +=
                $"\n[已达到最大数量（{maxResults} 条），列表被截断。收窄方式：让 pattern 更具体（如 src/**/*.cs）、" +
                "指定更小的 path，或提高 max_results 后重试]";

        return new PureToolResult(call.Id, true, output);
    }

    private void EnumerateGlobRecursive(string currentDir, Regex? regex, int maxResults, List<string> results, GitIgnoreMatcher ignore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (results.Count >= maxResults) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) return;

                var fileName = Path.GetFileName(file);
                var rel = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                if (!SecurityReadable(file)) continue;
                if (ignore.IsIgnored(rel)) continue;
                if (WildcardMatches(regex, fileName) || WildcardMatches(regex, rel))
                {
                    results.Add(rel);
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(currentDir))
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) return;

                var dirName = Path.GetFileName(subDir);
                if (ExcludedDirectories.Contains(dirName) || !SecurityReadable(subDir)) continue;
                if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (ignore.IsIgnored(Relative(subDir) + "/")) continue;

                EnumerateGlobRecursive(subDir, regex, maxResults, results, ignore, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    private static readonly Regex NeverMatch = new("[^\\s\\S]", RegexOptions.None, TimeSpan.FromSeconds(1));

    /// <summary>
    /// 预编译通配符正则；null 表示匹配任意路径，NeverMatch 表示模式非法。
    /// 支持 <c>**/</c>、<c>**</c>、<c>*</c>、<c>?</c>（不跨目录）、<c>{a,b}</c>（可嵌套）、<c>[abc]</c>/<c>[!abc]</c>；
    /// <c>\</c> 视为路径分隔符（相对路径统一用 <c>/</c>）。
    /// </summary>
    private static Regex? BuildWildcardRegex(string pattern)
    {
        if (pattern is "*" or "**/*" or "**") return null;
        if (TranslateWildcard(pattern.Replace('\\', '/')) is not { } body) return NeverMatch;
        var options = RegexOptions.NonBacktracking;
        if (OperatingSystem.IsWindows()) options |= RegexOptions.IgnoreCase;
        try { return new Regex("^" + body + "$", options, TimeSpan.FromSeconds(1)); }
        catch { return NeverMatch; }
    }

    /// <summary>通配符到正则体的逐字符翻译；括号不配对返回 null。</summary>
    private static string? TranslateWildcard(string pattern)
    {
        var regex = new StringBuilder(pattern.Length * 2);
        var depth = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/') { i++; regex.Append("(?:.*/)?"); }
                    else regex.Append(".*");
                    break;
                case '*': regex.Append("[^/]*"); break;
                case '?': regex.Append("[^/]"); break;
                case '{': depth++; regex.Append("(?:"); break;
                case '}' when depth > 0: depth--; regex.Append(')'); break;
                case ',' when depth > 0: regex.Append('|'); break;
                case '[':
                {
                    var close = pattern.IndexOf(']', i + 2 < pattern.Length ? i + 2 : pattern.Length - 1);
                    if (close < 0) return null;
                    var set = pattern[(i + 1)..close];
                    var negate = set.StartsWith('!') || set.StartsWith('^');
                    if (negate) set = set[1..];
                    if (set.Length == 0) return null;
                    regex.Append('[').Append(negate ? "^/" : "")
                        .Append(set.Replace(@"\", @"\\").Replace("[", @"\[")).Append(']');
                    i = close;
                    break;
                }
                default: regex.Append(Regex.Escape(c.ToString())); break;
            }
        }
        return depth == 0 ? regex.ToString() : null;
    }

    private static bool WildcardMatches(Regex? regex, string input) => regex is null || regex.IsMatch(input);
}
