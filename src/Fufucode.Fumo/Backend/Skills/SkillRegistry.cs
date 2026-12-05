using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

/// <summary>一个已发现的技能：SKILL.md 元数据、完整说明、所在目录与来源作用域。</summary>
public sealed record SkillDefinition(
    string Name,
    string Description,
    string Directory,
    string Instructions,
    bool DisableModelInvocation,
    string Scope = "disk");

/// <summary>
/// 动态技能注册表与集合入口：发现 SKILL.md，向系统提示词提供紧凑目录，
/// 并通过常驻 <c>skill</c> 工具支持运行时热读取、热增删改与单轮内自动磁盘同步，无需 <c>/reload</c>。
/// </summary>
public sealed class SkillRegistry : IPureToolDispatcher
{
    public const string ToolName = "skill";
    private const int MaxDescriptionChars = 2_000;
    private const int MaxInstructionsChars = 256_000;
    private static readonly Regex ValidSkillName = new("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    public static PureToolDefinition Definition { get; } = new(
        ToolName,
        "管理并按需加载技能（SKILL.md）：list 列出可用技能；get 读取完整说明（省略 action 且提供 name 时默认 get）；upsert/delete 运行时热增删改（默认 session，project/global 需保存授权）；reload 强制重扫磁盘。",
        """
        {
            "type": "object",
            "properties": {
                "action": { "type": "string", "enum": ["list", "get", "upsert", "delete", "reload"], "description": "操作类型；省略且提供 name 时默认 get，均省略时默认 list" },
                "name": { "type": "string", "description": "技能名称（get / upsert / delete 必填）" },
                "description": { "type": "string", "description": "技能简述（upsert 必填）" },
                "instructions": { "type": "string", "description": "技能正文 Markdown（upsert 必填）" },
                "scope": { "type": "string", "enum": ["session", "project", "global"], "description": "upsert / delete 作用域，默认 session" },
                "disable_model_invocation": { "type": "boolean", "description": "upsert 可选：为 true 时仅允许用户通过 /skill:name 显式调用" }
            }
        }
        """);

    private readonly Lock _gate = new();
    private readonly string? _workspaceRoot;
    private readonly string _userHome;
    private readonly IReadOnlyList<(string Root, string Scope)> _roots;
    private readonly Dictionary<string, SkillDefinition> _sessionSkills = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SkillDefinition> _diskSkills = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SkillDefinition> _effective = new(StringComparer.OrdinalIgnoreCase);
    private string _diskStamp = string.Empty;

    /// <summary>可选授权来源；配置后向 <c>project</c>/<c>global</c> 持久化会校验对应 <see cref="ModelGrant"/>。</summary>
    public ModelAuthority? Authority { get; set; }

    /// <summary>技能变更审计回调：<c>(action, name, scope, sha256)</c>。</summary>
    public Action<string, string, string, string>? OnChanged { get; set; }

    private SkillRegistry(string? workspaceRoot, string userHome, IReadOnlyList<(string Root, string Scope)> roots)
    {
        _workspaceRoot = workspaceRoot;
        _userHome = userHome;
        _roots = roots;
        ReloadDiskLocked(ComputeDiskStamp());
    }

    /// <summary>判断一次 <c>skill</c> 工具调用是否严格只读（供 Plan 模式与检查点跳过使用）。</summary>
    public static bool IsReadOnlyCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
                return true;
            return action.ValueKind == JsonValueKind.String &&
                   action.GetString() is "list" or "get" or "reload";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public IReadOnlyList<SkillDefinition> All
    {
        get
        {
            lock (_gate)
            {
                SyncIfChangedLocked();
                return _effective.Values.OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }
    }

    /// <summary>允许模型主动加载的技能（<c>disable-model-invocation</c> 的技能只能由用户显式调用）。</summary>
    public IReadOnlyList<SkillDefinition> ModelInvocable =>
        All.Where(skill => !skill.DisableModelInvocation).ToArray();

    public bool HasModelInvocableSkills
    {
        get
        {
            lock (_gate)
            {
                SyncIfChangedLocked();
                return _effective.Values.Any(skill => !skill.DisableModelInvocation);
            }
        }
    }

    public bool TryGet(string name, out SkillDefinition skill)
    {
        lock (_gate)
        {
            SyncIfChangedLocked();
            return _effective.TryGetValue(name, out skill!);
        }
    }

    /// <summary>轻量检测磁盘技能目录时间戳，如有变化立即就地刷新。</summary>
    public bool SyncIfChanged()
    {
        lock (_gate) return SyncIfChangedLocked();
    }

    /// <summary>强制重新扫描所有磁盘技能目录。</summary>
    public void Reload()
    {
        lock (_gate) ReloadDiskLocked(ComputeDiskStamp());
    }

    /// <summary>
    /// 按优先级发现技能：会话（运行时）→ 项目 `.fumo` → 跨内核 `.agents` → Claude 兼容 → 用户级 `.fumo`/`.agents`/`.claude` → 内建。
    /// 同名技能由先出现的目录覆盖；后续访问自动检测磁盘时间戳变化并就地同步。
    /// </summary>
    public static SkillRegistry Discover(string? workspaceRoot, string? userHome = null) =>
        DiscoverLive(workspaceRoot, userHome);

    /// <summary>创建不含任何磁盘/内建技能的空注册表（仍支持 <c>session</c> 作用域热增删改）。</summary>
    public static SkillRegistry Empty() =>
        new(null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), []);

    /// <summary>发现并绑定可选的授权检查与事件审计回调。</summary>
    public static SkillRegistry DiscoverLive(
        string? workspaceRoot,
        string? userHome = null,
        ModelAuthority? authority = null,
        Action<string, string, string, string>? onChanged = null)
    {
        var roots = new List<(string Root, string Scope)>();
        string? normalizedWorkspace = null;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            normalizedWorkspace = Path.GetFullPath(workspaceRoot);
            roots.Add((Path.Combine(normalizedWorkspace, ".fumo", "skills"), "project"));
            roots.Add((Path.Combine(normalizedWorkspace, ".agents", "skills"), "compat"));
            roots.Add((Path.Combine(normalizedWorkspace, ".claude", "skills"), "compat"));
            for (var parent = Directory.GetParent(normalizedWorkspace); parent is not null; parent = parent.Parent)
                roots.Add((Path.Combine(parent.FullName, ".agents", "skills"), "compat"));
        }

        var resolvedHome = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userHome);
        roots.Add((Path.Combine(resolvedHome, ".fumo", "skills"), "global"));
        roots.Add((Path.Combine(resolvedHome, ".agents", "skills"), "compat"));
        roots.Add((Path.Combine(resolvedHome, ".claude", "skills"), "compat"));
        roots.Add((Path.Combine(AppContext.BaseDirectory, "skills"), "builtin"));

        return new SkillRegistry(normalizedWorkspace, resolvedHome, roots)
        {
            Authority = authority,
            OnChanged = onChanged
        };
    }

    private bool SyncIfChangedLocked()
    {
        var stamp = ComputeDiskStamp();
        if (string.Equals(stamp, _diskStamp, StringComparison.Ordinal)) return false;
        ReloadDiskLocked(stamp);
        return true;
    }

    private void ReloadDiskLocked(string stamp)
    {
        var disk = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, scope) in _roots)
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.Ordinal); }
            catch { continue; }

            foreach (var directory in directories)
            {
                var skill = TryLoad(directory, scope);
                if (skill is not null && !disk.ContainsKey(skill.Name)) disk[skill.Name] = skill;
            }
        }

        _diskSkills = disk;
        _diskStamp = stamp;
        RebuildEffectiveLocked();
    }

    private void RebuildEffectiveLocked()
    {
        var merged = new Dictionary<string, SkillDefinition>(_diskSkills, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in _sessionSkills)
            merged[key] = value;
        _effective = merged;
    }

    private string ComputeDiskStamp()
    {
        var sb = new StringBuilder(256);
        foreach (var (root, _) in _roots)
        {
            if (!Directory.Exists(root))
            {
                sb.Append("0;");
                continue;
            }
            try
            {
                sb.Append('1').Append(':').Append(Directory.GetLastWriteTimeUtc(root).Ticks).Append(':');
                foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(directory);
                    var file = Path.Combine(directory, "SKILL.md");
                    if (!File.Exists(file)) file = Path.Combine(directory, name + ".md");
                    sb.Append(name).Append('=').Append(Directory.GetLastWriteTimeUtc(directory).Ticks);
                    if (File.Exists(file))
                    {
                        var info = new FileInfo(file);
                        sb.Append('/').Append(info.Length).Append('/').Append(info.LastWriteTimeUtc.Ticks);
                    }
                    sb.Append(',');
                }
                sb.Append(';');
            }
            catch
            {
                sb.Append("?;");
            }
        }
        return sb.ToString();
    }

    private static SkillDefinition? TryLoad(string directory, string scope)
    {
        try
        {
            var name = Path.GetFileName(directory);
            var file = Path.Combine(directory, "SKILL.md");
            if (!File.Exists(file)) file = Path.Combine(directory, name + ".md");
            if (!File.Exists(file)) return null;

            var raw = File.ReadAllText(file);
            var (frontmatter, body) = SplitFrontmatter(raw);
            var skillName = Read(frontmatter, "name") ?? name;
            var description = Read(frontmatter, "description")
                              ?? body.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim()
                              ?? string.Empty;
            var disable = string.Equals(Read(frontmatter, "disable-model-invocation")
                                        ?? Read(frontmatter, "disable_model_invocation"),
                "true", StringComparison.OrdinalIgnoreCase);

            if (skillName.Length == 0) return null;
            return new SkillDefinition(skillName, description, Path.GetFullPath(directory), body.Trim(), disable, scope);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>拆分 YAML frontmatter；不引入 YAML 依赖，只读取顶层 key: value。</summary>
    private static (Dictionary<string, string> Frontmatter, string Body) SplitFrontmatter(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!text.StartsWith("---", StringComparison.Ordinal)) return (map, text);

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (!string.Equals(lines[i].Trim(), "---", StringComparison.Ordinal)) continue;
            end = i;
            break;
        }
        if (end < 0) return (map, text);

        for (var i = 1; i < end; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var rawValue = line[(colon + 1)..].Trim();
            map[key] = UnquoteYamlScalar(rawValue);
        }

        return (map, string.Join("\n", lines.Skip(end + 1)));
    }

    private static string UnquoteYamlScalar(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        return value.Trim('"', '\'');
    }

    private static string QuoteYamlScalar(string value)
    {
        var singleLine = value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return "\"" + singleLine.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static string? Read(IReadOnlyDictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    /// <summary>系统提示词中的紧凑技能目录（只有 name 与 description，不加载正文）。</summary>
    public string BuildPromptSection()
    {
        var skills = ModelInvocable;
        if (skills.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine("# 可用技能（Skills）");
        builder.AppendLine("需要时先调用 skill 工具读取完整说明，也可在运行时热增删改（无需 /reload）。");
        foreach (var skill in skills)
            builder.Append("- ").Append(skill.Name).Append("：").AppendLine(skill.Description);
        return builder.ToString().TrimEnd();
    }

    /// <summary><c>skill</c> 集合入口：list / get / upsert / delete / reload。</summary>
    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal))
            return Task.FromResult(new PureToolResult(call.Id, false, $"未知工具：'{call.Name}'。"));

        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Task.FromResult(new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。"));

            var name = ReadString(root, "name")?.Trim();
            string action;
            if (root.TryGetProperty("action", out var actionElem) && actionElem.ValueKind != JsonValueKind.Null)
            {
                if (actionElem.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actionElem.GetString()))
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数 'action' 必须是非空字符串。"));
                action = actionElem.GetString()!.Trim();
            }
            else
            {
                action = string.IsNullOrWhiteSpace(name) ? "list" : "get";
            }

            return action switch
            {
                "list" => Task.FromResult(HandleList(call.Id)),
                "get" => Task.FromResult(HandleGet(call.Id, name)),
                "upsert" => Task.FromResult(HandleUpsert(call.Id, root, name)),
                "delete" => Task.FromResult(HandleDelete(call.Id, root, name)),
                "reload" => Task.FromResult(HandleReload(call.Id)),
                _ => Task.FromResult(new PureToolResult(call.Id, false,
                    $"未知 action '{action}'；支持 list / get / upsert / delete / reload。"))
            };
        }
        catch (UnauthorizedAccessException error)
        {
            return Task.FromResult(new PureToolResult(call.Id, false, error.Message));
        }
        catch (Exception error)
        {
            return Task.FromResult(new PureToolResult(call.Id, false, $"技能操作失败：{error.Message}"));
        }
    }

    private PureToolResult HandleList(string callId)
    {
        var invocable = ModelInvocable;
        if (invocable.Count == 0)
            return new PureToolResult(callId, true, "没有可加载的技能。");
        var listing = string.Join("\n", invocable.Select(skill => $"- {skill.Name} [{skill.Scope}]: {skill.Description}"));
        return new PureToolResult(callId, true, "可用技能：\n" + listing);
    }

    private PureToolResult HandleGet(string callId, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return new PureToolResult(callId, false, "get 需要参数 'name'。");

        if (!TryGet(name, out var skill))
        {
            var available = ModelInvocable;
            var hint = available.Count == 0
                ? $"未找到技能 '{name}'；当前没有可加载的技能。"
                : $"未找到技能 '{name}'。可用：{string.Join(", ", available.Select(s => s.Name))}。";
            return new PureToolResult(callId, false, hint);
        }
        if (skill.DisableModelInvocation)
            return new PureToolResult(callId, false,
                $"技能 '{skill.Name}' 禁止模型自动加载；请由用户使用 /skill:{skill.Name} 调用。");

        return new PureToolResult(callId, true, Render(skill));
    }

    private PureToolResult HandleUpsert(string callId, JsonElement root, string? name)
    {
        if (!IsValidSkillName(name))
            return new PureToolResult(callId, false,
                "参数 'name' 无效：须匹配 ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$ 且不能包含 '..'。");

        var description = ReadString(root, "description")?.Trim();
        if (string.IsNullOrWhiteSpace(description))
            return new PureToolResult(callId, false, "upsert 需要非空字符串参数 'description'。");
        if (description.Length > MaxDescriptionChars)
            return new PureToolResult(callId, false, $"description 过长（上限 {MaxDescriptionChars} 字符）。");

        var instructions = ReadString(root, "instructions");
        if (string.IsNullOrWhiteSpace(instructions))
            return new PureToolResult(callId, false, "upsert 需要非空字符串参数 'instructions'。");
        if (instructions.Length > MaxInstructionsChars)
            return new PureToolResult(callId, false, $"instructions 过长（上限 {MaxInstructionsChars} 字符）。");

        if (!TryReadScope(root, out var scope, out var scopeError))
            return new PureToolResult(callId, false, scopeError!);

        var disable = false;
        if (root.TryGetProperty("disable_model_invocation", out var disableElem) && disableElem.ValueKind != JsonValueKind.Null)
        {
            if (disableElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new PureToolResult(callId, false, "参数 'disable_model_invocation' 必须是布尔值。");
            disable = disableElem.GetBoolean();
        }

        var normalizedInstructions = instructions.Trim();
        var markdown = BuildSkillMarkdown(name!, description, normalizedInstructions, disable);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(markdown);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        bool shadowedBySession;

        if (scope == "session")
        {
            lock (_gate)
            {
                SyncIfChangedLocked();
                _sessionSkills[name!] = new SkillDefinition(name!, description, "(session)", normalizedInstructions, disable, "session");
                RebuildEffectiveLocked();
            }
            OnChanged?.Invoke("upsert", name!, scope, sha256);
            return new PureToolResult(callId, true, $"已热更新技能 {scope}:{name}（立即生效，无需 /reload）。");
        }

        Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
        var scopeRoot = ResolveWritableRoot(scope);
        var targetDir = Path.Combine(scopeRoot, name!);
        var targetFile = Path.Combine(targetDir, "SKILL.md");

        lock (_gate)
        {
            EnsureNoReparsePointsUnder(GetScopeAnchor(scope), scopeRoot);
            Directory.CreateDirectory(scopeRoot);
            EnsureWithinRoot(scopeRoot, targetDir);
            EnsureNoReparsePointsUnder(scopeRoot, targetDir);
            Directory.CreateDirectory(targetDir);
            EnsureNoReparsePointsUnder(scopeRoot, targetFile);

            var temp = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, targetFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }

            ReloadDiskLocked(ComputeDiskStamp());
            shadowedBySession = _sessionSkills.ContainsKey(name!);
        }

        OnChanged?.Invoke("upsert", name!, scope, sha256);
        var note = shadowedBySession ? "（提示：当前会话存在同名 session 覆盖，仍优先使用 session 版本）" : "";
        return new PureToolResult(callId, true, $"已写入并热加载技能 {scope}:{name}（立即生效，无需 /reload）。{note}");
    }

    private PureToolResult HandleDelete(string callId, JsonElement root, string? name)
    {
        if (!IsValidSkillName(name))
            return new PureToolResult(callId, false,
                "参数 'name' 无效：须匹配 ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$ 且不能包含 '..'。");

        if (!TryReadScope(root, out var scope, out var scopeError))
            return new PureToolResult(callId, false, scopeError!);

        if (scope == "session")
        {
            bool removed;
            lock (_gate)
            {
                SyncIfChangedLocked();
                removed = _sessionSkills.Remove(name!);
                if (removed) RebuildEffectiveLocked();
            }
            if (!removed)
                return new PureToolResult(callId, false, $"session 作用域中不存在技能 '{name}'。");
            OnChanged?.Invoke("delete", name!, scope, string.Empty);
            return new PureToolResult(callId, true, $"已移除技能 session:{name}（立即生效）。");
        }

        Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
        var scopeRoot = ResolveWritableRoot(scope);
        var targetDir = Path.Combine(scopeRoot, name!);

        lock (_gate)
        {
            if (Directory.Exists(scopeRoot))
                EnsureNoReparsePointsUnder(GetScopeAnchor(scope), scopeRoot);
            EnsureWithinRoot(scopeRoot, targetDir);

            if (!Directory.Exists(targetDir))
            {
                SyncIfChangedLocked();
                if (_effective.TryGetValue(name!, out var existing) && existing.Scope is "compat" or "builtin")
                    return new PureToolResult(callId, false,
                        $"技能 '{name}' 来自只读作用域 '{existing.Scope}'（{existing.Directory}），不能通过 skill 工具删除。");
                return new PureToolResult(callId, false, $"{scope} 作用域中不存在技能 '{name}'。");
            }

            EnsureNoReparsePointsInSubtree(scopeRoot, targetDir);
            Directory.Delete(targetDir, recursive: true);
            ReloadDiskLocked(ComputeDiskStamp());
        }

        OnChanged?.Invoke("delete", name!, scope, string.Empty);
        return new PureToolResult(callId, true, $"已删除技能 {scope}:{name}（立即生效）。");
    }

    private PureToolResult HandleReload(string callId)
    {
        int total, invocable;
        lock (_gate)
        {
            ReloadDiskLocked(ComputeDiskStamp());
            total = _effective.Count;
            invocable = _effective.Values.Count(s => !s.DisableModelInvocation);
        }
        return new PureToolResult(callId, true, $"已重新扫描技能目录：共 {total} 个技能（模型可调用 {invocable} 个）。");
    }

    private string GetScopeAnchor(string scope) => scope == "project"
        ? _workspaceRoot ?? throw new InvalidOperationException("当前会话未绑定项目根目录，无法写入 project 作用域。")
        : _userHome;

    private string ResolveWritableRoot(string scope) =>
        Path.Combine(GetScopeAnchor(scope), ".fumo", "skills");

    private static bool IsValidSkillName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        ValidSkillName.IsMatch(name) &&
        !name.Contains("..", StringComparison.Ordinal);

    private static bool TryReadScope(JsonElement root, out string scope, out string? error)
    {
        scope = "session";
        error = null;
        if (!root.TryGetProperty("scope", out var elem) || elem.ValueKind == JsonValueKind.Null)
            return true;
        if (elem.ValueKind != JsonValueKind.String)
        {
            error = "参数 'scope' 必须是字符串（session / project / global）。";
            return false;
        }
        var raw = elem.GetString()?.Trim();
        if (raw is "session" or "project" or "global")
        {
            scope = raw;
            return true;
        }
        error = $"无效作用域 '{raw}'；仅支持 session / project / global（compat 与 builtin 为只读）。";
        return false;
    }

    private static string BuildSkillMarkdown(string name, string description, string instructions, bool disableModelInvocation)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(QuoteYamlScalar(name));
        sb.Append("description: ").AppendLine(QuoteYamlScalar(description));
        if (disableModelInvocation)
            sb.AppendLine("disable-model-invocation: true");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(instructions);
        return sb.ToString();
    }

    private static void EnsureWithinRoot(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(prefix, comparison))
            throw new IOException($"技能路径越出作用域目录：{candidate}");

        var realRoot = Path.TrimEndingDirectorySeparator(ProductionToolDispatcher.ResolveRealPath(fullRoot));
        var realCandidate = Path.TrimEndingDirectorySeparator(ProductionToolDispatcher.ResolveRealPath(fullCandidate));
        var realPrefix = Path.EndsInDirectorySeparator(realRoot) ? realRoot : realRoot + Path.DirectorySeparatorChar;
        if (!realCandidate.StartsWith(realPrefix, comparison))
            throw new IOException($"技能真实路径越出作用域目录（拒绝符号链接）：{candidate}");
    }

    private static void EnsureNoReparsePointsUnder(string anchor, string target)
    {
        var fullAnchor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchor));
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var relative = Path.GetRelativePath(fullAnchor, fullTarget);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException($"技能路径越出基准目录：{target}");

        var current = fullAnchor;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("技能目录不接受符号链接或联接点：" + current);
        }
    }

    private static void EnsureNoReparsePointsInSubtree(string scopeRoot, string directory)
    {
        EnsureNoReparsePointsUnder(scopeRoot, directory);
        var stack = new Stack<string>();
        stack.Push(directory);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("技能目录内包含符号链接或联接点，拒绝删除：" + entry);
                if ((attrs & FileAttributes.Directory) != 0)
                    stack.Push(entry);
            }
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>用户显式 `/skill:name` 调用时的提示词正文（允许 disable-model-invocation 的技能）。</summary>
    public string? ExpandUserInvocation(string text)
    {
        const string prefix = "/skill:";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        var rest = text[prefix.Length..];
        var space = rest.IndexOf(' ');
        var name = (space < 0 ? rest : rest[..space]).Trim();
        var arguments = space < 0 ? string.Empty : rest[(space + 1)..].Trim();
        if (name.Length == 0 || !TryGet(name, out var skill)) return null;

        var builder = new StringBuilder();
        builder.AppendLine(Render(skill));
        if (arguments.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("用户参数：");
            builder.AppendLine(arguments);
        }
        return builder.ToString().TrimEnd();
    }

    private static string Render(SkillDefinition skill)
    {
        var builder = new StringBuilder();
        builder.Append("[技能] ").Append(skill.Name).Append(" [").Append(skill.Scope).AppendLine("]");
        builder.Append("Base directory: ").AppendLine(skill.Directory);
        builder.AppendLine();
        builder.AppendLine(skill.Instructions);

        if (skill.Scope != "session")
        {
            var (files, totalFiles) = ListEntries(skill.Directory);
            if (files.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("技能目录内的文件：");
                foreach (var file in files) builder.AppendLine("- " + file);
                if (totalFiles > files.Count)
                    builder.AppendLine($"- ...（其余 {totalFiles - files.Count} 项已省略，共 {totalFiles} 项）");
            }
        }
        return builder.ToString().TrimEnd();
    }

    private static (IReadOnlyList<string> Items, int Total) ListEntries(string directory)
    {
        try
        {
            var all = Directory.GetFileSystemEntries(directory)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path =>
                {
                    var name = Path.GetFileName(path);
                    return Directory.Exists(path) ? name + "/" : name;
                })
                .Where(name => !string.Equals(name, "SKILL.md", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return (all.Length <= 50 ? all : all[..50], all.Length);
        }
        catch
        {
            return ([], 0);
        }
    }
}

/// <summary>把 `skill` 工具接到现有调度器前面；其余工具原样透传。</summary>
public sealed class SkillAwareDispatcher(IPureToolDispatcher inner, SkillRegistry skills) : IPureToolDispatcher
{
    public IPureToolDispatcher Inner => inner;

    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
        string.Equals(call.Name, SkillRegistry.ToolName, StringComparison.Ordinal)
            ? skills.DispatchAsync(call, cancellationToken)
            : inner.DispatchAsync(call, cancellationToken);
}
