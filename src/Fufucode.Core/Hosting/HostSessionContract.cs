using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core.Backend;

namespace Fufucode.Core.Hosting;

public sealed record HostQueueItem(string Text, bool Steering);

public sealed record HostBackgroundCommand(string Id, string Command, DateTimeOffset StartedAt);

/// <summary>
/// 会话的全部可同步读取的状态。任何一项变化后宿主整份推送（<see cref="HostProtocol.Frames.State"/>），
/// 客户端只读本地镜像，属性读取不跨进程。
/// </summary>
public sealed record HostSessionState(
    SessionConnection Connection,
    SessionActivity Activity,
    SessionOutcome? LastOutcome,
    bool Busy,
    bool CanSend,
    bool CanStop,
    string? Model,
    string? ThinkingLevel,
    string? ExecutionMode,
    string? Title,
    IReadOnlyList<HostQueueItem> Queue,
    IReadOnlyList<string> RecoverableQueue,
    string? PlanSnippet,
    IReadOnlyList<HostBackgroundCommand> BackgroundCommands,
    IReadOnlyList<NativeSubagentJobSnapshot> Subagents,
    bool PreviousRunInterrupted,
    bool CanSendImages,
    long? ContextWindow)
{
    public int QueuedCount => Queue.Count;
}

/// <summary>
/// 待批项。<see cref="Target"/> 是发起该回合的客户端；它不在线时为 null，表示任一打开该会话的客户端都可以答。
/// 客户端只显示发给自己或 <see cref="Target"/> 为 null 的待批项；宿主接受任何客户端的第一个答复。
/// </summary>
public sealed record HostApproval(string ApprovalId, string ToolCallId, string ToolName, string ArgsJson, string? Summary,
    bool AllowSession, string? Target);

public sealed record HostApprovalClosed(string ApprovalId, bool Approved, bool Accepted, string Source, string? Message);

/// <summary>模型或扩展发起的交互（ask_user / select / input / editor）。路由规则与 <see cref="HostApproval"/> 相同。</summary>
public sealed record HostDialog(string DialogId, string Method, JsonElement Payload, DateTimeOffset ReceivedAt, TimeSpan Timeout,
    string? Target);

public sealed record HostDialogClosed(string DialogId);

/// <summary>历史：Pi 形态条目（原样的 <c>QueryEntries</c> 数据）、原生消息与会话文件路径（图片资产相对它存放）。</summary>
public sealed record HostHistory(JsonElement Entries, IReadOnlyList<PureAgentMessage> Native, string? FilePath);

public sealed record HostModel(string Id, string Name, IReadOnlyList<string> Reasoning, long? ContextLength,
    string? DefaultReasoning);

public sealed record HostDequeued(string Text, bool WasSteering, IReadOnlyList<ChatImage>? Images);

public sealed record HostInspection(
    string? ThinkingLevel,
    int Attachments,
    long? ContextWindow,
    string? ContextWindowSource,
    string? ContextWindowUnknownReason,
    ContextSnapshot? Round);

public sealed record HostMoved(HostSessionInfo Session, string TargetProjectPath, string TargetProjectName,
    string? TargetSectionName, bool CreatedProject, int RelocatedAssets);

/// <summary>发送方式：立即（要求空闲）、插话、后续（两者要求有回合在跑）。</summary>
public enum HostDelivery
{
    Immediate,
    Steer,
    FollowUp,
}
