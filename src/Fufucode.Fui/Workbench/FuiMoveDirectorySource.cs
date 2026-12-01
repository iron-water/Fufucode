using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Fufucode.Core;

namespace Fufucode.Fui;

/// <summary>
/// 参考 oh-my-pi <c>move-directory-source.ts</c> 的目录解析与联想引擎：
/// 在 <c>/move</c> 选择器里把既有「分区 → 项目」列表与实时文件系统目录导航融合，
/// 支持相对路径、<c>..</c>、<c>~</c>、隐藏目录和 Tab 钻取子目录。
/// </summary>
internal static class FuiMoveDirectorySource
{
    private const int MaxSuggestions = 12;

    internal static bool LooksLikePath(string query)
    {
        var q = StripQuotes(query);
        if (q.Length == 0) return false;
        return q == "~" || q.StartsWith("~/", StringComparison.Ordinal) || q.StartsWith("~\\", StringComparison.Ordinal) ||
               q == "." || q == ".." || q.StartsWith("./", StringComparison.Ordinal) || q.StartsWith(".\\", StringComparison.Ordinal) ||
               q.StartsWith("../", StringComparison.Ordinal) || q.StartsWith("..\\", StringComparison.Ordinal) ||
               q.Contains('/') || q.Contains('\\') ||
               (q.Length >= 2 && char.IsLetter(q[0]) && q[1] == ':');
    }

    internal static IReadOnlyList<FuiChoice> BuildDynamicChoices(
        string query,
        string currentProjectPath,
        IReadOnlyList<FuiChoice> baseProjectChoices)
    {
        var raw = StripQuotes(query);
        if (raw.Length == 0 || !LooksLikePath(raw))
            return baseProjectChoices;

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var currentNorm = NormalizeQuiet(currentProjectPath);

        // 建立既有项目路径索引，方便把已登记目录直接识别为既有项目（含所属分区信息）。
        var projectByPath = new Dictionary<string, FuiChoice>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var choice in baseProjectChoices)
        {
            if (FuiChoiceGroups.IsGroup(choice) || !choice.Value.StartsWith("project:", StringComparison.Ordinal))
                continue;
            var pathFromDetail = ExtractPath(choice);
            if (pathFromDetail is { Length: > 0 })
            {
                var norm = NormalizeQuiet(pathFromDetail);
                if (norm.Length > 0) projectByPath.TryAdd(norm, choice);
            }
        }

        var results = new List<FuiChoice>(MaxSuggestions + 6);
        string? resolved = null;
        try { resolved = PersistentSessionManager.ResolveMoveDirectoryPath(raw, currentProjectPath); }
        catch { }

        if (resolved is { Length: > 0 })
        {
            var isCurrent = string.Equals(resolved, currentNorm, cmp);
            var folderName = Path.GetFileName(resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(folderName)) folderName = resolved;

            if (Directory.Exists(resolved))
            {
                if (!isCurrent)
                {
                    if (projectByPath.TryGetValue(resolved, out var existing))
                    {
                        results.Add(new FuiChoice(
                            existing.Value,
                            $"📁 移入已有项目：{existing.Label}",
                            $"{existing.Detail ?? resolved} · 按 Enter 直接移入",
                            SearchText: $"{raw} {resolved} {existing.Label} {existing.SearchText}"));
                    }
                    else
                    {
                        results.Add(new FuiChoice(
                            "path:" + resolved,
                            $"📁 新建项目并移入：{folderName}",
                            $"{resolved} · 目录尚未建项，按 Enter 自动建立项目并移入当前会话",
                            SearchText: $"{raw} {resolved} {folderName}"));
                    }
                }
            }
            else if (!File.Exists(resolved))
            {
                var parent = Path.GetDirectoryName(resolved);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    results.Add(new FuiChoice(
                        "mkdir:" + resolved,
                        $"＋ 创建目录并新建项目：{folderName}",
                        $"{resolved} · 目录不存在，按 Enter 创建目录、自动建项并移入",
                        SearchText: $"{raw} {resolved} {folderName}"));
                }
            }
        }

        // 列举匹配的子目录（镜像 OMP searchDirectories：支持隐藏目录与前缀过滤）。
        foreach (var child in SearchSubdirectories(raw, currentProjectPath, MaxSuggestions))
        {
            if (resolved is not null && string.Equals(child.FullPath, resolved, cmp)) continue;
            if (string.Equals(child.FullPath, currentNorm, cmp)) continue;
            var isKnown = projectByPath.TryGetValue(child.FullPath, out var known);
            var value = isKnown ? known!.Value : "path:" + child.FullPath;
            var label = isKnown ? $"📁 {child.Name}/  [已有项目]" : $"📁 {child.Name}/";
            var detail = isKnown
                ? $"{known!.Detail ?? child.FullPath} · Enter 移入，Tab 进入子目录"
                : $"{child.FullPath} · Enter 自动建项并移入，Tab 进入子目录";
            results.Add(new FuiChoice(
                value,
                label,
                detail,
                SearchText: $"{raw} {child.FullPath} {child.Name}"));
        }

        if (results.Count == 0) return baseProjectChoices;

        // 保留可匹配的既有项目供模糊搜索（附在目录项之后）。
        foreach (var choice in baseProjectChoices)
        {
            if (FuiChoiceGroups.IsGroup(choice)) continue;
            results.Add(choice);
        }
        return results;
    }

    internal static string? TryExtractDrillPath(FuiChoice choice)
    {
        if (choice.Value.StartsWith("path:", StringComparison.Ordinal))
            return choice.Value["path:".Length..];
        if (choice.Value.StartsWith("mkdir:", StringComparison.Ordinal))
            return choice.Value["mkdir:".Length..];
        if (choice.Value.StartsWith("project:", StringComparison.Ordinal))
            return ExtractPath(choice);
        return null;
    }

    private static List<(string FullPath, string Name)> SearchSubdirectories(string prefix, string cwd, int max)
    {
        var norm = prefix.Replace('\\', '/');
        var slashIdx = norm.LastIndexOf('/');
        string baseDir;
        string filter;
        if (slashIdx < 0)
        {
            baseDir = cwd;
            filter = norm;
        }
        else
        {
            var basePart = norm[..(slashIdx + 1)];
            filter = norm[(slashIdx + 1)..];
            try { baseDir = PersistentSessionManager.ResolveMoveDirectoryPath(basePart, cwd); }
            catch { return []; }
        }

        var includeHidden = filter.StartsWith('.');
        if (!includeHidden)
        {
            try
            {
                var exact = PersistentSessionManager.ResolveMoveDirectoryPath(prefix, cwd);
                if (Directory.Exists(exact))
                {
                    baseDir = exact;
                    filter = "";
                }
            }
            catch { }
        }

        if (!Directory.Exists(baseDir)) return [];

        var list = new List<(string FullPath, string Name)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(baseDir))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name)) continue;
                if (!includeHidden && name.StartsWith('.')) continue;
                if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add((Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)), name));
            }
        }
        catch { }

        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        if (list.Count > max) list.RemoveRange(max, list.Count - max);
        return list;
    }

    private static string? ExtractPath(FuiChoice choice)
    {
        if (string.IsNullOrWhiteSpace(choice.Detail)) return null;
        // Detail 的最后一段（或按 " · " 分隔中可识别为绝对路径的段）存放完整路径。
        var parts = choice.Detail.Split(" · ", StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            var part = parts[i].Trim();
            if (Path.IsPathFullyQualified(part)) return part;
        }
        return null;
    }

    private static string StripQuotes(string s)
    {
        var t = s.Trim();
        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
            return t[1..^1].Trim();
        return t;
    }

    private static string NormalizeQuiet(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path; }
    }
}
