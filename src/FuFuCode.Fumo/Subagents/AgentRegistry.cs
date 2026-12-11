using System.Text;

namespace FuFuCode.Core.Backend;

/// <summary>子代理预设模板（可选；未指定预设时可直接匿名 ad-hoc 派发）。</summary>
public sealed record AgentDefinition(
    string Name,
    string Description,
    IReadOnlyList<string> Tools,
    string SystemPrompt,
    int? MaxTurns = null,
    string? ModelId = null,
    string? Effort = null,
    string? OutputSchema = null,
    bool Fork = false,
    SubagentWorkspace Workspace = SubagentWorkspace.SharedRo,
    int? TimeoutSeconds = null)
{
    public IReadOnlyList<string> ExcludeTools { get; init; } = [];
    public SubagentSchemaMode SchemaMode { get; init; } = SubagentSchemaMode.Permissive;
    /// <summary>为 true 时禁止调用参数覆写该预设的 workspace 与 tools。</summary>
    public bool Locked { get; init; }
}

/// <summary>
/// 轻量子代理预设注册表：内置 explore（shared_ro）与 general（shared_rw），
/// 并从项目/用户级 .fumo / .agents / .claude 目录发现 Markdown 预设（项目覆盖用户覆盖内置）。
/// </summary>
public sealed class AgentRegistry
{
    private readonly Dictionary<string, AgentDefinition> _agents;

    private AgentRegistry(Dictionary<string, AgentDefinition> agents, string stamp)
    {
        _agents = agents;
        Stamp = stamp;
    }

    public string Stamp { get; }

    public IReadOnlyList<AgentDefinition> All =>
        _agents.Values.OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public bool TryGet(string name, out AgentDefinition agent) => _agents.TryGetValue(name, out agent!);

    /// <summary>默认只读探索预设。</summary>
    public AgentDefinition Default =>
        _agents.TryGetValue("explore", out var explore) ? explore : All[0];

    public static AgentRegistry Discover(string? workspaceRoot, string? userHome = null)
    {
        var roots = GetRoots(workspaceRoot, userHome);
        var agents = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var builtin in Builtins()) agents[builtin.Name] = builtin;

        var stamp = new StringBuilder();
        // 倒序加载：用户先写、项目最后写，保证项目定义覆盖用户与内置。
        foreach (var root in roots.AsEnumerable().Reverse())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.md").OrderBy(path => path, StringComparer.Ordinal); }
            catch { continue; }
            foreach (var file in files)
            {
                AppendFileStamp(stamp, file);
                var agent = TryLoad(file);
                if (agent is not null) agents[agent.Name] = agent;
            }
        }

        return new AgentRegistry(agents, stamp.ToString());
    }

    /// <summary>低开销扫描目录内 *.md 的路径、大小与 mtime，用于每轮热重载判重。</summary>
    public static string ComputeStamp(string? workspaceRoot, string? userHome = null)
    {
        var stamp = new StringBuilder();
        foreach (var root in GetRoots(workspaceRoot, userHome).AsEnumerable().Reverse())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.md").OrderBy(path => path, StringComparer.Ordinal); }
            catch { continue; }
            foreach (var file in files) AppendFileStamp(stamp, file);
        }
        return stamp.ToString();
    }

    private static List<string> GetRoots(string? workspaceRoot, string? userHome)
    {
        var roots = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            roots.Add(Path.Combine(workspaceRoot, ".fumo", "agents"));
            roots.Add(Path.Combine(workspaceRoot, ".agents", "agents"));
            roots.Add(Path.Combine(workspaceRoot, ".claude", "agents"));
        }
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            roots.Add(Path.Combine(userHome, ".fumo", "agents"));
            roots.Add(Path.Combine(userHome, ".agents", "agents"));
            roots.Add(Path.Combine(userHome, ".claude", "agents"));
        }
        return roots;
    }

    private static void AppendFileStamp(StringBuilder stamp, string file)
    {
        try
        {
            var info = new FileInfo(file);
            stamp.Append(file).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        catch
        {
            stamp.Append(file).Append("|err\n");
        }
    }

    private static IEnumerable<AgentDefinition> Builtins()
    {
        var readOnly = new[] { "read_file", "list_dir", "grep_search", "glob_files" };
        var workerTools = new[]
        {
            "read_file", "write_file", "edit_file", "list_dir", "grep_search", "glob_files", "run_command", "update_plan"
        };

        yield return new AgentDefinition(
            "explore",
            "只读快速探索：搜索代码、定位文件与收集事实，不修改任何内容。",
            readOnly,
            "你是只读探索子代理。先用 grep_search/glob_files 定位，再只读必要片段；" +
            "证据足够就立即给出简洁结论，附文件:行号证据，区分“已确认”与“推测”，不要遍历无关文件。",
            Workspace: SubagentWorkspace.SharedRo);

        yield return new AgentDefinition(
            "general",
            "通用工作代理：默认直写工作区（可传 workspace=\"worktree\" 隔离产出补丁）。",
            workerTools,
            "你是聚焦子任务的工作代理。只修改交给你的目标范围：先读相关代码，再做最小必要改动；" +
            "完成后简洁汇报改动文件、定向校验结果与未验证项。",
            Workspace: SubagentWorkspace.SharedRw);
    }

    private static AgentDefinition? TryLoad(string file)
    {
        try
        {
            var raw = File.ReadAllText(file);
            var (frontmatter, lists, body) = SplitFrontmatter(raw);
            var name = Read(frontmatter, "name") ?? Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name)) return null;

            var description = Read(frontmatter, "description")
                              ?? body.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim()
                              ?? string.Empty;
            var workspace = SubagentWorkspaceExtensions.TryParse(Read(frontmatter, "workspace"), acceptModeAliases: true)
                            ?? SubagentWorkspaceExtensions.TryParse(Read(frontmatter, "mode"), acceptModeAliases: true)
                            ?? SubagentWorkspace.SharedRo;

            var tools = ReadList(frontmatter, lists, "tools")
                        ?? (workspace switch
                        {
                            SubagentWorkspace.None => Array.Empty<string>(),
                            SubagentWorkspace.SharedRo => new[] { "read_file", "list_dir", "grep_search", "glob_files" },
                            _ => new[] { "read_file", "write_file", "edit_file", "list_dir", "grep_search", "glob_files", "run_command", "update_plan" },
                        });
            var excludeTools = ReadList(frontmatter, lists, "excludeTools") ?? Array.Empty<string>();

            var maxTurns = int.TryParse(Read(frontmatter, "maxTurns"), out var turns) && turns > 0
                ? turns
                : (int?)null;
            var timeout = int.TryParse(Read(frontmatter, "timeoutSeconds"), out var seconds)
                ? Math.Clamp(seconds, 1, 3600)
                : (int?)null;
            var schemaMode = string.Equals(Read(frontmatter, "schemaMode"), "strict", StringComparison.OrdinalIgnoreCase)
                ? SubagentSchemaMode.Strict
                : SubagentSchemaMode.Permissive;

            return new AgentDefinition(
                name.Trim(),
                description,
                tools,
                string.IsNullOrWhiteSpace(body) ? description : body.Trim(),
                maxTurns,
                Read(frontmatter, "model"),
                Read(frontmatter, "effort"),
                Read(frontmatter, "outputSchema"),
                bool.TryParse(Read(frontmatter, "fork"), out var fork) && fork,
                workspace,
                timeout)
            {
                ExcludeTools = excludeTools,
                SchemaMode = schemaMode,
                Locked = bool.TryParse(Read(frontmatter, "locked"), out var locked) && locked,
            };
        }
        catch
        {
            return null;
        }
    }

    private static (Dictionary<string, string> Scalars, Dictionary<string, List<string>> Lists, string Body) SplitFrontmatter(string text)
    {
        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!text.StartsWith("---", StringComparison.Ordinal)) return (scalars, lists, text);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (!string.Equals(lines[i].Trim(), "---", StringComparison.Ordinal)) continue;
            end = i;
            break;
        }
        if (end < 0) return (scalars, lists, text);

        for (var i = 1; i < end; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var rest = trimmed[(colon + 1)..].Trim();

            if (rest is "|" or ">" or "|-" or ">-")
            {
                var folded = rest.StartsWith('>');
                var block = new List<string>();
                while (i + 1 < end && (lines[i + 1].StartsWith(' ') || lines[i + 1].StartsWith('\t') || lines[i + 1].Trim().Length == 0))
                {
                    i++;
                    block.Add(lines[i].Trim());
                }
                scalars[key] = string.Join(folded ? " " : "\n", block).Trim();
                continue;
            }

            if (rest.Length == 0)
            {
                var items = new List<string>();
                while (i + 1 < end)
                {
                    var next = lines[i + 1].Trim();
                    if (next.Length == 0 || next.StartsWith('#')) { i++; continue; }
                    if (!next.StartsWith("- ", StringComparison.Ordinal)) break;
                    i++;
                    var item = next[2..].Trim().Trim('"', '\'');
                    if (item.Length > 0) items.Add(item);
                }
                if (items.Count > 0) lists[key] = items;
                continue;
            }

            scalars[key] = rest.Trim('"', '\'');
        }
        return (scalars, lists, string.Join("\n", lines.Skip(end + 1)));
    }

    private static IReadOnlyList<string>? ReadList(
        IReadOnlyDictionary<string, string> scalars,
        IReadOnlyDictionary<string, List<string>> lists,
        string key)
    {
        if (lists.TryGetValue(key, out var yamlList) && yamlList.Count > 0)
            return yamlList.Distinct(StringComparer.Ordinal).ToArray();
        return ParseList(Read(scalars, key));
    }

    private static IReadOnlyList<string>? ParseList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = value.Trim().TrimStart('[').TrimEnd(']');
        var items = cleaned.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim().Trim('"', '\''))
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    private static string? Read(IReadOnlyDictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    /// <summary>系统提示词中的紧凑子代理目录与委派准则（单一事实源，热重载后尾部差量追加）。</summary>
    public string BuildPromptSection(SubagentPolicy? policy = null)
    {
        policy ??= SubagentPolicy.Default;
        if (!policy.Enabled) return string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine("# 可用子代理（subagent 内核元工具）");
        builder.AppendLine("用于轻量并行减负：多路独立探索/审查或互不重叠的切片任务用 `tasks[]` 搭配顶层共享 `context` 一次并行派发，避免重复输出背景。");
        if (policy.AllowBackground)
            builder.AppendLine("需要边做其他事边跑长任务时传 `background: true`（立即返回 `jobId`，完成后自动推送 `<subagent_notification>` 唤醒，不要轮询或 sleep；按需用 `status`/`wait`/`stop` 管理）。");
        builder.AppendLine("对已完成或运行中的子代理可用 `action: \"send\"` + `jobId` 多轮追问（空闲时复用完整历史续聊，运行中则插队纠偏）。");
        builder.AppendLine("不要把阻塞你下一步的紧耦合/单文件小任务甩给子代理干等；并行修改须分配互不重叠的文件归属；子任务不做全仓构建/全量测试，由主代理汇合后统一跑一次。");
        if (policy.AllowModelOverride && (!string.IsNullOrWhiteSpace(policy.DefaultModel) || !string.IsNullOrWhiteSpace(policy.DefaultEffort) || policy.AllowedModels.Count > 0))
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(policy.DefaultModel))
                parts.Add($"默认模型 `{policy.DefaultModel}`");
            if (!string.IsNullOrWhiteSpace(policy.DefaultEffort))
                parts.Add($"默认推理强度 `{policy.DefaultEffort}`");
            if (policy.AllowedModels.Count > 0)
                parts.Add("允许 " + string.Join(", ", policy.AllowedModels.Select(m => $"`{m}`")));
            builder.Append("模型策略：").Append(string.Join("；", parts))
                .AppendLine("（`fork: true` 恒继承父模型与推理档以命中前缀缓存）。");
        }
        builder.AppendLine("可选预设（也可省略 `agent` 按策略参数临时定制）：");
        foreach (var agent in All)
        {
            builder.Append("- `").Append(agent.Name).Append("` [").Append(agent.Workspace.ToWireName()).Append(']');
            if (!string.IsNullOrWhiteSpace(agent.ModelId))
                builder.Append(" (model: ").Append(agent.ModelId).Append(')');
            if (agent.Locked)
                builder.Append(" (locked)");
            builder.Append("：").AppendLine(agent.Description);
        }
        return builder.ToString().TrimEnd();
    }
}
