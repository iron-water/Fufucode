using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

/// <summary>纯 C# 内核使用的角色。</summary>
public enum PureAgentRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>六级权限天梯模式（对标 Claude Code / Codex）。</summary>
public enum PermissionMode
{
    Default = 0,
    DontAsk = 0,
    AcceptEdits = 1,
    Plan = 2,
    Auto = 3,
    BypassPermissions = 4,
}

/// <summary>工具动作契约定义（名称、说明、参数 JSON Schema）。</summary>
public sealed record PureToolDefinition(string Name, string Description, string ParametersJsonSchema);

/// <summary>一次模型请求（无外部 Node/Python 依赖，纯托管）。</summary>
public sealed record PureModelRequest(
    IReadOnlyList<PureAgentMessage> Messages,
    IReadOnlyList<string> ToolNames,
    string? ModelId = null,
    IReadOnlyList<PureToolDefinition>? ToolDefinitions = null,
    string? ReasoningEffort = null,
    /// <summary>采样温度；null 表示不发送该字段，沿用端点默认值。</summary>
    double? Temperature = null,
    /// <summary>是否允许模型使用线协议自带的服务端联网搜索；仅在端点支持且未与客户端工具同名冲突时发送。</summary>
    bool NativeWebSearch = false);

/// <summary>模型服务端原生联网搜索返回的单条来源。</summary>
public sealed record PureWebSearchSource(
    string Url,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Title = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Snippet = null);

/// <summary>模型服务端原生联网搜索观测记录（不进入客户端 ToolCalls，不触发本地工具调度）。</summary>
public sealed record PureWebSearchEvent(
    string Id,
    string Query,
    bool Completed,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PureWebSearchSource>? Sources = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Error = null);

/// <summary>服务端原生搜索结果的统一 Markdown 格式化，供实时卡片与历史回放共用。</summary>
public static class PureWebSearchFormat
{
    public static string FormatArgumentsJson(string? query) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["query"] = query ?? "" });

    public static string FormatOutput(PureWebSearchEvent search)
    {
        if (!string.IsNullOrWhiteSpace(search.Error))
            return $"搜索失败：{search.Error.Trim()}";
        if (search.Sources is not { Count: > 0 } sources)
            return "未返回来源链接。";

        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (string.IsNullOrWhiteSpace(source.Url)) continue;
            if (sb.Length > 0) sb.Append('\n');
            var title = string.IsNullOrWhiteSpace(source.Title) ||
                        string.Equals(source.Title.Trim(), source.Url.Trim(), StringComparison.OrdinalIgnoreCase)
                ? source.Url.Trim()
                : source.Title.Trim();
            sb.Append("- [").Append(EscapeMarkdownLabel(title)).Append("](").Append(source.Url.Trim()).Append(')');
            if (!string.IsNullOrWhiteSpace(source.Snippet))
            {
                var snippet = source.Snippet.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (snippet.Length > 240) snippet = snippet[..240] + "…";
                sb.Append("\n  ").Append(snippet);
            }
        }
        return sb.Length > 0 ? sb.ToString() : "未返回来源链接。";
    }

    private static string EscapeMarkdownLabel(string label) =>
        label.Replace("[", "\\[").Replace("]", "\\]");
}

/// <summary>
/// 图片附件。Base64 数据只在内存与模型请求里存在；落盘时改写成 <see cref="FilePath"/>，
/// 避免几十 MB 的历史每轮重发、会话文件无限膨胀。
/// </summary>
public sealed record PureImageAttachment(string Base64Data, string MimeType, string? FilePath = null)
{
    /// <summary>内容寻址附件标识（如 <c>sha256:...</c>），用于跨轮引用与去重。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AttachmentId { get; init; }
}

/// <summary>模型请求/工具调度共用的一条消息。支持工具调用与结果的精确关联。</summary>
public sealed record PureAgentMessage(
    PureAgentRole Role,
    string Content,
    string? ToolCallId = null,
    IReadOnlyList<PureToolCall>? ToolCalls = null,
    IReadOnlyList<PureImageAttachment>? Images = null,
    PureUsage? Usage = null)
{
    /// <summary>持久消息身份；压缩或重排不把旧分叉点重新绑定到别的消息。</summary>
    public string EntryId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>供应商返回的独立推理内容；工具续轮与历史恢复须原样保留。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningContent { get; init; }

    /// <summary>
    /// 协议私有的回传状态（JSON）：Anthropic 的签名思考块、OpenAI Responses 的加密推理项等。
    /// 只有产生它的协议客户端读取；换协议或内容被改写后自动不再使用。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderState { get; init; }

    /// <summary>本轮模型在服务端执行的原生联网搜索记录（仅用于展示与历史回放，不作为客户端工具调用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PureWebSearchEvent>? WebSearches { get; init; }

    /// <summary>工具调用是否失败（仅 <see cref="PureAgentRole.Tool"/> 使用；旧日志缺省时由前端兼容推断）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ToolIsError { get; init; }

    /// <summary>工具调用是否被中断/取消（仅 <see cref="PureAgentRole.Tool"/> 使用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ToolCancelled { get; init; }

    /// <summary>命令类工具执行进程的真实退出码（仅 <see cref="PureAgentRole.Tool"/> 使用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ToolExitCode { get; init; }
}

/// <summary>一次模型响应的用量（未知字段保持 null，不补零）。</summary>
public sealed record PureUsage(long? InputTokens = null, long? OutputTokens = null, long? TotalTokens = null,
    long? CacheReadTokens = null, long? CacheWriteTokens = null, decimal? Cost = null)
{
    public bool IsEmpty => InputTokens is null && OutputTokens is null && TotalTokens is null
        && CacheReadTokens is null && CacheWriteTokens is null && Cost is null;
}

/// <summary>一次模型响应：要么是文本，要么是一个或多个工具调用。</summary>
public sealed record PureModelResponse(string? Text, IReadOnlyList<PureToolCall> ToolCalls,
    string? FinishReason = null, PureUsage? Usage = null)
{
    /// <summary>与正文分开的推理内容，供工具续轮回传。</summary>
    public string? ReasoningContent { get; init; }

    /// <summary>协议私有的回传状态，写入助手消息的 <see cref="PureAgentMessage.ProviderState"/>。</summary>
    public string? ProviderState { get; init; }

    /// <summary>本轮模型在服务端执行的原生联网搜索记录。</summary>
    public IReadOnlyList<PureWebSearchEvent>? WebSearches { get; init; }

    public static PureModelResponse FromText(string text) => new(text, Array.Empty<PureToolCall>());

    public static PureModelResponse FromToolCalls(IReadOnlyList<PureToolCall> toolCalls) =>
        new(null, toolCalls);
}

/// <summary>模型请求的工具调用。</summary>
public sealed record PureToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>工具调度结果。</summary>
public sealed record PureToolResult(string Id, bool Success, string Content)
{
    public bool Detached { get; init; }
    public bool Cancelled { get; init; }

    /// <summary>命令执行进程的真实退出码；仅当进程正常启动并退出时填写，与工具是否成功执行区分开。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }

    /// <summary>工具返回的多模态图片块（如 <c>read_file</c> 读图片）；落盘时由事件存储自动外置到 <c>.assets/</c>。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PureImageAttachment>? Images { get; init; }
}

/// <summary>
/// 工具在父回合取消时已完成中断善后，并附带结构化中断回执（例如子代理 jobId 与恢复指引）；
/// 本身仍为 <see cref="OperationCanceledException"/>，既保持取消语义向上传播，又让调度器把回执写入父对话历史。
/// </summary>
public sealed class ToolCanceledWithReceiptException(string receipt, CancellationToken token)
    : OperationCanceledException("canceled before completion", token)
{
    public string Receipt { get; } = receipt;
}

/// <summary>工具调度契约。</summary>
public interface IPureToolDispatcher
{
    Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default);

    /// <summary>可选查询指定工具的能力描述符（供只读判定、并发调度与截断上限读取）；未知时返回 null。</summary>
    CapabilityDescriptor? DescribeTool(string name) => null;
}

/// <summary>带策略预检与人工确认封装的工具调度器契约（如安全中心调度器）。</summary>
public interface IGuardedToolDispatcher : IPureToolDispatcher
{
    Task<PureToolResult> ExecuteCheckedAsync(
        PureToolCall call,
        Func<PureToolCall, CancellationToken, Task<bool>>? approvalGate,
        bool ordinaryApproval,
        Func<PureToolResult?> recheckMode,
        CancellationToken cancellationToken);
}

/// <summary>工作区原语工具集与引擎之间的最小状态契约（模式同步、工作区根、结构化计划摘要）。</summary>
public interface IPrimitivesDispatcher : IPureToolDispatcher
{
    string WorkspaceRoot { get; }
    PermissionMode Mode { get; set; }
    string? FormatPlanSnippet();
}

/// <summary>单轮内核运行状态。</summary>
public enum PureAgentTurnStatus
{
    Completed,
    ToolCalls,
    Failed,
}

/// <summary>单轮运行结果（模型响应 + 工具结果 + 最近一次模型用量）。</summary>
public sealed record PureAgentTurnResult(
    PureAgentTurnStatus Status,
    PureModelResponse Response,
    IReadOnlyList<PureToolResult> ToolResults,
    string? Error = null,
    PureUsage? Usage = null,
    /// <summary>是否因轮次预算耗尽而被强制收尾；结论可能不完整。</summary>
    bool Truncated = false);

/// <summary>内核运行状态快照。</summary>
public sealed record PureAgentState(string? ModelId, int MessageCount, bool IsRunning, IReadOnlyList<PureAgentMessage>? History = null);

/// <summary>
/// 纯 C# Agent 内核契约：模型请求、工具调度、状态管理，全程无外部 Node/Python 依赖。
/// </summary>
public interface IPureCSharpAgentEngine
{
    /// <summary>推进一轮：请求模型，执行工具循环，将工具结果回填上下文并再次请求模型，直至终态。</summary>
    Task<PureAgentTurnResult> RunTurnAsync(PureModelRequest request, CancellationToken cancellationToken = default);

    /// <summary>当前内核状态快照（包含当前模型与完整上下文历史）。</summary>
    PureAgentState GetState();

    /// <summary>从持久化历史记录恢复消息上下文。</summary>
    void RestoreHistory(IReadOnlyList<PureAgentMessage> messages);

    /// <summary>清空对话与运行状态。</summary>
    void Reset();
}
