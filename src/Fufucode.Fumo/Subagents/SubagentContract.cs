using System.Text;
using System.Text.Json;

namespace Fufucode.Core.Backend;

public sealed record NativeSubagentDescriptor(string Name, string Description, string Mode);

public sealed record NativeSubagentProgress(
    string JobId,
    string Agent,
    string Kind,
    string? Detail,
    string? ParentJobId = null,
    string? Description = null);

/// <summary>原生会话与内置 Subagent 内核元工具之间的运行时契约。</summary>
public interface INativeSubagentRuntime : IAsyncDisposable
{
    bool IsActive { get; }
    PureToolDefinition ToolDefinition { get; }
    CapabilityDescriptor BuildDescriptor();
    Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default);
    /// <summary>检测项目/用户目录内 *.md 预设是否变更并原子刷新，不丢弃已有结果句柄。</summary>
    bool RefreshIfChanged();
    IReadOnlyList<NativeSubagentDescriptor> Agents { get; }
    string BuildPromptSection();
    /// <summary>0 工具单发轻量模型调用（会话自动命名等使用），失败返回 null 由调用方回退。</summary>
    Task<string?> RunUtilityAsync(string prompt, CancellationToken cancellationToken);
    /// <summary>会话热切换模型客户端或默认模型时同步更新，避免仍指向旧客户端/旧模型。</summary>
    void UpdateModelClient(IPureModelClient? modelClient, string? defaultModelId);
    void UpdateDefaultModel(string? defaultModelId);
    Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; set; }
    Func<IReadOnlyList<PureAgentMessage>>? HistoryProvider { get; set; }
    Func<GenerationFrame?>? ParentFrameProvider { get; set; }
    Func<PermissionMode>? ParentMode { get; set; }
    Func<ApprovalLevel>? ParentApprovalLevel { get; set; }
    Func<string?, CancellationToken, Task<long?>>? ContextLengthResolver { get; set; }
    Func<string?, bool?>? ImageInput { get; set; }
    Action<NativeSubagentProgress>? Progress { get; set; }
    Action<PureUsage>? OnUsage { get; set; }
}

/// <summary>单一 `subagent` 内核元工具的动态 Schema 构建器（按用户策略裁剪不可用字段）。</summary>
public static class NativeSubagentContract
{
    public const string ToolName = "subagent";

    private const string ResultReaderProperties = """
            "jobId": { "type": "string", "description": "交付卡中的任务 ID，不是文件路径" },
            "section": { "type": "string", "enum": ["report", "patch", "commands", "files", "trace"], "description": "默认 report；commands 为实际捕获的命令输出，不代表验收" },
            "offset": { "type": "integer", "minimum": 0, "description": "续读上一页给出的 nextOffset；默认 0" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 32000, "description": "单页字符数，默认 16000，上限 32000" }
        """;

    /// <summary>仅授权只读转交结果的最小 Schema（给携带 contextRefs 但未开嵌套的子代理）。</summary>
    public static PureToolDefinition ResultReader { get; } = new(
        ToolName,
        "只读父代理明确转交的子代理结果；不能派发新子代理。",
        $$"""
        { "type": "object", "required": ["action", "jobId"], "properties": {
            "action": { "type": "string", "enum": ["read_result"] },
            {{ResultReaderProperties}}
        } }
        """);

    /// <summary>默认全功能 Schema（供文档、测试与默认宽松策略复用）。</summary>
    public static PureToolDefinition DefaultDefinition { get; } = BuildDefinition(SubagentPolicy.Default);

    public static PureToolDefinition BuildDefinition(SubagentPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var taskProps = BuildTaskProperties(policy, includeSharedContext: false);
        var topProps = new StringBuilder();
        topProps.AppendLine("""    "action": { "type": "string", "enum": ["run", "list", "read_result"], "description": "默认 run；list 列出预设；read_result 分页续读超长结果/补丁/命令实录" },""");
        topProps.AppendLine("""    "context": { "type": "string", "description": "已知线索/契约/文件路径；使用 tasks[] 批跑时在顶层写一次即可全员共享，不要在每项重复" },""");
        var batchEnabled = policy.MaxBatchSize is null or > 1;
        if (batchEnabled)
        {
            var maxItemsLine = policy.MaxBatchSize is { } maxBatch ? $"      \"maxItems\": {maxBatch},\n" : "";
            topProps.AppendLine($$"""
                "tasks": {
                  "type": "array",
                  "minItems": 1,
            {{maxItemsLine}}      "description": "同回合一次并行派发多个独立子任务（共享顶层 context），全部完成后保序汇总返回",
                  "items": {
                    "type": "object",
                    "required": ["prompt"],
                    "properties": {
            {{Indent(taskProps, 10)}}
                    }
                  }
                },
            """);
        }
        topProps.AppendLine(Indent(taskProps, 4) + ",");
        topProps.AppendLine(ResultReaderProperties);

        var workspacesDesc = string.Join("/", policy.AllowedWorkspaces.WireNames());
        var schema = $$"""
        {
          "type": "object",
          "properties": {
        {{topProps.ToString().TrimEnd()}}
          }
        }
        """;

        return new PureToolDefinition(
            ToolName,
            $"派发轻量隔离上下文子代理（内核元工具，支持同回合真并行{(batchEnabled ? "及 tasks[] 批量共享 context" : "")}）。" +
            $"工作区可选 {workspacesDesc}；省略 prompt 与 tasks 时列出预设；正常结果全文直出，超长时用 read_result 分页续读。",
            schema);
    }

    private static string BuildTaskProperties(SubagentPolicy policy, bool includeSharedContext)
    {
        var lines = new List<string>
        {
            """ "description": { "type": "string", "description": "3–8 词简短任务标题（用于进度与状态栏展示）" }""",
            """ "name": { "type": "string", "description": "可选可读标识（小写字母/数字/-/_，≤32）" }""",
            """ "agent": { "type": "string", "description": "可选预设名（如 explore/general 或 .fumo/agents/*.md）；省略时按 workspace 选默认或匿名执行" }""",
            """ "prompt": { "type": "string", "description": "自包含任务说明（目标文件、改动/问题、期望输出）" }""",
        };
        if (includeSharedContext)
            lines.Add(""" "context": { "type": "string", "description": "可选任务私有补充线索" }""");

        var wsNames = policy.AllowedWorkspaces.WireNames();
        if (wsNames.Count > 0)
        {
            var enumJson = string.Join(", ", wsNames.Select(n => $"\"{n}\""));
            lines.Add($$""" "workspace": { "type": "string", "enum": [{{enumJson}}], "description": "none=纯推理零文件工具；shared_ro=共享只读；shared_rw=共享直写（须分配不重叠文件）；worktree=临时隔离副本产出补丁（用完即弃）" }""");
        }
        if (policy.AllowedWorkspaces.HasFlag(SubagentWorkspaceFlags.Worktree))
        {
            lines.Add(""" "apply": { "type": "boolean", "description": "仅 worktree：为 true 时先 git apply --check 再干净合回父工作区（失败不脏树）" }""");
            lines.Add(""" "baseRef": { "type": "string", "description": "仅 worktree：转交前序候选 jobId，校验补丁 SHA-256 后从其原始 baseHead 开临时副本复测" }""");
        }
        if (policy.AllowFork)
            lines.Add(""" "fork": { "type": "boolean", "description": "true 完整复用父会话前缀（锁父模型与推理档以命中前缀缓存）；false/省略空白启动" }""");
        if (policy.AllowAdHoc)
        {
            lines.Add(""" "systemPrompt": { "type": "string", "description": "可选临时角色系统提示词（覆盖预设正文；fork 时作为尾部任务角色说明）" }""");
            lines.Add(""" "tools": { "type": "array", "items": { "type": "string" }, "description": "可选工具白名单（按描述符效应与父权限实时求交集，只缩不扩）" }""");
            lines.Add(""" "excludeTools": { "type": "array", "items": { "type": "string" }, "description": "可选工具黑名单" }""");
        }
        if (policy.AllowModelOverride)
        {
            lines.Add(""" "model": { "type": "string", "description": "可选模型 id（fork 时忽略；若不在允许列表内直接报错不替换）" }""");
            lines.Add(""" "effort": { "type": "string", "enum": ["off", "low", "medium", "high", "xhigh", "max"], "description": "可选推理强度（fork 时忽略）" }""");
        }
        lines.Add(""" "maxTurns": { "type": "integer", "minimum": 1, "description": "可选最大模型轮次预算（受用户策略封顶）" }""");
        lines.Add(""" "timeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600, "description": "可选超时秒数（受用户策略封顶）" }""");
        if (policy.MaxDepth is null or > 0)
            lines.Add(""" "maxDepth": { "type": "integer", "minimum": 0, "description": "可选剩余嵌套深度上限（只能低于或等于当前剩余深度）" }""");
        lines.Add(""" "approvalLevel": { "type": "string", "enum": ["Automatic", "Rules", "Human"], "description": "可选审批收紧档（只能比父会话更严，不能放宽）" }""");
        lines.Add(""" "outputSchema": { "description": "可选 JSON Schema（对象或 JSON 字符串）；用于校验最终输出" }""");
        lines.Add(""" "schemaMode": { "type": "string", "enum": ["permissive", "strict"], "description": "默认 permissive（校验不符时保留原文并警告）；strict 直接判失败" }""");
        lines.Add(""" "contextRefs": { "type": "array", "items": { "type": "string" }, "description": "明确转交给本次子代理的只读 jobId 列表，按需拉取不复制历史" }""");
        return string.Join(",\n", lines.Select(l => l.TrimStart()));
    }

    private static string Indent(string text, int spaces)
    {
        var pad = new string(' ', spaces);
        return string.Join("\n", text.Split('\n').Select(line => pad + line));
    }

    /// <summary>判断一次 subagent 调用是否严格只读（供 Plan 模式与 Rules 审批放行 list/read_result/none/shared_ro）。</summary>
    public static bool IsReadOnlyCall(PureToolCall call, AgentRegistry registry)
    {
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "run";
            if (action is "list" or "read_result") return true;
            if (action is not "run") return false;
            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind != JsonValueKind.Null)
            {
                if (tasks.ValueKind != JsonValueKind.Array) return false;
                var count = 0;
                foreach (var item in tasks.EnumerateArray())
                {
                    count++;
                    if (item.ValueKind != JsonValueKind.Object || !TaskIsReadOnly(item, registry))
                        return false;
                }
                return count > 0;
            }
            if (!root.TryGetProperty("prompt", out var p) || p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString()))
                return true;
            return TaskIsReadOnly(root, registry);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>判断一次 subagent 调用是否会修改父工作区（仅 shared_rw 或 worktree+apply=true 需调度屏障）。</summary>
    public static bool MutatesParentWorkspace(PureToolCall call, AgentRegistry registry)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "run";
            if (action is "list" or "read_result") return false;
            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tasks.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && TaskMutatesParent(item, registry))
                        return true;
                return false;
            }
            if (!root.TryGetProperty("prompt", out var p) || p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString()))
                return false;
            return TaskMutatesParent(root, registry);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TaskIsReadOnly(JsonElement item, AgentRegistry registry)
    {
        if (!TryResolveWorkspace(item, registry, out var effective))
            return false;
        return effective is SubagentWorkspace.None or SubagentWorkspace.SharedRo;
    }

    private static bool TaskMutatesParent(JsonElement item, AgentRegistry registry)
    {
        if (!TryResolveWorkspace(item, registry, out var effective))
            return false;
        if (effective == SubagentWorkspace.SharedRw) return true;
        return effective == SubagentWorkspace.Worktree &&
               item.TryGetProperty("apply", out var apply) &&
               apply.ValueKind == JsonValueKind.True;
    }

    private static bool TryResolveWorkspace(JsonElement item, AgentRegistry registry, out SubagentWorkspace effective)
    {
        if (item.TryGetProperty("workspace", out var wsElem) && wsElem.ValueKind != JsonValueKind.Null)
        {
            if (wsElem.ValueKind != JsonValueKind.String ||
                SubagentWorkspaceExtensions.TryParse(wsElem.GetString()) is not { } parsed)
            {
                effective = SubagentWorkspace.SharedRw;
                return false;
            }
            effective = parsed;
            return true;
        }
        var agentName = item.TryGetProperty("agent", out var agElem) && agElem.ValueKind == JsonValueKind.String
            ? agElem.GetString()
            : null;
        if (!string.IsNullOrWhiteSpace(agentName) && registry.TryGet(agentName.Trim(), out var preset))
        {
            effective = preset.Workspace;
            return true;
        }
        effective = SubagentWorkspace.SharedRo;
        return true;
    }
}
