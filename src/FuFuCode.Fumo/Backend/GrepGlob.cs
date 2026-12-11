using System;
using System.Collections.Generic;
using System.IO;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 遍历期的候选文件过滤（grep_search 与 glob_files 共用）。<see cref="Accept"/> 只看工作区相对路径，
/// 与遍历顺序、索引与否无关，保证同一查询在任何起点都得到同一结果集。
/// </summary>
internal abstract class CandidateFilter
{
    /// <summary>不过滤。</summary>
    public static readonly CandidateFilter All = new AcceptAll();

    public abstract bool Accept(string relative);

    private sealed class AcceptAll : CandidateFilter
    {
        public override bool Accept(string relative) => true;
    }
}

/// <summary>
/// glob_files 的通配符过滤：文件名、工作区相对路径、相对检索起点三者任一命中即接受
/// （<c>path: "src", pattern: "app/*.cs"</c> 与 <c>"src/app/*.cs"</c> 等价）。
/// </summary>
internal sealed class WildcardCandidateFilter(GlobMatcher matcher, string scope) : CandidateFilter
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public override bool Accept(string relative) =>
        matcher.IsMatch(Path.GetFileName(relative.AsSpan())) || matcher.IsMatch(relative) ||
        (scope.Length > 0 && relative.StartsWith(scope, PathComparison) && matcher.IsMatch(relative.AsSpan(scope.Length)));
}

/// <summary>
/// grep_search 的文件过滤，语义对齐 ripgrep：<c>--glob</c> 按 gitignore 规则匹配相对检索起点的路径
/// （不含 <c>/</c> 的模式在任意深度匹配文件名，含 <c>/</c> 的模式锚定在检索起点），<c>!</c> 前缀排除，
/// 同一条模式串内后出现者覆盖前者，且存在正向模式时未命中任何正向模式的路径被排除。
/// <c>--type</c> 先按预置类型表筛扩展名。
/// </summary>
internal sealed class GrepCandidateFilter : CandidateFilter
{
    private readonly (GlobMatcher Matcher, bool Negated)[] _globs;
    private readonly GlobMatcher[] _types;
    private readonly bool _hasPositiveGlob;
    private readonly string _scope;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private GrepCandidateFilter((GlobMatcher, bool)[] globs, GlobMatcher[] types, string scope)
    {
        _globs = globs;
        _types = types;
        _scope = scope;
        foreach (var (_, negated) in globs) _hasPositiveGlob |= !negated;
    }

    /// <param name="globs">
    /// <c>glob</c> 参数原文；返回 false 时 <paramref name="error"/> 是错误的模式。
    /// </param>
    /// <param name="scope">检索起点相对工作区根的前缀，带尾 <c>/</c>；起点是根时为空。</param>
    public static bool TryCreate(IReadOnlyList<string> globs, IReadOnlyList<string> types, string scope,
        out GrepCandidateFilter filter, out string? error)
    {
        filter = null!;
        error = null;
        var rules = new List<(GlobMatcher, bool)>(globs.Count);
        foreach (var raw in globs)
        {
            var text = raw.Replace('\\', '/');
            var negated = text.StartsWith('!');
            if (negated) text = text[1..];
            if (text.Length == 0)
            {
                error = "glob 不能是空字符串或单独的 '!'。";
                return false;
            }
            var matcher = GlobMatcher.TryParseGlob(text, anchored: text.Contains('/'),
                ignoreCase: OperatingSystem.IsWindows());
            if (matcher is null)
            {
                error = $"无效的 glob 模式：'{raw}'。";
                return false;
            }
            rules.Add((matcher, negated));
        }

        var typeMatchers = new List<GlobMatcher>(types.Count);
        foreach (var raw in types)
        {
            var name = raw.Trim();
            var negated = name.StartsWith('!');
            if (negated) name = name[1..];
            if (!GrepFileTypes.Table.TryGetValue(name, out var extensions))
            {
                error = $"未知的 type '{raw}'；支持：" + string.Join('、', GrepFileTypes.Table.Keys) + "。";
                return false;
            }
            if (negated) continue; // 排除类型由调用方转成 !*.ext glob，这里只收集包含集
            foreach (var extension in extensions)
            {
                var matcher = GlobMatcher.TryParseGlob(extension, anchored: false,
                    ignoreCase: OperatingSystem.IsWindows());
                if (matcher is not null) typeMatchers.Add(matcher);
            }
        }
        filter = new GrepCandidateFilter(rules.ToArray(), typeMatchers.ToArray(), scope);
        return true;
    }

    public override bool Accept(string relative)
    {
        var path = relative.AsSpan();
        if (_scope.Length > 0)
        {
            if (!relative.StartsWith(_scope, PathComparison)) return false;
            path = path[_scope.Length..];
        }
        if (_types.Length > 0)
        {
            var typed = false;
            foreach (var matcher in _types)
                if (matcher.IsMatch(path)) { typed = true; break; }
            if (!typed) return false;
        }
        if (_globs.Length == 0) return true;
        bool? decision = null;
        foreach (var (matcher, negated) in _globs)
            if (matcher.IsMatch(path)) decision = !negated;
        return decision ?? !_hasPositiveGlob;
    }
}

/// <summary>rg <c>--type</c> 的预置类型表（按本仓库与常见栈裁剪，未知名字如实报错）。</summary>
internal static class GrepFileTypes
{
    public static readonly IReadOnlyDictionary<string, string[]> Table =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["cs"] = ["*.cs"],
            ["csproj"] = ["*.csproj"],
            ["props"] = ["*.props", "*.targets"],
            ["sln"] = ["*.sln", "*.slnx"],
            ["ts"] = ["*.ts", "*.tsx", "*.mts", "*.cts"],
            ["js"] = ["*.js", "*.jsx", "*.mjs", "*.cjs"],
            ["json"] = ["*.json", "*.jsonc", "*.jsonl"],
            ["md"] = ["*.md", "*.mdx"],
            ["xml"] = ["*.xml", "*.xsd", "*.resx", "*.plist"],
            ["xaml"] = ["*.xaml", "*.axaml"],
            ["html"] = ["*.html", "*.htm", "*.cshtml", "*.razor"],
            ["css"] = ["*.css", "*.scss", "*.sass", "*.less"],
            ["yaml"] = ["*.yml", "*.yaml"],
            ["toml"] = ["*.toml"],
            ["ini"] = ["*.ini", "*.cfg", "*.conf", "*.properties"],
            ["py"] = ["*.py", "*.pyi"],
            ["rs"] = ["*.rs"],
            ["go"] = ["*.go"],
            ["java"] = ["*.java"],
            ["kt"] = ["*.kt", "*.kts"],
            ["swift"] = ["*.swift"],
            ["rb"] = ["*.rb"],
            ["php"] = ["*.php"],
            ["dart"] = ["*.dart"],
            ["lua"] = ["*.lua"],
            ["c"] = ["*.c", "*.h"],
            ["cpp"] = ["*.cc", "*.cpp", "*.cxx", "*.hh", "*.hpp", "*.hxx"],
            ["sh"] = ["*.sh", "*.bash", "*.zsh", "*.fish"],
            ["ps1"] = ["*.ps1", "*.psm1", "*.psd1"],
            ["bat"] = ["*.bat", "*.cmd"],
            ["sql"] = ["*.sql"],
            ["proto"] = ["*.proto"],
            ["graphql"] = ["*.graphql", "*.gql"],
            ["txt"] = ["*.txt", "*.text"],
            ["log"] = ["*.log"],
            ["diff"] = ["*.diff", "*.patch"],
            ["vue"] = ["*.vue"],
            ["svelte"] = ["*.svelte"],
            ["ipynb"] = ["*.ipynb"],
        };
}
