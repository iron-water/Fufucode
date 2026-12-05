using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Fufucode.Core.Backend;

/// <summary>grep_search 与 glob_files 共用的工作区遍历与通配符匹配。</summary>
public sealed partial class ProductionToolDispatcher
{
    /// <summary>
    /// 检索候选文件（有序、惰性）：起点是工作区根时走索引，索引为空则回退磁盘枚举；子目录直接枚举该子树
    /// （工作区根索引在大型主目录下会触碰所有兄弟目录，既拖慢 scoped 查询，也让索引 TTL 产生子目录假阴性）。
    /// </summary>
    private IEnumerable<(string Full, string Relative)> FileCandidates(string directory, Regex? globRegex,
        CancellationToken ct)
    {
        if (IsWorkspaceRoot(directory))
        {
            var indexed = false;
            foreach (var candidate in IndexedCandidates(globRegex, () => indexed = true, ct)) yield return candidate;
            if (indexed) yield break;
        }
        foreach (var candidate in EnumerateDirectoryCandidates(directory, globRegex, IgnoreMatcher(), ct))
            yield return candidate;
    }

    /// <summary>
    /// 工作区根检索用 30 秒 TTL 索引。<paramref name="indexed"/> 在每个索引条目上调用（glob 过滤之前）：
    /// 一次都没调用表示索引为空（根目录是索引建立之后才写入的，比如 run_command 刚生成的文件），
    /// 此时索引给不出可信结果，调用方必须回退磁盘真实枚举，否则"未找到"是假阴性。
    /// </summary>
    private IEnumerable<(string Full, string Relative)> IndexedCandidates(Regex? globRegex, Action indexed,
        CancellationToken ct)
    {
        foreach (var relative in WorkspaceFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            indexed();
            if (!GlobAccepts(globRegex, relative, string.Empty)) continue;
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
        var scope = ScopePrefix(root);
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
                if (!GlobAccepts(globRegex, relative, scope)) continue;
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

    /// <summary>
    /// 文件名、工作区相对路径、相对检索起点（<paramref name="scope"/>，带尾 <c>/</c>，根为空）的路径，
    /// 任一与通配符匹配即接受：<c>path: "src", pattern: "app/*.cs"</c> 与 <c>"src/app/*.cs"</c> 等价。
    /// </summary>
    private static bool GlobAccepts(Regex? regex, string relative, string scope) =>
        regex is null || regex.IsMatch(Path.GetFileName(relative)) || regex.IsMatch(relative) ||
        (scope.Length > 0 && relative.StartsWith(scope, PathComparison) && regex.IsMatch(relative.AsSpan(scope.Length)));

    /// <summary>检索起点相对工作区根的前缀（带尾 <c>/</c>）；起点是根时为空。</summary>
    private string ScopePrefix(string directory)
    {
        var relative = Relative(directory).TrimEnd('/');
        return relative is "." or "" ? string.Empty : relative + "/";
    }
}
