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

/// <summary>后台异步子代理完成通知（用于推式唤醒父会话或在下轮模型请求前尾部注入）。</summary>
public sealed record NativeSubagentNotification(
    string JobId,
    string Agent,
    string Workspace,
    bool Success,
    bool Stopped,
    int Turn,
    string CardContent,
    string? Description = null);

/// <summary>宿主用于展示与单作业控制（取消 / 恢复续跑）的子代理线程快照。</summary>
public sealed record NativeSubagentJobSnapshot(
    string JobId,
    string Agent,
    string Workspace,
    string State,
    int TurnCount,
    long ElapsedMs,
    int ToolCalls,
    bool Resumable,
    bool CanStop,
    string? Description = null,
    string? ParentJobId = null,
    string? LastDetail = null,
    DateTimeOffset? FirstAt = null,
    DateTimeOffset? LastAt = null);

/// <summary>宿主单作业控制操作结果（取消 / 恢复续跑）。</summary>
public sealed record NativeSubagentControlResult(bool Accepted, string Message, string? JobId = null);

/// <summary>原生会话与内置 Subagent 内核元工具之间的运行时契约。</summary>
public interface INativeSubagentRuntime : IAsyncDisposable
{
    bool IsActive { get; }
    /// <summary>当前策略生效的交付卡与后台通知单次内联直出字符上限。</summary>
    int InlineResultChars { get; }
    PureToolDefinition ToolDefinition { get; }
    CapabilityDescriptor BuildDescriptor();
    Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default);
    /// <summary>检测项目/用户目录内 *.md 预设是否变更并原子刷新，不丢弃已有结果句柄与对话线程。</summary>
    bool RefreshIfChanged();
    IReadOnlyList<NativeSubagentDescriptor> Agents { get; }
    string BuildPromptSection();
    /// <summary>0 工具单发轻量模型调用（会话自动命名等使用），失败返回 null 由调用方回退。</summary>
    Task<string?> RunUtilityAsync(string prompt, CancellationToken cancellationToken);
    /// <summary>会话热切换模型客户端或默认模型时同步更新，避免仍指向旧客户端/旧模型。</summary>
    void UpdateModelClient(IPureModelClient? modelClient, string? defaultModelId);
    void UpdateDefaultModel(string? defaultModelId);
    /// <summary>取消全部运行中的后台子代理（父会话 Stop/Dispose 时调用），保留已完成历史。</summary>
    void CancelAllBackground();
    /// <summary>列出本会话中所有可观察的子代理线程快照（含已中断、已完成与重启后从磁盘恢复的线程）。</summary>
    IReadOnlyList<NativeSubagentJobSnapshot> ListJobs();
    /// <summary>取消单个运行中的子代理（支持后台任务与同步批跑中的单个任务），保留上下文供恢复。</summary>
    Task<NativeSubagentControlResult> StopJobAsync(string jobId, CancellationToken cancellationToken = default);
    /// <summary>恢复或续聊指定子代理（默认后台异步执行，完成后推送 &lt;subagent_notification&gt; 唤醒父会话）。</summary>
    Task<NativeSubagentControlResult> ResumeJobAsync(string jobId, string? prompt = null, bool background = true, CancellationToken cancellationToken = default);
    Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; set; }
    Func<IReadOnlyList<PureAgentMessage>>? HistoryProvider { get; set; }
    /// <summary>父会话的项目约定段；非 fork 子代理据此获得仓库纪律（精简后注入）。</summary>
    Func<string?>? ProjectInstructionsProvider { get; set; }
    Func<GenerationFrame?>? ParentFrameProvider { get; set; }
    Func<PermissionMode>? ParentMode { get; set; }
    Func<ApprovalLevel>? ParentApprovalLevel { get; set; }
    Func<string?, CancellationToken, Task<long?>>? ContextLengthResolver { get; set; }
    Func<string?, bool?>? ImageInput { get; set; }
    Action<NativeSubagentProgress>? Progress { get; set; }
    Action<PureUsage>? OnUsage { get; set; }
    /// <summary>后台子代理（无人正在 wait 时）完成或失败后的自动推式通知回调。</summary>
    Action<NativeSubagentNotification>? OnBackgroundCompleted { get; set; }
    /// <summary>后台子代理启停状态回调：(jobId, label, isRunning)。</summary>
    Action<string, string, bool>? OnBackgroundStateChanged { get; set; }
}

/// <summary>单一 `subagent` 内核元工具的动态 Schema 构建器（按用户策略裁剪不可用字段）。</summary>
public static class NativeSubagentContract
{
    public const string ToolName = "subagent";

    private const string ResultReaderProperties = """
            "jobId": { "type": "string", "description": "交付卡或后台启动返回的任务 ID（用于 send/status/wait/stop/read_result），不是文件路径" },
            "section": { "type": "string", "enum": ["report", "patch", "commands", "files", "trace"], "description": "默认 report；commands 为实际捕获的命令输出，不代表验收" },
            "offset": { "type": "integer", "minimum": 0, "description": "续读上一页给出的 nextOffset；默认 0" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 32000, "description": "单页字符数，默认 16000，上限 32000" }
        """;

    /// <summary>仅授权只读转交结果的最小 Schema（给携带 contextRefs 但未开嵌套的子代理）。</summary>
    public static PureToolDefinition ResultReader { get; } = new(
        ToolName,
        "只读父代理明确转交的子代理结果；不能派发或追问子代理。",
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
        var actionEnum = policy.AllowBackground
            ? "\"run\", \"send\", \"status\", \"wait\", \"stop\", \"list\", \"read_result\""
            : "\"run\", \"send\", \"list\", \"read_result\"";
        var actionDesc = policy.AllowBackground
            ? "默认 run；send 按 jobId 多轮追问（空闲续聊，运行中插队纠偏）；status 查状态；wait 等待完成；stop 停止后台任务；list 列出预设；read_result 分页续读"
            : "默认 run；send 按 jobId 对已完成子代理多轮追问；list 列出预设；read_result 分页续读超长结果/补丁/命令实录";
        topProps.AppendLine($$"""    "action": { "type": "string", "enum": [{{actionEnum}}], "description": "{{actionDesc}}" },""");
        topProps.AppendLine("""    "context": { "type": "string", "description": "已知线索/契约/文件路径；使用 tasks[] 批跑时在顶层写一次即可全员共享，不要在每项重复" },""");
        if (policy.AllowBackground)
        {
            topProps.AppendLine("""    "background": { "type": "boolean", "description": "true 后台异步启动并立即返回 jobId，完成后自动推送 <subagent_notification>（无需轮询或 sleep）；支持 run / tasks[] / send" },""");
            topProps.AppendLine("""    "jobIds": { "type": "array", "items": { "type": "string" }, "description": "可选：status / wait / stop 指定多个 jobId；省略 jobId 与 jobIds 时作用于全部运行中/近期任务" },""");
            topProps.AppendLine("""    "waitAny": { "type": "boolean", "description": "仅 wait：true 表示任一目标完成即返回；默认 false 等全部完成" },""");
        }
        var batchEnabled = policy.MaxBatchSize is null or > 1;
        if (batchEnabled)
        {
            var maxItemsLine = policy.MaxBatchSize is { } maxBatch ? $"      \"maxItems\": {maxBatch},\n" : "";
            topProps.AppendLine($$"""
                "tasks": {
                  "type": "array",
                  "minItems": 1,
            {{maxItemsLine}}      "description": "同回合一次并行派发多个独立子任务（共享顶层 context）；background=true 时全部异步启动并立即返回 jobIds，否则完成后保序汇总返回",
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
            $"派发轻量隔离上下文子代理（内核元工具，支持同回合真并行{(batchEnabled ? "、tasks[] 批跑共享 context" : "")}" +
            $"{(policy.AllowBackground ? "、background=true 异步推送唤醒" : "")}及 send 多轮追问）。" +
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
            """ "prompt": { "type": "string", "description": "自包含任务说明（或 send 追问/纠偏消息）" }""",
        };
        if (includeSharedContext)
            lines.Add(""" "context": { "type": "string", "description": "可选任务私有补充线索" }""");

        var wsNames = policy.AllowedWorkspaces.WireNames();
        if (wsNames.Count > 0)
        {
            var enumJson = string.Join(", ", wsNames.Select(n => $"\"{n}\""));
            lines.Add($$""" "workspace": { "type": "string", "enum": [{{enumJson}}], "description": "none=纯推理零文件工具；shared_ro=共享只读；shared_rw=共享直写（须分配不重叠文件）；worktree=临时隔离副本产出补丁（用完即弃，send 续聊自动还原累计补丁）" }""");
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
        lines.Add(""" "timeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600, "description": "可选超时秒数（wait 时为等待超时，不取消运行中任务）" }""");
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

    /// <summary>判断一次 subagent 调用是否严格只读（供 Plan 模式与 Rules 审批放行）。</summary>
    public static bool IsReadOnlyCall(
        PureToolCall call,
        AgentRegistry registry,
        Func<string, SubagentWorkspace?>? resolveThreadWorkspace = null)
    {
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "run";
            if (action is "list" or "read_result" or "status" or "wait" or "stop") return true;
            if (action is "send")
            {
                if (!root.TryGetProperty("jobId", out var j) || j.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(j.GetString()))
                    return false;
                var ws = resolveThreadWorkspace?.Invoke(j.GetString()!.Trim());
                return ws is SubagentWorkspace.None or SubagentWorkspace.SharedRo;
            }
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

    /// <summary>判断一次 subagent 调用是否会同步修改父工作区（仅同步 shared_rw 或 worktree+apply=true 需调度屏障）。</summary>
    public static bool MutatesParentWorkspace(
        PureToolCall call,
        AgentRegistry registry,
        Func<string, SubagentWorkspace?>? resolveThreadWorkspace = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "run";
            if (action is "list" or "read_result" or "status" or "wait" or "stop") return false;
            // background=true 立即返回句柄，不阻塞同回合其它工具启动（内部写入仍经 WorkspaceTimeline._writes 串行拍照）。
            if (root.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.True)
                return false;
            if (action is "send")
            {
                if (!root.TryGetProperty("jobId", out var j) || j.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(j.GetString()))
                    return false;
                var ws = resolveThreadWorkspace?.Invoke(j.GetString()!.Trim());
                if (ws == SubagentWorkspace.SharedRw) return true;
                return ws == SubagentWorkspace.Worktree &&
                       root.TryGetProperty("apply", out var apply) &&
                       apply.ValueKind == JsonValueKind.True;
            }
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
