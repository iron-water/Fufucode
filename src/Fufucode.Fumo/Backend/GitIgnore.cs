using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Fufucode.Core.Backend;

/// <summary>
/// 一份 .gitignore（或 .git/info/exclude）的规则，按 git 语义只判断路径本身：
/// 被忽略的目录靠遍历时不下钻来排除其后代，所以显式指定被忽略目录内的路径时，其内容仍可检索（同 ripgrep）。
/// 支持注释、<c>\#</c>/<c>\!</c> 转义、取反、只对目录生效的尾 <c>/</c>、锚定（含 <c>/</c>）、
/// <c>**</c>、<c>*</c>、<c>?</c>、<c>[...]</c>。
/// </summary>
internal sealed class GitIgnoreRules
{
    private static readonly RegexOptions Options = RegexOptions.NonBacktracking |
        (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);

    private readonly List<(Regex Regex, bool Negate)> _rules;
    private GitIgnoreRules(List<(Regex, bool)> rules) => _rules = rules;

    public static readonly GitIgnoreRules Empty = new([]);
    public bool IsEmpty => _rules.Count == 0;

    public static GitIgnoreRules Parse(IEnumerable<string> lines)
    {
        var rules = new List<(Regex, bool)>();
        foreach (var raw in lines)
        {
            var line = TrimTrailingSpaces(raw);
            if (line.Length == 0 || line[0] == '#') continue;
            var negate = line[0] == '!';
            if (negate) line = line[1..];
            else if (line.StartsWith(@"\!", StringComparison.Ordinal) || line.StartsWith(@"\#", StringComparison.Ordinal))
                line = line[1..];
            var directoryOnly = line.EndsWith('/');
            if (directoryOnly) line = line.TrimEnd('/');
            if (line.Length == 0) continue;
            // 开头或中间含 / 的规则相对 .gitignore 所在目录锚定；否则在任意深度匹配。
            var anchored = line.Contains('/');
            line = line.TrimStart('/');
            if (Translate(line) is not { } body) continue;
            var prefix = anchored ? string.Empty : "(?:.*/)?";
            try
            {
                rules.Add((new Regex("^" + prefix + body + (directoryOnly ? "/" : "/?") + "$", Options,
                    TimeSpan.FromSeconds(1)), negate));
            }
            catch (ArgumentException) { }
        }
        return new GitIgnoreRules(rules);
    }

    /// <summary>最后一条命中的规则决定结果；没有规则命中返回 null（交给外层 .gitignore）。</summary>
    public bool? Match(ReadOnlySpan<char> path)
    {
        bool? result = null;
        foreach (var (regex, negate) in _rules)
            if (regex.IsMatch(path)) result = !negate;
        return result;
    }

    private static string TrimTrailingSpaces(string line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] is ' ' or '\t' or '\r' && !(end > 1 && line[end - 2] == '\\')) end--;
        return line[..end].Replace(@"\ ", " ");
    }

    private static string? Translate(string pattern)
    {
        var regex = new StringBuilder(pattern.Length * 2);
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
                case '\\' when i + 1 < pattern.Length:
                    regex.Append(Regex.Escape(pattern[++i].ToString()));
                    break;
                case '[':
                {
                    var close = pattern.IndexOf(']', Math.Min(i + 2, pattern.Length - 1));
                    if (close < 0) return null;
                    var set = pattern[(i + 1)..close];
                    var negate = set.Length > 0 && set[0] is '!' or '^';
                    if (negate) set = set[1..];
                    if (set.Length == 0) return null;
                    regex.Append('[').Append(negate ? "^/" : "").Append(set.Replace(@"\", @"\\").Replace("[", @"\[")).Append(']');
                    i = close;
                    break;
                }
                default: regex.Append(Regex.Escape(c.ToString())); break;
            }
        }
        return regex.ToString();
    }
}

/// <summary>
/// 从工作区根到当前目录的 .gitignore 分层（不可变，子目录在父层上追加）。
/// 深层规则覆盖浅层，层内最后命中者生效；每层只用相对该层目录的路径匹配。
/// </summary>
internal sealed class IgnoreStack
{
    public static readonly IgnoreStack None = new([]);
    private readonly (string Base, GitIgnoreRules Rules)[] _layers;
    private IgnoreStack((string, GitIgnoreRules)[] layers) => _layers = layers;

    public static IgnoreStack Root(GitIgnoreRules rules) => rules.IsEmpty ? None : new([(string.Empty, rules)]);

    /// <param name="baseRelative">该层目录相对工作区根的路径，带尾 <c>/</c>。</param>
    public IgnoreStack With(string baseRelative, GitIgnoreRules rules)
    {
        if (rules.IsEmpty) return this;
        var layers = new (string, GitIgnoreRules)[_layers.Length + 1];
        _layers.CopyTo(layers, 0);
        layers[^1] = (baseRelative, rules);
        return new IgnoreStack(layers);
    }

    /// <param name="relative">相对工作区根、正斜杠；目录带尾 <c>/</c>。</param>
    public bool IsIgnored(string relative)
    {
        var ignored = false;
        foreach (var (baseRelative, rules) in _layers)
        {
            if (baseRelative.Length > 0 &&
                !relative.StartsWith(baseRelative, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;
            if (rules.Match(relative.AsSpan(baseRelative.Length)) is { } decision) ignored = decision;
        }
        return ignored;
    }
}
