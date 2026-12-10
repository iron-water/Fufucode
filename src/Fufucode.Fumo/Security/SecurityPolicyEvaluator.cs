using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fufucode.Core.Backend;
using Fufucode.Core.Shell;

namespace Fufucode.Core.Security;

public sealed record SecurityDecision(SecurityAction Action, string Category, string Summary)
{
    /// <summary>这次确认同时要授权的工作区外命令起始目录；与命令确认合并为一次审批。</summary>
    public CommandDirectoryApproval? DirectoryApproval { get; init; }
    /// <summary>这次确认同时要授权的写入隔离外执行（可附带 <c>prefix_rule</c> 会话复用前缀）。</summary>
    public CommandEscalationApproval? EscalationApproval { get; init; }
}

public sealed class SecurityPolicyEvaluator(SecurityPolicyStore store, string workspaceRoot)
{
    public SecurityPolicyStore Store => store;
    public string? ManagedWorkspaceRoot { get; init; }
    /// <summary>本会话授权过的命令起始目录。为 null 时工作区外的起始目录一律拒绝（受管工作树、子代理工作树）。</summary>
    public CommandDirectoryGrants? CommandDirectories { get; init; }
    /// <summary>本会话授权过的写入隔离外执行简单命令前缀；为 null 时仅允许逐次人工审批。</summary>
    public CommandPrefixGrants? CommandPrefixes { get; init; }
    public SecurityDecision Evaluate(PureToolCall call)
    {
        try { return Evaluate(call, store.Current); }
        catch (Exception ex) when (ex is SecurityPolicyException or JsonException or ArgumentException or IOException or UnauthorizedAccessException or RegexMatchTimeoutException or InvalidOperationException)
        { return new(SecurityAction.Deny, "policy", "安全策略或工具参数无效，已拒绝执行。"); }
    }
    private SecurityDecision Evaluate(PureToolCall call, SecuritySettings s)
    {
        // 无 OS 沙箱时在开启安全中心后拦截命令直接引用内核私有数据目录；关闭安全中心时不误伤只读检查与环境变量名。
        if (s.Enabled && Describe(call.Name).Effects.HasFlag(ToolEffect.Execute))
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            if (args.RootElement.TryGetProperty("command", out var text) && text.ValueKind == JsonValueKind.String)
            {
                var normalized = text.GetString()!.Replace('\\', '/');
                var data = Path.GetDirectoryName(store.FilePath)!.Replace('\\', '/').TrimEnd('/');
                if (normalized.Contains(data + "/", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return new(SecurityAction.Deny, "kernel-data", "命令直接引用内核私有数据目录。");
            }
        }
        // The start directory replaced a hard workspace wall, so it applies even with the security center off.
        var directory = Describe(call.Name).Effects.HasFlag(ToolEffect.Execute) ? EvaluateCommandDirectory(call.ArgumentsJson, s) : null;
        if (directory?.Action == SecurityAction.Deny) return directory;
        var decision = EvaluateTool(call, s);
        if (Describe(call.Name).Effects.HasFlag(ToolEffect.Execute) && decision.Action != SecurityAction.Deny && s.WriteIsolation)
        {
            using var request = JsonDocument.Parse(call.ArgumentsJson);
            if (CommandPrefixGrants.IsEscalateRequested(request.RootElement))
            {
                var command = request.RootElement.TryGetProperty("command", out var cmdElem) && cmdElem.ValueKind == JsonValueKind.String
                    ? cmdElem.GetString() ?? string.Empty
                    : string.Empty;
                if (CommandPrefixes?.Covers(command) != true)
                {
                    CommandPrefixGrants.TryParseProposal(request.RootElement, command,
                        out var prefixRule, out var justification, out var description);
                    var summary = justification is { Length: > 0 }
                        ? $"请求在写入隔离之外执行：{justification}"
                        : "请求在写入隔离之外执行此命令。";
                    decision = new(SecurityAction.Ask, "sandbox", summary)
                    {
                        EscalationApproval = new(command, justification, description, CommandPrefixes is not null ? prefixRule : null)
                    };
                }
            }
        }
        if (directory is null || decision.Action == SecurityAction.Deny) return decision;
        return decision.Action == SecurityAction.Ask
            ? decision with { DirectoryApproval = directory.DirectoryApproval }
            : directory with { EscalationApproval = decision.EscalationApproval };
    }
    /// <summary>
    /// run_command 显式 cwd：命中禁止规则或离开受管工作树时拒绝；工作区外且未授权到本会话时要求确认。
    /// 批准只表示允许在那里启动命令，不限制进程启动后的读写。返回 null 表示没有起始目录约束。
    /// </summary>
    private SecurityDecision? EvaluateCommandDirectory(string argumentsJson, SecuritySettings s)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("cwd", out var cwd) ||
            cwd.ValueKind != JsonValueKind.String || cwd.GetString() is not { Length: > 0 } requested) return null;
        CommandDirectory directory;
        try { directory = CommandDirectoryGrants.Resolve(workspaceRoot, requested); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { return new(SecurityAction.Deny, "directory", "命令起始目录无法解析。"); }
        if (!directory.InWorkspace && ManagedWorkspaceRoot is not null)
            return new(SecurityAction.Deny, "directory", "受管工作树会话只能在工作树内启动命令。");
        var path = FileAction(directory.Requested, "read", s);
        if (path == SecurityAction.Deny) return new(SecurityAction.Deny, "directory", "命令起始目录命中禁止规则。");
        SecurityDecision? rule = path == SecurityAction.Ask ? new(SecurityAction.Ask, "directory", "命令起始目录命中确认规则。") : null;
        // A missing directory is reported by the dispatcher; its pre-launch recheck still rejects unapproved targets.
        if (directory.InWorkspace || !Directory.Exists(directory.Requested)) return rule;
        if (CommandDirectories is not { } grants) return new(SecurityAction.Deny, "directory", "此会话只能在工作区内启动命令。");
        if (grants.Covers(directory.Target)) return rule;
        var command = args.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
        return new(SecurityAction.Ask, "directory", "命令起始目录在工作区外，需要用户授权。")
        { DirectoryApproval = new(directory.Requested, directory.Target, ShellName(args), command) };
    }
    private static string ShellName(JsonElement args)
    {
        var requested = args.TryGetProperty("shell", out var shell) && shell.ValueKind == JsonValueKind.String &&
            shell.GetString() is { Length: > 0 } id ? id : null;
        return CommandShells.Resolve(requested ?? FumoRuntimeSettings.Current.Shell, out _)?.Kind.DisplayName ?? requested ?? "默认 shell";
    }
    public Func<string, CapabilityDescriptor> Describe { get; set; } = ProductionToolDispatcher.Describe;

    private SecurityDecision EvaluateTool(PureToolCall call, SecuritySettings s)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object) return new(SecurityAction.Deny, "arguments", "工具参数必须是对象。");
        var descriptor = Describe(call.Name);
        if (!s.Enabled && ManagedWorkspaceRoot is null)
        {
            if (descriptor.ChangesWorkspace && descriptor.PathArgument is { } writePathKey)
            {
                var rawPath = args.TryGetProperty(writePathKey, out var wp) ? wp.GetString() ?? "." : ".";
                if (FileAction(rawPath, "write", s) == SecurityAction.Deny)
                    return new(SecurityAction.Deny, "kernel-data", DescribeFileDenial(rawPath, "write"));
            }
            return new(SecurityAction.Allow, "policy", "安全中心已关闭。");
        }
        var decisions = new List<SecurityDecision>();
        bool builtin = descriptor.Trust != TrustTier.External;
        if (descriptor.PathArgument is { } pathKey)
        {
            var path = args.TryGetProperty(pathKey, out var p) ? p.GetString() ?? "." : ".";
            // read_file permits path:line selectors; protect the underlying path as well.
            if (descriptor.LineSelector) path = Regex.Replace(path, @":-?\d+(?:[-+,\d]*)$", "");
            var operation = descriptor.ChangesWorkspace ? "write" : "read";
            var action = FileAction(path, operation, s);
            decisions.Add(new(action,
                action == SecurityAction.Deny && IsPrivateDataPath(path) ? "kernel-data" : "file",
                action == SecurityAction.Deny ? DescribeFileDenial(path, operation) : "文件访问规则"));
        }
        if (!s.Enabled)
            return decisions.FirstOrDefault() ?? new(SecurityAction.Allow, "policy", "安全中心已关闭。");
        if (Describe(call.Name).Effects.HasFlag(ToolEffect.Execute))
        {
            var command = args.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
            decisions.Add(EvaluateCommand(command, s));
        }
        if (!builtin)
        {
            var action = args.TryGetProperty("action", out var actionElem) && actionElem.ValueKind == JsonValueKind.String
                ? actionElem.GetString()
                : null;
            if (string.Equals(call.Name, McpGatewayDispatcher.ToolName, StringComparison.Ordinal) &&
                action is "upsert_server" or "remove_server" or "toggle_server")
                decisions.Add(new(SecurityAction.Ask, "mcp-config", $"修改 MCP 服务器配置（{action}）需要人工确认。"));
            else if (string.Equals(call.Name, SkillRegistry.ToolName, StringComparison.Ordinal) &&
                     action is "upsert" or "delete")
                decisions.Add(new(SecurityAction.Ask, "skill-config", $"修改技能定义（{action}）需要人工确认。"));
            else
                decisions.Add(new(SecurityAction.Ask, "external-tool", "插件、MCP、技能或子代理能力需要确认；同进程工具不受操作系统沙箱隔离。"));
        }
        foreach (var value in StringValues(args))
        {
            foreach (Match m in Regex.Matches(value, @"https?://[^\s\""'<>]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
                if (Uri.TryCreate(m.Value, UriKind.Absolute, out var uri))
                    decisions.Add(new(NetworkAction(uri, s), "network", "HTTP 目标规则；shell 与插件内部连接不能隔离。"));
        }
        if (s.SensitiveDataProtectionEnabled && SecurityContentScanner.ContainsSecret(call.ArgumentsJson, s) &&
            (Describe(call.Name).Effects.HasFlag(ToolEffect.Execute) || !builtin))
            decisions.Add(new(SecurityAction.Deny, "secret-egress", "调用参数包含敏感凭据，已阻止向 shell 或外部工具传递。"));
        return decisions.FirstOrDefault(d => d.Action == SecurityAction.Deny)
            ?? decisions.FirstOrDefault(d => d.Action == SecurityAction.Ask)
            ?? new(SecurityAction.Allow, "tool", "安全检查通过。");
    }
    private static IEnumerable<string> StringValues(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String) yield return e.GetString()!;
        else if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject()) foreach (var s in StringValues(p.Value)) yield return s;
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var p in e.EnumerateArray()) foreach (var s in StringValues(p)) yield return s;
    }
    public SecurityAction FileAction(string path, string operation = "read")
    {
        try { return FileAction(path, operation, store.Current); }
        catch { return SecurityAction.Deny; }
    }

    /// <summary>Filter a read-only directory listing against one policy snapshot. Recheck FileAction before opening a file.</summary>
    public Func<string, bool> ReadablePathsForListing()
    {
        var settings = store.Current;
        return path =>
        {
            try { return FileAction(path, "read", settings) == SecurityAction.Allow; }
            catch { return false; }
        };
    }
    private SecurityAction FileAction(string path, string operation, SecuritySettings settings)
    {
        var full = Path.GetFullPath(path, workspaceRoot);
        var real = RealPath(full);
        if (ManagedWorkspaceRoot is { } managed)
        {
            bool IsManagedSource(string candidate)
            {
                var relative = Path.GetRelativePath(managed, candidate);
                return !Path.IsPathRooted(relative) && relative != ".." &&
                    !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    !relative.Split(Path.DirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase);
            }
            if (!IsManagedSource(full) || !IsManagedSource(real)) return SecurityAction.Deny;
        }
        var isPrivate = IsPrivateDataPath(path, full, real);
        // 内核私有数据目录的写/删始终拒绝（不可关底线，防止篡改策略与会话库）；关闭安全策略时放行读取。
        if (isPrivate && (settings.Enabled || operation is "write" or "delete")) return SecurityAction.Deny;
        if (!settings.Enabled) return SecurityAction.Allow;
        // Both aliases and targets must pass; an alias cannot weaken a target rule.
        SecurityAction Match(string candidate)
        {
            var normalized = candidate.Replace('\\', '/');
            var relative = Path.GetRelativePath(workspaceRoot, candidate).Replace('\\', '/');
            // Inside any workspace, not only a managed one, a relative rule judges the part below the
            // root: the folders the workspace lives in (%TEMP% is under AppData) must not deny every file.
            var inside = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal);
            foreach (var rule in settings.FileRules)
                if (Glob(relative, rule.Pattern) ||
                    (!inside || TargetsAbsolutePath(rule.Pattern)) && Glob(normalized, rule.Pattern))
                    return operation switch { "write" => rule.Write, "delete" => rule.Delete, _ => rule.Read };
            return SecurityAction.Allow;
        }
        var literal = Match(full); var target = Match(real);
        if (literal == SecurityAction.Deny || target == SecurityAction.Deny) return SecurityAction.Deny;
        return literal == SecurityAction.Ask || target == SecurityAction.Ask ? SecurityAction.Ask : SecurityAction.Allow;
    }

    internal string DescribeFileDenial(string path, string operation)
    {
        try
        {
            if (IsPrivateDataPath(path))
                return operation is "write" or "delete" ? "内核私有数据目录不可写入/删除。" : "内核私有数据目录受保护。";
            if (ManagedWorkspaceRoot is { } managed)
            {
                var full = Path.GetFullPath(path, workspaceRoot);
                var real = RealPath(full);
                bool InManaged(string candidate)
                {
                    var relative = Path.GetRelativePath(managed, candidate);
                    return !Path.IsPathRooted(relative) && relative != ".." &&
                        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                        !relative.Split(Path.DirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase);
                }
                if (!InManaged(full) || !InManaged(real))
                    return "受管工作树会话仅限访问工作树内文件。";
            }
        }
        catch { }
        return "文件访问规则";
    }

    private bool IsPrivateDataPath(string path, string? resolvedFull = null, string? resolvedReal = null)
    {
        if (ManagedWorkspaceRoot is not null) return false;
        var full = resolvedFull ?? Path.GetFullPath(path, workspaceRoot);
        var real = resolvedReal ?? RealPath(full);
        var dataRoot = RealPath(Path.GetDirectoryName(store.FilePath)!);
        bool IsPrivate(string candidate) => string.Equals(candidate, dataRoot, StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith(Path.TrimEndingDirectorySeparator(dataRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return IsPrivate(full) || IsPrivate(real);
    }

    // A relative rule applies to the candidate's contents, even when the worktree is stored under AppData.
    private static bool TargetsAbsolutePath(string pattern)
    {
        var expanded = Environment.ExpandEnvironmentVariables(pattern).Replace('\\', '/');
        return Path.IsPathRooted(expanded) || expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal);
    }

    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (File.Exists(current) || Directory.Exists(current))
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                current = info.ResolveLinkTarget(true)?.FullName ?? current;
            }
        }
        return current;
    }
    internal static bool Glob(string value, string pattern)
    {
        pattern = Environment.ExpandEnvironmentVariables(pattern);
        if (pattern == "~" || pattern.StartsWith("~/", StringComparison.Ordinal) || pattern.StartsWith("~\\\\", StringComparison.Ordinal))
            pattern = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + pattern[1..];
        pattern = pattern.Replace('\\', '/');
        if (pattern.EndsWith('/')) pattern += "**";
        var regex = Regex.Escape(pattern).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        // A directory rule ending /** also protects the directory name itself.
        if (pattern.EndsWith("/**", StringComparison.Ordinal)) regex = regex[..^3] + "(?:/.*)?";
        return Regex.IsMatch(value, "^" + regex + "$", (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
    public static SecurityAction NetworkAction(Uri uri, SecuritySettings settings)
    {
        if (!settings.Enabled) return SecurityAction.Allow;
        if (uri.Scheme is not ("http" or "https")) return SecurityAction.Ask;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        foreach (var rule in settings.NetworkRules)
        {
            var domain = rule.Pattern.Trim().ToLowerInvariant().TrimEnd('.');
            var wildcard = domain.StartsWith("*.", StringComparison.Ordinal);
            if (wildcard) domain = domain[2..];
            if (Uri.TryCreate(domain, UriKind.Absolute, out var ruleUri)) domain = ruleUri.IdnHost;
            if (host == domain || (wildcard && host.EndsWith("." + domain, StringComparison.Ordinal))) return rule.Action;
        }
        var local = host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        return uri.Scheme == "https" ? SecurityAction.Allow : local ? settings.LocalHttpAction : settings.RemoteHttpAction;
    }
    public static SecurityDecision EvaluateCommand(string command, SecuritySettings settings)
    {
        if (!settings.Enabled) return new(SecurityAction.Allow, "policy", "安全策略未启用。");
        // Prefix rules apply to individual simple commands; composition and interpreter syntax always require review.
        var pieces = Regex.Split(command, @"[;&|\r\n]+|\$\(|`").Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        var compound = pieces.Length != 1 || Regex.IsMatch(command, @"[;&|<>`\r\n]|\$\(|\^|%|\$\{|\b(?:cmd|powershell|pwsh|sh|bash|python|node)\b", RegexOptions.IgnoreCase);
        SecurityDecision result = new(SecurityAction.Ask, "shell", "shell 可访问当前用户权限下的文件和网络，需要确认；不提供进程隔离。");
        foreach (var piece in pieces)
        {
            var text = piece.Trim().TrimStart('(', ')', '@');
            var tokens = Regex.Matches(text, "\"[^\"]*\"|'[^']*'|[^\\s]+").Select(m => m.Value.Trim('\"', '\'')).ToArray();
            foreach (var token in tokens)
            {
                var program = Path.GetFileNameWithoutExtension(token.Replace('\\', '/'));
                if (settings.BlockedPrograms.Any(p => string.Equals(Path.GetFileNameWithoutExtension(p), program, StringComparison.OrdinalIgnoreCase)))
                    return new(SecurityAction.Deny, "program", "调用包含已禁止的程序。");
            }
            var normalized = string.Join(' ', tokens);
            if (tokens.Length > 0)
            {
                var first = Path.GetFileName(tokens[0].Replace('\\', '/'));
                if (first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) first = first[..^4];
                normalized = first + (tokens.Length > 1 ? " " + string.Join(' ', tokens.Skip(1)) : "");
            }
            foreach (var rule in settings.CommandRules)
            {
                var prefix = rule.Pattern.Trim();
                if (prefix.EndsWith(" *", StringComparison.Ordinal)) prefix = prefix[..^2].TrimEnd();
                bool PrefixMatch(string candidate) => candidate.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && candidate.Length > prefix.Length && char.IsWhiteSpace(candidate[prefix.Length]));
                if (!PrefixMatch(text) && !PrefixMatch(normalized)) continue;
                if (rule.Action == SecurityAction.Deny) return new(SecurityAction.Deny, "command", "命令命中禁止规则。");
                result = new(compound ? SecurityAction.Ask : rule.Action, "command", "命令前缀规则；复合命令需要确认。");
                break;
            }
        }
        if (settings.BehaviorReviewEnabled && Regex.IsMatch(command,
                @"(?i)\b(?:rm|del|rmdir|format|diskpart|sudo|reg|schtasks|curl|wget|invoke-expression|iex|remove-item|start-process)\b|(?:-rf|-recurse|--force|reset\s+--hard|push\s+--force)"))
            return result.Action == SecurityAction.Deny ? result : new(SecurityAction.Ask, "behavior", "本地行为规则发现删除、提权、下载或破坏性命令，需要人工确认。");
        return result;
    }
}
