using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Fufucode.App.Abstractions;
using Fufucode.App.Streaming;
using Fufucode.Core.Backend;

namespace Fufucode.Core.Hosting;

/// <summary>
/// FumoHost 线协议：本机 WebSocket 文本消息，一条消息一个 JSON 对象。
/// 客户端发 <see cref="HostRequest"/>；宿主回 <c>t = "res"</c> 的应答或 <c>t = "frame"</c> 的会话帧。
/// 帧序号按会话、按会话装载（<see cref="HostFrame.Epoch"/>）单调递增；序号对不上就整份快照重同步，不做兼容分支。
/// </summary>
public static class HostProtocol
{
    /// <summary>双方必须一致；不一致直接拒绝连接。</summary>
    public const int Version = 2;

    /// <summary>WebSocket 升级路径。</summary>
    public const string Path = "/fumohost/v1";

    public const string ExecutableName = "FumoHost";

    public static class Ops
    {
        public const string Hello = "hello";
        public const string Status = "host.status";
        public const string Shutdown = "host.shutdown";
        public const string List = "sessions.list";
        public const string Create = "session.create";
        public const string Subscribe = "session.subscribe";
        public const string Unsubscribe = "session.unsubscribe";
        public const string Send = "session.send";
        public const string Stop = "session.stop";
        public const string ForkPoints = "session.forkPoints";
        public const string Fork = "session.fork";
        public const string Move = "session.move";
        public const string Approve = "session.approve";
        public const string RespondDialog = "session.respondDialog";
        public const string DequeueLast = "session.dequeueLast";
        public const string ContextNote = "session.contextNote";
        public const string RetryLast = "session.retryLast";
        public const string History = "session.history";
        public const string Models = "session.models";
        public const string ThinkingLevels = "session.thinkingLevels";
        public const string SetModel = "session.setModel";
        public const string SetThinking = "session.setThinking";
        public const string SetMode = "session.setMode";
        public const string Reconnect = "session.reconnect";
        public const string Restart = "session.restart";
        public const string Rename = "session.rename";
        public const string Compact = "session.compact";
        public const string Kernel = "session.kernel";
        public const string Inspect = "session.inspect";
        public const string GenerateTitle = "session.generateTitle";
        public const string StopSubagent = "session.stopSubagent";
        public const string ResumeSubagent = "session.resumeSubagent";
        public const string Runtime = "session.runtime";
        public const string ManageDynamic = "session.dynamic.manage";
        public const string SetProjectTrust = "session.project.trust";
        public const string Focus = "session.focus";
        public const string ExtensionsList = "extensions.list";
        public const string ExtensionsSetEnabled = "extensions.setEnabled";
        public const string ExtensionsReset = "extensions.reset";
        public const string ExtensionsRetry = "extensions.retry";
        public const string ExtensionsRescan = "extensions.rescan";
        public const string ExtensionsSetProject = "extensions.setProject";
        public const string ExtensionsSettings = "extensions.settings";
        public const string ExtensionsWriteSetting = "extensions.writeSetting";
        public const string ExtensionsPanels = "extensions.panels";
        public const string ExtensionsRunPanelAction = "extensions.runPanelAction";
        public const string ExtensionsDiagrams = "extensions.diagrams";
        public const string ExtensionsRenderDiagram = "extensions.renderDiagram";
        public const string Resources = "host.resources";
        public const string WorkspaceAcquire = "host.workspace.acquire";
        public const string WorkspaceRelease = "host.workspace.release";
        public const string BrowserRelayStatus = "host.browserRelay.status";
        public const string BrowserRelayPair = "host.browserRelay.pair";
        public const string BrowserRelayDevices = "host.browserRelay.devices";
        public const string BrowserRelayRevoke = "host.browserRelay.revoke";
        public const string BrowserRelayClaim = "host.browserRelay.claim";
        public const string BrowserRelayRelease = "host.browserRelay.release";
        public const string SchedulesList = "host.schedules.list";
        public const string SchedulesSave = "host.schedules.save";
        public const string SchedulesClaim = "host.schedules.claim";
        public const string SpeechStatus = "host.speech.status";
        public const string SpeechSpeak = "host.speech.speak";
        public const string SpeechPause = "host.speech.pause";
        public const string SpeechResume = "host.speech.resume";
        public const string SpeechStop = "host.speech.stop";
        public const string SpeechConfigure = "host.speech.configure";
        public const string ApprovalsList = "host.approvals.list";
        public const string SetMaxIterations = "session.setMaxIterations";
        public const string ToolResult = "session.toolResult";
        public const string RunSummary = "session.runSummary";
        public const string KernelTimeline = "session.kernelTimeline";
        public const string RestoreCheckpoint = "session.restoreCheckpoint";
    }

    public static class Frames
    {
        /// <summary>载荷是 <see cref="SessionEvent"/>。</summary>
        public const string Event = "event";
        /// <summary>载荷是 <see cref="HostSessionState"/>，任一状态项变化后整份发出。</summary>
        public const string State = "state";
        /// <summary>载荷是 <see cref="HostSent"/>：哪个客户端发了什么。</summary>
        public const string Sent = "sent";
        /// <summary>载荷是 <see cref="HostApproval"/>。</summary>
        public const string Approval = "approval";
        /// <summary>载荷是 <see cref="HostApprovalClosed"/>。</summary>
        public const string ApprovalClosed = "approvalClosed";
        /// <summary>载荷是 <see cref="HostDialog"/>。</summary>
        public const string Dialog = "dialog";
        /// <summary>载荷是 <see cref="HostDialogClosed"/>。</summary>
        public const string DialogClosed = "dialogClosed";
        /// <summary>载荷是 <see cref="HostNotice"/>：不改变会话状态的一次性提示。</summary>
        public const string Notice = "notice";
        /// <summary>载荷是 <see cref="HostToolCallRequest"/>：由客户端承载的受管会话工具反向调用。</summary>
        public const string ToolCall = "toolCall";
        /// <summary>载荷是 <see cref="HostCheckpointNotice"/>：每轮检查点回执。</summary>
        public const string Checkpoint = "checkpoint";
        /// <summary>宿主卸载了会话；订阅随之结束。</summary>
        public const string Closed = "closed";
    }

    public static JsonSerializerOptions Json { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(SessionEvent))
                info.PolymorphismOptions = Polymorphism(typeof(SessionEvent).GetNestedTypes(BindingFlags.Public)
                    .Where(t => t.IsSubclassOf(typeof(SessionEvent))));
            else if (info.Type == typeof(MessageBlock))
                info.PolymorphismOptions = Polymorphism(typeof(MessageBlock).Assembly.GetTypes()
                    .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(MessageBlock))));
        });
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            IgnoreReadOnlyProperties = true,
            AllowOutOfOrderMetadataProperties = true,
            TypeInfoResolver = resolver,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }

    private static JsonPolymorphismOptions Polymorphism(IEnumerable<Type> derived)
    {
        var options = new JsonPolymorphismOptions
        {
            TypeDiscriminatorPropertyName = "$kind",
            UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
        };
        foreach (var type in derived.OrderBy(t => t.Name, StringComparer.Ordinal))
            options.DerivedTypes.Add(new JsonDerivedType(type, type.Name));
        return options;
    }

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    public static T Read<T>(JsonElement element) =>
        element.Deserialize<T>(Json) ?? throw new InvalidDataException($"缺少 {typeof(T).Name}。");
}

/// <summary>客户端请求。<see cref="Id"/> 由客户端分配，应答原样带回。</summary>
public sealed record HostRequest(long Id, string Op, JsonElement Args);

/// <summary>宿主发往客户端的一条消息：应答（<c>res</c>）或会话帧（<c>frame</c>）。</summary>
public sealed record HostMessage(string T)
{
    public long? Id { get; init; }
    public bool? Ok { get; init; }
    public JsonElement? Result { get; init; }
    public string? Error { get; init; }
    public HostFrame? Frame { get; init; }

    public const string Response = "res";
    public const string FrameKind = "frame";
}

/// <summary>会话帧。同一会话装载内 <see cref="Seq"/> 从 1 起单调递增、无空洞。</summary>
public sealed record HostFrame(string Session, string Epoch, long Seq, string Type, JsonElement Payload);

public sealed record HostHello(int Protocol, string Client);

public sealed record HostWelcome(int Protocol, string HostEpoch, int Pid, string DataRoot, bool IsElevated = false);

public sealed record HostSessionInfo(string Id, string ProjectId, string ProjectPath, string? Name, string Backend,
    string? ParentSessionId = null);

public sealed record HostSent(string Client, string Text, HostDelivery Delivery, int Images);

/// <summary>
/// 订阅时的整份状态，与 <see cref="Seq"/> 严格一致：时间线含正在流式输出的消息，<see cref="History"/> 是同一时刻的持久历史。
/// <see cref="Seq"/> 之后的帧接着这份快照。
/// </summary>
public sealed record HostSnapshot(
    HostSessionInfo Session,
    string Epoch,
    long Seq,
    HostSessionState State,
    IReadOnlyList<TimelineEntry> Timeline,
    HostHistory History,
    IReadOnlyList<HostApproval> Approvals,
    IReadOnlyList<HostDialog> Dialogs);

/// <summary>
/// 订阅结果，应答先于任何帧到达。<see cref="Snapshot"/> 为 null：紧随应答补发
/// <see cref="Replayed"/> 帧（序号 Since + 1 … <see cref="Seq"/>），之后是实时帧；
/// 否则客户端丢弃本地状态以快照为准，之后的帧从 <see cref="Seq"/> + 1 起。
/// </summary>
public sealed record HostSubscribeResult(string Epoch, long Seq, HostSnapshot? Snapshot, int Replayed);

public sealed record HostLiveSession(string Id, SessionActivity Activity, int Subscribers, bool Busy);

public sealed record HostStatus(string Epoch, int Pid, DateTimeOffset StartedAtUtc, IReadOnlyList<HostLiveSession> Sessions,
    bool IsElevated = false);

/// <summary>
/// <see cref="ExecutionMode"/> / <see cref="Model"/> / <see cref="ThinkingLevel"/> 为 null 时用会话默认；
/// <see cref="Environment"/> 是工具进程在该会话里使用的环境变量（§8 第 6 条），null 沿用宿主环境；
/// <see cref="CheckpointsMode"/> 是客户端启动参数给的工作区检查点模式（auto / on / off），null 按项目与全局设置。
/// </summary>
public sealed record HostCreateArgs(string ProjectPath, string? Name = null, string? Backend = null, bool Trust = false,
    string? ExecutionMode = null, string? Model = null, string? ThinkingLevel = null,
    IReadOnlyDictionary<string, string>? Environment = null, string? CheckpointsMode = null,
    int? MaxIterations = null, HostExecutionSpec? Execution = null);

/// <summary>
/// <see cref="Environment"/> 与 <see cref="CheckpointsMode"/> 只在这次订阅让宿主装载会话时生效
/// （§8 第 6 条：打开该会话的客户端的设定，会话卸载前固定）。
/// </summary>
public sealed record HostSubscribeArgs(string SessionId, string? Epoch = null, long Since = 0,
    IReadOnlyDictionary<string, string>? Environment = null, string? CheckpointsMode = null);

public sealed record HostSessionArgs(string SessionId);

/// <summary><see cref="ImageHashes"/> 与 <see cref="Images"/> 一一对应：结构化输入里图片的内容哈希，作附件标识保留。</summary>
public sealed record HostSendArgs(string SessionId, string Text, HostDelivery Delivery = HostDelivery.Immediate,
    IReadOnlyList<ChatImage>? Images = null, IReadOnlyList<string?>? ImageHashes = null);

/// <summary><see cref="Decision"/>：approve / approve-session / deny。</summary>
public sealed record HostApproveArgs(string SessionId, string ApprovalId, string Decision);

public sealed record HostShutdownArgs(bool Force = false);

public sealed record HostTextArgs(string SessionId, string Text);

public sealed record HostTextResult(string Text);

/// <summary><see cref="Kind"/>：background（后台命令提示）/ error / info。</summary>
public sealed record HostNotice(string Kind, string Text);

/// <summary><see cref="UserSet"/> 为 true 表示用户亲自命名，自动标题不再覆盖；<see cref="ClearUserSet"/> 为 true 表示用户显式交回 AI 命名并解除手动锁定。</summary>
public sealed record HostRenameArgs(string SessionId, string Name, bool UserSet, bool ClearUserSet = false);

/// <summary><see cref="Command"/>：reload / rollback。</summary>
public sealed record HostKernelArgs(string SessionId, string Command);

public sealed record HostRestoreCheckpointArgs(string SessionId, string CheckpointId);
public sealed record HostManageDynamicArgs(string SessionId, DynamicCapabilityKind Kind, DynamicCapabilityAction Action,
    string Name, string Scope);
public sealed record HostSetProjectTrustArgs(string SessionId, ProjectTrustDecision Decision);

/// <summary><see cref="Kind"/> 与 <see cref="PiExtensionUiResponse"/> 一一对应。</summary>
public sealed record HostDialogArgs(string SessionId, string DialogId, PiExtensionUiResponseKind Kind, string? Value = null,
    bool? Confirmed = null)
{
    public PiExtensionUiResponse ToResponse() => Kind switch
    {
        PiExtensionUiResponseKind.Value => PiExtensionUiResponse.WithValue(Value ?? ""),
        PiExtensionUiResponseKind.Confirmation => PiExtensionUiResponse.Confirm(Confirmed == true),
        _ => PiExtensionUiResponse.Cancel(),
    };
}

/// <summary><see cref="ThinkingLevel"/> 为 null 时只换模型。</summary>
public sealed record HostSetModelArgs(string SessionId, string Model, string? ThinkingLevel = null);

public sealed record HostApprovalsListArgs(string? SessionId = null);

public sealed record HostMaxIterationsArgs(string SessionId, int? MaxIterations);

public sealed record HostMoveArgs(string SessionId, string? TargetProjectId, string? TargetPath, bool CreateDirectory);

public sealed record HostReconnectArgs(string SessionId, CompatibleEndpoint Endpoint);

public sealed record HostCompactArgs(string SessionId, bool Aggressive);

public sealed record HostTitleArgs(string SessionId, string UserPrompt, string AssistantReply, string? PreferredModel = null);

public sealed record HostSubagentArgs(string SessionId, string JobId, string? Prompt = null);

/// <summary><see cref="EntryId"/> 取自 <see cref="HostProtocol.Ops.ForkPoints"/> 的结果。</summary>
public sealed record HostForkArgs(string SessionId, string EntryId);

public sealed record HostForkResult(HostSessionInfo Session, string ParentSessionId, string ForkEntryId);

public sealed record HostListArgs(string? ProjectPath = null);
