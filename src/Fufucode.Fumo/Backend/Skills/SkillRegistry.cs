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
    private sealed record DiskRoot(string Path, string Scope, bool RequiresProjectTrust = false);
    private sealed record DiskEntry(string Path, string Scope, SkillDefinition? Skill, string? Error = null);

    private readonly IReadOnlyList<DiskRoot> _roots;
    private readonly Func<bool>? _projectTrusted;
    private readonly Dictionary<string, SkillDefinition> _sessionSkills = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DiskEntry> _diskEntries = [];
    private Dictionary<string, SkillDefinition> _effective = new(StringComparer.OrdinalIgnoreCase);
    private string _diskStamp = string.Empty;
    private bool _diskProjectTrusted;

    /// <summary>可选授权来源；配置后向 <c>project</c>/<c>global</c> 持久化会校验对应 <see cref="ModelGrant"/>。</summary>
    public ModelAuthority? Authority { get; set; }

    /// <summary>技能变更审计回调：<c>(action, name, scope, sha256)</c>。</summary>
    public Action<string, string, string, string>? OnChanged { get; set; }

    private SkillRegistry(string? workspaceRoot, string userHome, IReadOnlyList<DiskRoot> roots,
        Func<bool>? projectTrusted = null)
    {
        _workspaceRoot = workspaceRoot;
        _userHome = userHome;
        _roots = roots;
        _projectTrusted = projectTrusted;
        ReloadDiskLocked();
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
        lock (_gate) ReloadDiskLocked();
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

    /// <summary>
    /// 发现技能并绑定可选的授权检查、事件审计与动态项目信任回调。
    /// <paramref name="projectTrusted"/> 返回 false 时隐藏项目及祖先兼容技能；省略时保留既有发现行为。
    /// </summary>
    public static SkillRegistry DiscoverLive(
        string? workspaceRoot,
        string? userHome = null,
        ModelAuthority? authority = null,
        Action<string, string, string, string>? onChanged = null,
        Func<bool>? projectTrusted = null)
    {
        var roots = new List<DiskRoot>();
        string? normalizedWorkspace = null;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            normalizedWorkspace = Path.GetFullPath(workspaceRoot);
            roots.Add(new(Path.Combine(normalizedWorkspace, ".fumo", "skills"), "project", RequiresProjectTrust: true));
            roots.Add(new(Path.Combine(normalizedWorkspace, ".agents", "skills"), "compat", RequiresProjectTrust: true));
            roots.Add(new(Path.Combine(normalizedWorkspace, ".claude", "skills"), "compat", RequiresProjectTrust: true));
            for (var parent = Directory.GetParent(normalizedWorkspace); parent is not null; parent = parent.Parent)
                roots.Add(new(Path.Combine(parent.FullName, ".agents", "skills"), "compat", RequiresProjectTrust: true));
        }

        var resolvedHome = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userHome);
        roots.Add(new(Path.Combine(resolvedHome, ".fumo", "skills"), "global"));
        roots.Add(new(Path.Combine(resolvedHome, ".agents", "skills"), "compat"));
        roots.Add(new(Path.Combine(resolvedHome, ".claude", "skills"), "compat"));
        roots.Add(new(Path.Combine(AppContext.BaseDirectory, "skills"), "builtin"));

        return new SkillRegistry(normalizedWorkspace, resolvedHome, roots, projectTrusted)
        {
            Authority = authority,
            OnChanged = onChanged
        };
    }

    public Task<IReadOnlyList<DynamicCapabilityEntry>> ListDynamicAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            SyncIfChangedLocked();
            var rows = new List<DynamicCapabilityEntry>();
            foreach (var skill in _sessionSkills.Values)
            {
                rows.Add(new(DynamicCapabilityKind.Skill, skill.Name, skill.Scope,
                    skill.DisableModelInvocation ? "manual" : "active", skill.Description, CanSave: true, CanRemove: true));
            }

            var byName = _diskEntries.Where(entry => entry.Skill is not null)
                .ToLookup(entry => entry.Skill!.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _diskEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Skill is not { } skill)
                {
                    rows.Add(new(DynamicCapabilityKind.Skill, Path.GetFileName(entry.Path), entry.Scope, "error",
                        $"{entry.Path}: {entry.Error}"));
                    continue;
                }

                var status = !ReferenceEquals(_effective.GetValueOrDefault(skill.Name), skill) ? "shadowed"
                    : skill.DisableModelInvocation ? "manual" : "active";
                var detail = $"{entry.Path}\n{skill.Description}";
                var canRemove = entry.Scope is "project" or "global" &&
                    byName[skill.Name].Count(candidate => candidate.Scope == entry.Scope) == 1;
                rows.Add(new(DynamicCapabilityKind.Skill, skill.Name, skill.Scope, status, detail, CanRemove: canRemove));
            }
            if (!_diskProjectTrusted)
                rows.AddRange(_roots.Where(root => root.RequiresProjectTrust).SelectMany(root => ListBlockedSkills(root, ct)));
            return Task.FromResult<IReadOnlyList<DynamicCapabilityEntry>>(rows.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray());
        }
    }

    private static IEnumerable<DynamicCapabilityEntry> ListBlockedSkills(DiskRoot root, CancellationToken ct)
    {
        var (directories, error) = ReadSkillDirectories(root.Path);
        if (error is not null)
            yield return new(DynamicCapabilityKind.Skill, Path.GetFileName(root.Path), root.Scope, "error", $"{root.Path}: {error}");

        foreach (var directory in directories)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            if (FindSkillFile(directory, name) is not null)
                yield return new(DynamicCapabilityKind.Skill, name, root.Scope, "blocked", $"项目未受信任：{directory}");
        }
    }

    public Task<string> ManageDynamicAsync(DynamicCapabilityAction action, string name, string scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("需要技能名称。", nameof(name));
        if (action == DynamicCapabilityAction.Remove)
            return Task.FromResult(RemoveDynamicSkill(name, scope));
        if (action is not (DynamicCapabilityAction.SaveProject or DynamicCapabilityAction.SaveGlobal))
            throw new ArgumentOutOfRangeException(nameof(action));
        if (scope != "session") throw new ArgumentException("只能保存 session 作用域中的技能。", nameof(scope));

        var destinationScope = action == DynamicCapabilityAction.SaveProject ? "project" : "global";
        SkillDefinition skill;
        string sha256;
        lock (_gate)
        {
            if (!_sessionSkills.TryGetValue(name, out var sessionSkill))
                throw new InvalidOperationException($"session 作用域中不存在技能 '{name}'。");
            skill = sessionSkill;
            sha256 = PersistDiskSkillLocked(skill, destinationScope, overwrite: false);
        }
        OnChanged?.Invoke("upsert", skill.Name, destinationScope, sha256);
        return Task.FromResult($"已保存技能 {destinationScope}:{skill.Name}，当前会话继续使用 session 版本。");
    }

    private string RemoveDynamicSkill(string name, string scope)
    {
        if (scope == "session")
        {
            if (!RemoveSessionSkill(name))
                throw new InvalidOperationException($"session 作用域中不存在技能 '{name}'。");
            return $"已移除技能 session:{name}（立即生效）。";
        }
        if (scope is not ("project" or "global"))
            throw new ArgumentException($"作用域 '{scope}' 不支持移除技能。", nameof(scope));

        SkillDefinition skill;
        lock (_gate)
        {
            DemandProjectTrust(scope);
            var root = ResolveWritableRoot(scope);
            var matches = ReadDiskEntries(new(root, scope))
                .Select(entry => entry.Skill)
                .OfType<SkillDefinition>()
                .Where(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException($"{scope} 作用域中不存在可移除的技能 '{name}'。");
            if (matches.Length > 1)
                throw new InvalidOperationException($"{scope} 作用域中存在多个同名技能 '{name}'。");
            skill = matches[0];
            if (!DeleteDiskSkillLocked(scope, skill.Directory))
                throw new InvalidOperationException($"{scope} 作用域中已不存在技能 '{name}'。");
        }
        OnChanged?.Invoke("delete", skill.Name, scope, string.Empty);
        return $"已删除技能 {scope}:{skill.Name}（立即生效）。";
    }

    private bool IsProjectTrusted => _projectTrusted?.Invoke() != false;

    private bool SyncIfChangedLocked()
    {
        var projectTrusted = IsProjectTrusted;
        var stamp = ComputeDiskStamp(projectTrusted);
        if (projectTrusted == _diskProjectTrusted && string.Equals(stamp, _diskStamp, StringComparison.Ordinal)) return false;
        ReloadDiskLocked(projectTrusted, stamp);
        return true;
    }

    private void ReloadDiskLocked()
    {
        var projectTrusted = IsProjectTrusted;
        ReloadDiskLocked(projectTrusted, ComputeDiskStamp(projectTrusted));
    }

    private void ReloadDiskLocked(bool projectTrusted, string stamp)
    {
        _diskEntries = _roots.Where(root => projectTrusted || !root.RequiresProjectTrust)
            .SelectMany(ReadDiskEntries).ToArray();
        _diskProjectTrusted = projectTrusted;
        _diskStamp = stamp;
        RebuildEffectiveLocked();
    }

    private static IEnumerable<DiskEntry> ReadDiskEntries(DiskRoot root)
    {
        var (directories, error) = ReadSkillDirectories(root.Path);
        if (error is not null)
            yield return new DiskEntry(root.Path, root.Scope, null, error);

        foreach (var directory in directories)
        {
            var skill = TryLoad(directory, root.Scope, out var loadError);
            if (skill is not null || loadError is not null)
                yield return new DiskEntry(directory, root.Scope, skill, loadError);
        }
    }

    private static (IReadOnlyList<string> Directories, string? Error) ReadSkillDirectories(string root)
    {
        try { return (Directory.GetDirectories(root).OrderBy(path => path, StringComparer.Ordinal).ToArray(), null); }
        catch (DirectoryNotFoundException) { return ([], null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ([], error.Message); }
    }

    private void RebuildEffectiveLocked()
    {
        var merged = new Dictionary<string, SkillDefinition>(_sessionSkills, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _diskEntries)
        {
            if (entry.Skill is { } skill) merged.TryAdd(skill.Name, skill);
        }
        _effective = merged;
    }

    private string ComputeDiskStamp(bool projectTrusted)
    {
        var sb = new StringBuilder(256);
        foreach (var source in _roots)
        {
            if (!projectTrusted && source.RequiresProjectTrust) continue;
            var root = source.Path;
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
                    var file = FindSkillFile(directory, name);
                    sb.Append(name).Append('=').Append(Directory.GetLastWriteTimeUtc(directory).Ticks);
                    if (file is not null)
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

    private static string? FindSkillFile(string directory, string name)
    {
        var file = Path.Combine(directory, "SKILL.md");
        if (File.Exists(file)) return file;
        file = Path.Combine(directory, name + ".md");
        return File.Exists(file) ? file : null;
    }

    private static SkillDefinition? TryLoad(string directory, string scope, out string? error)
    {
        error = null;
        try
        {
            var name = Path.GetFileName(directory);
            var file = FindSkillFile(directory, name);
            if (file is null) return null;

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
        catch (Exception exception)
        {
            error = exception.Message;
            return null;
        }
    }

    /// <summary>拆分 YAML frontmatter；不引入 YAML 依赖，只读取顶层 key: value。</summary>
    private static (Dictionary<string, string> Frontmatter, string Body) SplitFrontmatter(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!text.StartsWith("---", StringComparison.Ordinal)) return (map, text);

        var lines = text.Split('\n');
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
            return Regex.Replace(value[1..^1], """\\(["\\nr])""", match => match.Value[1] switch
            {
                'n' => "\n",
                'r' => "\r",
                _ => match.Value[1..]
            });
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        return value.Trim('"', '\'');
    }

    private static string QuoteYamlScalar(string value, bool preserveLineBreaks = false)
    {
        if (!preserveLineBreaks)
            value = value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Trim();
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
        return "\"" + escaped + "\"";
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

        var skill = new SkillDefinition(name!, description, "(session)", instructions.Trim(), disable, scope);
        if (scope == "session")
        {
            var bytes = EncodeSkill(skill);
            lock (_gate)
            {
                SyncIfChangedLocked();
                _sessionSkills[skill.Name] = skill;
                RebuildEffectiveLocked();
            }
            OnChanged?.Invoke("upsert", skill.Name, scope, Convert.ToHexString(SHA256.HashData(bytes)));
            return new PureToolResult(callId, true, $"已热更新技能 {scope}:{name}（立即生效，无需 /reload）。");
        }

        string sha256;
        bool shadowedBySession;
        lock (_gate)
        {
            Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
            sha256 = PersistDiskSkillLocked(skill, scope, overwrite: true);
            shadowedBySession = _sessionSkills.ContainsKey(skill.Name);
        }

        OnChanged?.Invoke("upsert", skill.Name, scope, sha256);
        var note = shadowedBySession ? "（提示：当前会话存在同名 session 覆盖，仍优先使用 session 版本）" : "";
        return new PureToolResult(callId, true, $"已写入并热加载技能 {scope}:{name}（立即生效，无需 /reload）。{note}");
    }

    private string PersistDiskSkillLocked(SkillDefinition skill, string scope, bool overwrite)
    {
        DemandProjectTrust(scope);
        var scopeRoot = ResolveWritableRoot(scope);
        var targetDir = Path.Combine(scopeRoot, skill.Name);
        var targetFile = Path.Combine(targetDir, "SKILL.md");
        EnsureNoReparsePointsUnder(GetScopeAnchor(scope), scopeRoot);
        EnsureWithinRoot(scopeRoot, targetDir);
        EnsureNoReparsePointsUnder(scopeRoot, targetDir);
        if (!overwrite)
            EnsureDestinationAvailable(scopeRoot, targetDir, skill.Name, scope);

        var bytes = EncodeSkill(skill, preserveDescriptionLineBreaks: !overwrite);
        Directory.CreateDirectory(targetDir);
        EnsureNoReparsePointsUnder(scopeRoot, targetFile);
        var temp = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            DemandProjectTrust(scope);
            File.Move(temp, targetFile, overwrite);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }

        ReloadDiskLocked();
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void EnsureDestinationAvailable(string scopeRoot, string targetDir, string name, string scope)
    {
        if (Directory.Exists(targetDir) || File.Exists(targetDir))
            throw new IOException($"{scope} 作用域中已存在技能 '{name}'。");

        var (directories, error) = ReadSkillDirectories(scopeRoot);
        if (error is not null) throw new IOException(error);
        foreach (var directory in directories)
        {
            var existing = TryLoad(directory, scope, out var loadError);
            if (loadError is not null) throw new IOException(loadError);
            if (string.Equals(Path.GetFileName(directory), name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(existing?.Name, name, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{scope} 作用域中已存在技能 '{name}'。");
        }
    }

    private void DemandProjectTrust(string scope)
    {
        if (scope == "project" && !IsProjectTrusted)
            throw new UnauthorizedAccessException("项目未受信任，不能修改 project 作用域中的技能。");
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
            if (!RemoveSessionSkill(name!))
                return new PureToolResult(callId, false, $"session 作用域中不存在技能 '{name}'。");
            return new PureToolResult(callId, true, $"已移除技能 session:{name}（立即生效）。");
        }

        lock (_gate)
        {
            Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
            DemandProjectTrust(scope);
            var targetDir = Path.Combine(ResolveWritableRoot(scope), name!);
            if (!DeleteDiskSkillLocked(scope, targetDir))
            {
                SyncIfChangedLocked();
                if (_effective.TryGetValue(name!, out var existing) && existing.Scope is "compat" or "builtin")
                    return new PureToolResult(callId, false,
                        $"技能 '{name}' 来自只读作用域 '{existing.Scope}'（{existing.Directory}），不能通过 skill 工具删除。");
                return new PureToolResult(callId, false, $"{scope} 作用域中不存在技能 '{name}'。");
            }
        }

        OnChanged?.Invoke("delete", name!, scope, string.Empty);
        return new PureToolResult(callId, true, $"已删除技能 {scope}:{name}（立即生效）。");
    }

    private bool RemoveSessionSkill(string name)
    {
        lock (_gate)
        {
            SyncIfChangedLocked();
            if (!_sessionSkills.Remove(name)) return false;
            RebuildEffectiveLocked();
        }
        OnChanged?.Invoke("delete", name, "session", string.Empty);
        return true;
    }

    private bool DeleteDiskSkillLocked(string scope, string targetDir)
    {
        var scopeRoot = ResolveWritableRoot(scope);
        if (Directory.Exists(scopeRoot))
            EnsureNoReparsePointsUnder(GetScopeAnchor(scope), scopeRoot);
        EnsureWithinRoot(scopeRoot, targetDir);
        if (!Directory.Exists(targetDir)) return false;

        EnsureNoReparsePointsInSubtree(scopeRoot, targetDir);
        Directory.Delete(targetDir, recursive: true);
        ReloadDiskLocked();
        return true;
    }

    private PureToolResult HandleReload(string callId)
    {
        int total, invocable;
        lock (_gate)
        {
            ReloadDiskLocked();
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

    private static byte[] EncodeSkill(SkillDefinition skill, bool preserveDescriptionLineBreaks = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(QuoteYamlScalar(skill.Name));
        sb.Append("description: ").AppendLine(QuoteYamlScalar(skill.Description, preserveDescriptionLineBreaks));
        if (skill.DisableModelInvocation)
            sb.AppendLine("disable-model-invocation: true");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(skill.Instructions);
        return Encoding.UTF8.GetBytes(sb.ToString());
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
