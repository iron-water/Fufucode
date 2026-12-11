using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Hosting;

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
    long? ContextWindow,
    UsageTotals? Usage)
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

/// <summary>
/// 会话的运行时事实（能力目录与诊断用），按需拉取，不进状态帧。
/// <see cref="DeclaredTools"/> 为 null 表示该后端不报告本轮声明的工具。
/// </summary>
public sealed record HostRuntimeFacts(
    IReadOnlyList<string>? DeclaredTools,
    IReadOnlyList<HostExtensionTool> ExtensionTools,
    IReadOnlyList<HostSkill> Skills,
    HostMcp? Mcp,
    bool SubagentsActive,
    IReadOnlyList<NativeSubagentDescriptor> Subagents,
    IReadOnlyList<HostExtension> Extensions,
    IReadOnlyList<ExtensionScanError> ScanErrors,
    ProjectTrustStatus Trust,
    string LastResult,
    string? DiagnosticFilePath,
    IReadOnlyList<DynamicCapabilityEntry>? DynamicCapabilities = null);

public sealed record HostExtensionTool(string ExtensionId, string Name, string Description);

public sealed record HostSkill(string Name, string Description, bool DisableModelInvocation);

/// <summary>MCP 服务器只带可显示的目标（命令名与参数个数，或去掉查询串的 URL），不带凭据与环境变量。</summary>
public sealed record HostMcp(bool TrustProjectConfig, IReadOnlyList<HostMcpServer> Servers, IReadOnlyList<string> ConfigErrors);

public sealed record HostMcpServer(string Name, string Transport, string Target, string? AuthType, bool Enabled, bool Connected,
    int InFlight);

/// <summary>宿主扩展运行时里的一个扩展；<see cref="Offered"/> 为 false 表示只有桌面端视图部件。</summary>
public sealed record HostExtension(
    string Id,
    string Name,
    string Version,
    string Category,
    string Description,
    string Author,
    bool EnabledByDefault,
    IReadOnlyList<string> Requires,
    IReadOnlyList<string> Permissions,
    string Directory,
    bool Enabled,
    bool ExplicitChoice,
    bool Offered,
    ExtensionPhase Phase,
    string? Error,
    int ToolCount)
{
    public static IReadOnlyList<HostExtension> From(ExtensionRuntime runtime)
    {
        var tools = runtime.Tools.ByExtension
            .GroupBy(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return runtime.List().Select(status =>
        {
            var manifest = status.Manifest;
            return new HostExtension(status.Id, manifest.Name, manifest.Version, manifest.Category, manifest.Description,
                manifest.Author, manifest.EnabledByDefault, manifest.Requires, manifest.Permissions, status.Package.Directory,
                status.Enabled, status.ExplicitChoice, status.Offered, status.Phase, status.Error,
                tools.GetValueOrDefault(status.Id));
        }).ToArray();
    }
}

public static class HostMcpTargets
{
    /// <summary>stdio 只显示命令文件名与参数个数；HTTP 只显示协议、主机、端口与路径。</summary>
    public static string Describe(McpServerConfig server)
    {
        if (server.Transport == "stdio")
        {
            var command = string.IsNullOrWhiteSpace(server.Command) ? "未提供命令" : Path.GetFileName(server.Command);
            var count = server.Args?.Count ?? 0;
            return command + (count == 0 ? "" : $" · 参数 {count} 项");
        }
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri))
            return string.IsNullOrWhiteSpace(server.Url) ? "未提供 URL" : "URL 无法显示";
        var path = string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/" ? "" : uri.AbsolutePath;
        return uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port) + path;
    }
}

// ── H5：宿主扩展管理与声明式数据契约 ────────────────────────────────────

public sealed record HostExtensionsSnapshot(
    IReadOnlyList<HostExtension> Extensions,
    IReadOnlyList<ExtensionScanError> ScanErrors,
    string? ActiveProject);

public sealed record HostExtensionIdArgs(string Id);
public sealed record HostExtensionEnableArgs(string Id, bool Enabled);
public sealed record HostProjectArgs(string? ProjectPath);

public sealed record HostExtensionSettingField(
    string Key,
    string Label,
    ExtensionSettingKind Kind,
    string Value,
    IReadOnlyList<string>? Choices = null,
    double? Min = null,
    double? Max = null,
    double? Step = null);

public sealed record HostExtensionSettingsSection(
    string Namespace,
    string Title,
    IReadOnlyList<HostExtensionSettingField> Fields);

public sealed record HostExtensionSettingWriteArgs(string Id, string Namespace, string Key, string Value);

public sealed record HostExtensionPanelAction(string Id, string Label);

public sealed record HostExtensionPanelSnapshot(
    string PanelId,
    string Title,
    IReadOnlyList<ExtensionPanelMetric> Metrics,
    IReadOnlyList<string> Rows,
    IReadOnlyList<HostExtensionPanelAction> Actions);

public sealed record HostExtensionPanelActionArgs(string Id, string PanelId, string ActionId);

public sealed record HostDiagramRendererInfo(string ExtensionId, IReadOnlyList<string> Fences, IReadOnlyList<string> FileSuffixes);

public sealed record HostDiagramRenderArgs(
    string Format,
    string? SourceText = null,
    string? SourceBase64 = null,
    string? FilePath = null,
    bool IsDark = false,
    int MaxWidthPx = 1280,
    int MaxHeightPx = 960);

public sealed record HostDiagramRenderResult(
    bool Supported,
    bool Ok,
    string? ExtensionId,
    string MediaType,
    string? DataBase64,
    string? Error);

// ── H6：宿主全局资源池契约 ──────────────────────────────────────────────

public sealed record HostResourceSnapshot(
    int? MaxConcurrentTurns,
    int ActiveTurns,
    int WaitingTurns,
    int PeakConcurrentTurns,
    IReadOnlyList<CapacityPoolSnapshot> CapacityPools,
    int ActiveWorkspaces,
    int PooledWorkspaces,
    long WorkspaceCreates,
    long WorkspaceReuses,
    long TotalInputTokens,
    long TotalOutputTokens,
    long TotalCacheReadTokens,
    long TotalCacheWriteTokens,
    long? TokenBudget);

public sealed record HostWorkspaceAcquireArgs(string Repository, string From = "HEAD", string? TaskId = null, bool Trusted = true);

public sealed record HostWorkspaceLease(string LeaseId, string ViewRoot, string Commit, bool Reused);

public sealed record HostWorkspaceReleaseArgs(string LeaseId, bool Reusable = true);

// ── H7：宿主统一浏览器网关契约 ──────────────────────────────────────────

public sealed record HostBrowserRelayStatus(
    bool Running,
    int Port,
    string BindAddress,
    bool Connected,
    bool HandshakeComplete,
    bool WebSocketConnected,
    string? LastError,
    string? FocusedSessionId,
    IReadOnlyList<BrowserRelayClientInfo> Browsers);

public sealed record HostBrowserRelayPairResult(string Code, DateTimeOffset ExpiresUtc, int Port);

public sealed record HostBrowserRelayDeviceIdArgs(string DeviceId);

public sealed record HostBrowserRelayRevokeResult(bool Ok, string DeviceId);

public sealed record HostBrowserRelayClaimArgs(string AgentId, string? BrowserId = null);

public sealed record HostBrowserRelayClaimResult(bool Ok, string? BrowserId, string? Error = null);

public sealed record HostBrowserRelayReleaseArgs(string AgentId);

public sealed record HostBrowserRelayReleaseResult(bool Released);

// ── 无头扩展宿主服务代理契约（定时任务 / 语音朗读） ────────────────────────

public sealed record HostSchedulesSnapshot(
    bool Available,
    IReadOnlyList<ScheduledTaskItem> Tasks,
    string? LoadError = null);

public sealed record HostSchedulesSaveArgs(IReadOnlyList<ScheduledTaskItem> Tasks);

public sealed record HostScheduleClaimArgs(string Id, string State);

public sealed record HostScheduleClaimResult(bool Claimed);

public sealed record HostSpeechStatus(
    bool Available,
    bool IsSpeaking,
    bool IsPaused,
    int Rate,
    int Volume,
    string Status);

public sealed record HostSpeechSpeakArgs(string Text, int? Rate = null, int? Volume = null);

public sealed record HostSpeechConfigureArgs(int? Rate = null, int? Volume = null);

// ── 跨进程待批项查询（CLI fufucode approve 等） ───────────────────────────

public sealed record HostPendingApprovalEntry(string SessionId, string ProjectPath, string? SessionName, HostApproval Approval);

public sealed record HostPendingDialogEntry(string SessionId, string ProjectPath, string? SessionName, HostDialog Dialog);

public sealed record HostPendingApprovalsSnapshot(
    IReadOnlyList<HostPendingApprovalEntry> Approvals,
    IReadOnlyList<HostPendingDialogEntry> Dialogs);

// ── 受管自动化会话（AutoDev Graph / 独立盲审）执行规格与反向工具调用契约 ──

public sealed record HostToolSpec(
    string Name,
    string Description,
    string ParametersJsonSchema,
    ToolEffect Effects = ToolEffect.Session,
    bool TracksOwnCheckpoints = true);

public sealed record HostWorkspaceSpec(
    string WorkingDirectory,
    string? TaskId = null,
    string? BaseCommit = null,
    string? Provider = null,
    bool ManagedWorkspace = true,
    bool CheckpointPerRound = true,
    string? RestoreCheckpointId = null);

public sealed record HostExecutionSpec(
    string? Identity = null,
    HostWorkspaceSpec? Workspace = null,
    ToolEffect? AllowedEffects = null,
    ModelGrant? GrantCeiling = null,
    int? BudgetMinutes = null,
    bool BlockAllTools = false,
    IReadOnlyList<string>? AllowedToolNames = null,
    bool PlanSafeOnly = false,
    IReadOnlyList<HostToolSpec>? DelegatedTools = null);

public sealed record HostToolCallRequest(string CallId, string ToolName, string ArgumentsJson);

public sealed record HostToolCallResultArgs(string SessionId, string CallId, bool Success, string Output);

public sealed record HostCheckpointNotice(string WorkingDirectory, string CheckpointId);

/// <summary>一代：从 <see cref="Sequence"/> 号事件起生效；<see cref="Reason"/> 为换代原因（首代为 start）。</summary>
public sealed record HostGenerationInfo(long Generation, long Sequence, string Reason, string? Model);

/// <summary>
/// 工作区检查点：<see cref="Kind"/> 为 baseline / before / checkpoint / round-checkpoint / restore-point / restored / replayed；
/// 工具写入前后的点带 <see cref="ToolName"/>。
/// </summary>
public sealed record HostCheckpointInfo(string Id, long Sequence, long Generation, string Kind, string? ToolName);

public sealed record HostKernelTimeline(
    long CurrentGeneration,
    IReadOnlyList<HostGenerationInfo> Generations,
    IReadOnlyList<HostCheckpointInfo> Checkpoints,
    bool CheckpointsAvailable,
    string? UnavailableReason);

/// <summary><see cref="UndoCheckpointId"/> 是还原前现场的检查点，再还原到它即可撤销这次还原。</summary>
public sealed record HostCheckpointRestore(string UndoCheckpointId, string Notice);

public sealed record HostRunSummary(
    string? LastAssistantText,
    bool NoSideEffectsDispatched,
    string? Model,
    long InputTokens,
    long OutputTokens);
