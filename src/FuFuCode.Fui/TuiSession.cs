using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal sealed record TuiImage(string Label, string MimeType, byte[]? Bytes = null, Func<byte[]?>? LoadBytes = null,
    int MaxRows = 16);

internal sealed record TuiLine(string Kind, string Text, ToolCallSnapshot? Tool = null,
    IReadOnlyList<TuiImage>? Images = null);

internal sealed record FuiBackgroundCommand(string Id, string Command, DateTimeOffset StartedAt);

internal sealed record FuiShellDock(string Command, DateTimeOffset StartedAt, IReadOnlyList<string> OutputLines,
    bool IncludeInContext);

internal readonly record struct FuiTranscriptSelection(int AnchorRow, int AnchorCol, int HeadRow, int HeadCol);

internal sealed record FuiTabInfo(
    int Number,
    string SessionId,
    string Label,
    bool Active,
    bool Busy,
    bool HasApproval,
    int UnseenCount);

internal sealed record TuiView(string Project, string Session, string Model, string Status,
    IReadOnlyList<TuiLine> Lines, string Draft, int Cursor, int Scroll, string? Approval, bool Busy = false,
    FuiOverlay? Overlay = null, bool ExpandTools = false, bool ShowThinking = true,
    IReadOnlyList<FileAttachment>? Attachments = null, bool CompactCards = true, bool MouseWheel = true,
    string Theme = "auto", bool Hyperlinks = false, IReadOnlyList<string>? StatusSegments = null,
    string CommandKey = "Ctrl+P", Func<string, ResolvedImage?>? ResolveImage = null,
    int SelectionStart = -1, int SelectionEnd = -1, string? EditorMode = null,
    string ComposerShape = "box", bool ShowWelcome = true, string? ThinkingLevel = null,
    string? ExecutionMode = null, long? ContextWindow = null, long? ContextTokens = null,
    long? BusySinceTimestamp = null, TimeSpan? LastTurnDuration = null, bool DetailedTools = false,
    string EnterScheme = FuiEnterProfiles.IdleNewlineId, int UnseenLines = 0,
    FuiSidePanelView? SidePanel = null, string? SessionTitle = null,
    long ImageGeneration = 0, IReadOnlyDictionary<int, string>? ToolOverrides = null,
    FuiSidePanelView? RightPanel = null, FuiTranscriptSelection? TranscriptSelection = null,
    string? LiveThinkingLine = null, string? LiveWorkingLabel = null,
    FuiPlanSnapshot? PlanDock = null, string PlanDockMode = "compact",
    FuiShellDock? ShellDock = null, IReadOnlyList<FuiBackgroundCommand>? BackgroundCommands = null,
    IReadOnlyList<FuiQueueEntry>? QueuedEntries = null, int DraggingDivider = 0,
    int MaxDraftRows = 6, string? InlineEditHint = null, bool ApprovalAllowsSession = false, FuiDialogView? Dialog = null,
    MarkdownRenderOptions? MarkdownOptions = null, FormulaRenderOptions? MathOptions = null,
    IReadOnlyDictionary<string, ComposerAtom>? ComposerAtoms = null,
    string BorderColor = "windows",
    string GraphicsMode = "auto",
    IReadOnlyList<FuiTabInfo>? Tabs = null,
    bool ComposerMarkdownPreview = false,
    int ComposerPreviewScroll = 0,
    string MarkdownPreviewKey = "Alt+M",
    double? LiveTokensPerSecond = null,
    double? LastTurnTokensPerSecond = null,
    bool ClientIsElevated = false,
    bool? HostIsElevated = null);

internal abstract record TuiEvent
{
    public sealed record Message(string Id, string Kind, string Text, bool Append = false,
        ToolCallSnapshot? Tool = null, IReadOnlyList<TuiImage>? Images = null) : TuiEvent;
    public sealed record Status(string Text, bool Busy) : TuiEvent;
    // AllowSession: an outside command start directory that may be granted for the rest of the session.
    public sealed record Approval(string Id, string Text, bool AllowSession = false) : TuiEvent;
    public sealed record ApprovalClosed(string Id) : TuiEvent;
    public sealed record DialogRequest(string Id, string Method, string Title, string? Body = null,
        IReadOnlyList<string>? Options = null, string? Placeholder = null, string? Prefill = null,
        string? PayloadJson = null) : TuiEvent;
    public sealed record DialogClosed(string Id) : TuiEvent;
    public sealed record AgentsChanged(FuiAgentActivitySnapshot Snapshot) : TuiEvent;
    public sealed record TurnFinished(FuiTurnOutcome Outcome, string? Summary) : TuiEvent;
    public sealed record QueueUpdated(IReadOnlyList<FuiQueueEntry> Entries) : TuiEvent;
    public sealed record BackgroundCommandsUpdated(IReadOnlyList<FuiBackgroundCommand> Commands, string? Notice) : TuiEvent;
    public sealed record TitleChanged(string? Title) : TuiEvent;
    public sealed record HistorySynced(IReadOnlyList<TuiLine> Lines, IReadOnlyList<string?> Sources, string? Title) : TuiEvent;
}

internal interface IFuiDialogSession
{
    Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct);
}

internal enum FuiTurnOutcome
{
    Completed,
    Failed,
    Interrupted,
    Other
}

// The terminal consumes session events, not rendered CLI output or desktop view models.
internal interface ITuiSession : IAsyncDisposable
{
    string Project { get; }
    string Id { get; }
    string? Model { get; }
    IReadOnlyList<TuiLine> History { get; }
    IReadOnlyList<string?> HistorySources => [];
    ChannelReader<TuiEvent> Events { get; }
    Task SendAsync(string text, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task RespondAsync(string id, bool allow, CancellationToken ct);
    // Only sessions that announce Approval.AllowSession can grant a start directory for the session.
    Task RespondForSessionAsync(string id, CancellationToken ct) =>
        Task.FromException(new NotSupportedException("此会话不支持本会话授权。"));
}

// Busy prompt delivery is optional because test and recovery hosts may only expose ordinary sends.
// A controller must surface the missing capability instead of silently discarding Enter.
internal interface IFuiBusyPromptSession
{
    Task SteerAsync(string text, CancellationToken ct);
    Task QueueAsync(string text, CancellationToken ct);
}

internal sealed record FuiDequeuedPrompt(string Text, bool WasSteering, IReadOnlyList<ChatImage>? Images = null);

internal interface IFuiBusyAttachmentSession
{
    Task SteerWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct);
    Task QueueWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct);
}

/// <summary>标记支持接收完整 <see cref="ChatPromptPayload"/> 结构化输入块的会话（不干扰仅实现旧接口的测试替身）。</summary>
internal interface IFuiStructuredPromptSession : IChatAttachments;

internal interface IFuiQueueControlSession
{
    Task<FuiDequeuedPrompt?> DequeueLastAsync(CancellationToken ct);
}

internal interface IFuiContextNoteSession
{
    void AddContextNote(string note);
}

internal sealed record FuiUsageInfo(long? Input, long? Output, long? Total, long? CacheRead, long? CacheWrite);
internal sealed record FuiQueueEntry(string Text, bool Steering);

internal sealed record FuiSessionInfo(
    string Project,
    string Id,
    string? Model,
    string? ThinkingLevel,
    int Messages,
    int Tools,
    int Errors,
    int Attachments,
    int QueueCount,
    FuiUsageInfo? Usage,
    bool HistoryPartial = false,
    int Thinking = 0,
    long? ContextWindow = null,
    string? ContextWindowSource = null,
    string? ContextWindowUnknownReason = null,
    string? ExecutionMode = null,
    IReadOnlyList<FuiQueueEntry>? QueueEntries = null,
    IReadOnlyList<string>? RecoverableQueue = null,
    FuFuCode.Core.Backend.ContextSnapshot? Round = null);

// Optional facts are implemented only where the session can prove them. Commands must fail
// explicitly rather than infer a retry target or synthesize usage in the controller.
internal interface IFuiSessionInspector
{
    Task<FuiSessionInfo> InspectAsync(CancellationToken ct);
    Task<string> RetryLastUserAsync(CancellationToken ct);
}

// One live read produces the capability catalogue and the extension/MCP projections that
// consume it. Callers must not append a second hardcoded tool list.
internal interface IFuiRuntimeCatalogSource
{
    Task<FuiRuntimeCatalog> ReadRuntimeCatalogAsync(CancellationToken ct);
}

internal interface IFuiRuntimeCatalogManagement : IFuiRuntimeCatalogSource
{
    Task<string> ManageDynamicAsync(DynamicCapabilityEntry entry, DynamicCapabilityAction action, CancellationToken ct);
    Task<ProjectTrustStatus> SetProjectTrustAsync(ProjectTrustDecision decision, CancellationToken ct);
}

internal interface IFuiStatusProvider
{
    string RuntimeLabel => "FUMO";
    int QueuedCount => 0;
    string? UsageSummary => null;
    string? ThinkingLevel => null;
    string? ExecutionMode => null;
    long? ContextWindow => null;
    long? ContextTokens => null;
    FuiUsageInfo? LiveUsage => null;
    string? SessionTitle => null;
    bool? HostIsElevated => null;
    int? HostPid => null;
    string? HostEpoch => null;
}

internal sealed record FuiHostElevationSnapshot(
    bool ClientElevated,
    bool HostElevated,
    int HostPid,
    string HostEpoch,
    int LiveSessions,
    int ActiveTurns,
    int WaitingTurns);

internal interface IFuiHostControlSession
{
    Task<FuiHostElevationSnapshot> ReadHostElevationAsync(CancellationToken ct);
    Task<FuFuCode.Core.Hosting.HostWelcome> RestartHostAsync(bool force, CancellationToken ct);
}

internal interface IFuiProviderSession
{
    Task<ITuiSession> ReconnectWithEndpointAsync(CompatibleEndpoint endpoint, CancellationToken ct);
}

internal interface IFuiSessionTitleSession
{
    string? SessionTitle { get; }
    Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply, string? preferredModel, CancellationToken ct);
    Task RenameSessionAsync(string title, CancellationToken ct);
    Task RenameSessionByAiAsync(string title, bool unlockUserSet, CancellationToken ct) =>
        RenameSessionAsync(title, ct);
}

internal interface IFuiSessionSyncSession
{
    string? LoadPersistedDraft();
    void SavePersistedDraft(string text);
    bool CanAutoTitle();
    bool IsNameUserSet => false;
    void MarkAutoTitleAttempted();
}

internal interface IFuiTabSession
{
    Task<ITuiSession> CloneTabAsync(string tabId, CancellationToken ct);
    Task<ITuiSession> OpenTabAsync(string tabId, string? sessionId, CancellationToken ct);
    void NotifyFocused() { }
}

/// <summary>提供子代理线程真实控制事实源（列表查询、单作业取消、单作业后台恢复续跑）的会话。</summary>
internal interface IFuiSubagentControlSession
{
    IReadOnlyList<FuFuCode.Core.Backend.NativeSubagentJobSnapshot> ListSubagentJobs();
    Task<FuFuCode.Core.Backend.NativeSubagentControlResult> StopSubagentAsync(string jobId, CancellationToken ct);
    Task<FuFuCode.Core.Backend.NativeSubagentControlResult> ResumeSubagentAsync(string jobId, string? prompt, CancellationToken ct);
}
