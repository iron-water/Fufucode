using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Security;

/// <summary>
/// 一次需要用户确认的写入隔离外执行请求。携带模型声明的意图、理由与可选的可复用简单命令前缀；
/// 用户选择本会话允许且 <see cref="AllowsSession"/> 为 true 时调用 <see cref="RequestSessionGrant"/>。
/// </summary>
public sealed class CommandEscalationApproval(
    string command,
    string? justification,
    string? description,
    IReadOnlyList<string>? prefixRule)
{
    private volatile bool _sessionGrant;

    public string Command => command;
    public string? Justification => justification;
    public string? Description => description;
    public IReadOnlyList<string>? PrefixRule => prefixRule;
    public bool AllowsSession => prefixRule is { Count: > 0 };
    public string? FormattedPrefix => prefixRule is { Count: > 0 } ? string.Join(' ', prefixRule) : null;
    public bool SessionGrantRequested => _sessionGrant;
    public void RequestSessionGrant() => _sessionGrant = true;
}

/// <summary>
/// 本会话允许在写入隔离之外复用的简单命令前缀表（对齐 Codex <c>prefix_rule</c>）。
/// 仅匹配非复合命令，拒绝 shell 元字符与嵌套解释器，token[0] 大小写不敏感、后续参数大小写敏感
/// （防止 <c>-d</c> 与 <c>-D</c> 等标志混淆）。授权仅存内存，随会话结束释放。
/// </summary>
public sealed class CommandPrefixGrants
{
    private const int MaxPrefixTokens = 8;
    private const int MaxTokenLength = 128;
    private const int MaxJustificationChars = 500;
    private const int MaxDescriptionChars = 300;

    private static readonly Regex CompoundSyntax = new(
        @"[;&|<>`\r\n]|\$\(|\$\{|%|\^",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> DisallowedInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "sh", "bash", "zsh", "fish",
        "python", "python3", "py", "node", "perl", "ruby", "wscript", "cscript", "mshta"
    };

    private readonly object _gate = new();
    private readonly List<string[]> _prefixes = [];
    private readonly AsyncLocal<OnceApproval?> _once = new();

    private sealed record OnceApproval(string CallId, string Name, string Arguments, string Command);

    public static bool IsEscalateRequested(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty("escalate", out var value) &&
        value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// 从工具参数解析提权理由、人类描述与可选前缀提案。
    /// 只有当 <paramref name="command"/> 是简单命令且其规范化词元确实以 <c>prefix_rule</c> 开头时，
    /// 才返回非空的 <paramref name="prefixRule"/>；模型不能借无害命令申请无关前缀。
    /// </summary>
    public static void TryParseProposal(JsonElement args, string command,
        out string[]? prefixRule, out string? justification, out string? description)
    {
        prefixRule = null;
        justification = ReadTrimmed(args, "justification", MaxJustificationChars);
        description = ReadTrimmed(args, "description", MaxDescriptionChars);

        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("prefix_rule", out var elem) ||
            elem.ValueKind != JsonValueKind.Array)
            return;

        var raw = new List<string>();
        foreach (var item in elem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } token) return;
            raw.Add(token);
            if (raw.Count > MaxPrefixTokens) return;
        }
        if (!TryNormalizePrefix(raw, out var normalized)) return;
        if (!TryTokenizeSimple(command, out var cmdTokens)) return;
        if (!MatchesPrefix(cmdTokens, normalized)) return;
        prefixRule = normalized;
    }

    public static bool TryNormalizePrefix(IReadOnlyList<string> raw, out string[] normalized)
    {
        normalized = [];
        if (raw.Count is 0 or > MaxPrefixTokens) return false;
        var result = new string[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            var token = raw[i]?.Trim() ?? string.Empty;
            if (token.Length is 0 or > MaxTokenLength) return false;
            if (token.Any(char.IsWhiteSpace) || CompoundSyntax.IsMatch(token) ||
                token.Contains('*') || token.Contains('?'))
                return false;
            result[i] = i == 0 ? NormalizeProgram(token) : token;
        }
        if (result[0].Length == 0 || result[0].StartsWith('-') || DisallowedInterpreters.Contains(result[0]))
            return false;
        normalized = result;
        return true;
    }

    public static bool TryTokenizeSimple(string command, out string[] tokens)
    {
        tokens = [];
        if (string.IsNullOrWhiteSpace(command) || CompoundSyntax.IsMatch(command)) return false;

        var list = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    list.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                inToken = true;
                continue;
            }

            current.Append(ch);
            inToken = true;
        }

        if (quote != '\0') return false; // 未闭合引号：按不可解析处理，拒绝复用。
        if (inToken) list.Add(current.ToString());
        if (list.Count == 0) return false;

        var program = NormalizeProgram(list[0]);
        if (program.Length == 0 || program.StartsWith('-') || DisallowedInterpreters.Contains(program))
            return false;
        list[0] = program;
        tokens = list.ToArray();
        return true;
    }

    public static bool MatchesPrefix(IReadOnlyList<string> commandTokens, IReadOnlyList<string> prefix)
    {
        if (prefix.Count == 0 || commandTokens.Count < prefix.Count) return false;
        if (!string.Equals(commandTokens[0], prefix[0], StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = 1; i < prefix.Count; i++)
        {
            if (!string.Equals(commandTokens[i], prefix[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public void Grant(IReadOnlyList<string> prefix)
    {
        if (!TryNormalizePrefix(prefix, out var normalized)) return;
        lock (_gate)
        {
            if (_prefixes.Exists(existing => MatchesPrefix(normalized, existing))) return;
            _prefixes.RemoveAll(existing => MatchesPrefix(existing, normalized));
            _prefixes.Add(normalized);
        }
    }

    public bool Covers(string command)
    {
        if (!TryTokenizeSimple(command, out var tokens)) return false;
        lock (_gate) return _prefixes.Exists(prefix => MatchesPrefix(tokens, prefix));
    }

    public IDisposable ApproveOnce(PureToolCall call, string command)
    {
        var prior = _once.Value;
        _once.Value = new(call.Id, call.Name, call.ArgumentsJson, command);
        return new Scope(() => _once.Value = prior);
    }

    public bool Permits(PureToolCall call, string command) =>
        Covers(command) ||
        (_once.Value is { } once &&
         once.CallId == call.Id &&
         once.Name == call.Name &&
         once.Arguments == call.ArgumentsJson &&
         once.Command == command);

    public IReadOnlyList<IReadOnlyList<string>> Snapshot()
    {
        lock (_gate) return _prefixes.Select(p => (IReadOnlyList<string>)p.ToArray()).ToArray();
    }

    private static string NormalizeProgram(string raw)
    {
        var name = Path.GetFileName(raw.Replace('\\', '/'));
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name;
    }

    private static string? ReadTrimmed(JsonElement args, string key, int maxLen)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty(key, out var elem) ||
            elem.ValueKind != JsonValueKind.String)
            return null;
        var text = elem.GetString()?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length <= maxLen) return text;
        var end = char.IsHighSurrogate(text[maxLen - 1]) ? maxLen - 1 : maxLen;
        return text[..end];
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
