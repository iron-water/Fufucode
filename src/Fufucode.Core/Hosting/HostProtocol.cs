using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Fufucode.App.Abstractions;
using Fufucode.App.Streaming;

namespace Fufucode.Core.Hosting;

/// <summary>
/// FumoHost 线协议：本机 WebSocket 文本消息，一条消息一个 JSON 对象。
/// 客户端发 <see cref="HostRequest"/>；宿主回 <c>t = "res"</c> 的应答或 <c>t = "frame"</c> 的会话帧。
/// 帧序号按会话、按会话装载（<see cref="HostFrame.Epoch"/>）单调递增；序号对不上就整份快照重同步，不做兼容分支。
/// </summary>
public static class HostProtocol
{
    /// <summary>双方必须一致；不一致直接拒绝连接。</summary>
    public const int Version = 1;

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
        public const string Approve = "session.approve";
    }

    public static class Frames
    {
        /// <summary>载荷是 <see cref="SessionEvent"/>。</summary>
        public const string Event = "event";
        /// <summary>载荷是 <see cref="HostSessionStatus"/>，在状态边界事件之后发出。</summary>
        public const string Status = "status";
        /// <summary>载荷是 <see cref="HostSent"/>：哪个客户端发了什么。</summary>
        public const string Sent = "sent";
        /// <summary>载荷是 <see cref="HostApproval"/>。</summary>
        public const string Approval = "approval";
        /// <summary>载荷是 <see cref="HostApprovalClosed"/>。</summary>
        public const string ApprovalClosed = "approvalClosed";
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

public sealed record HostWelcome(int Protocol, string HostEpoch, int Pid, string DataRoot);

public sealed record HostSessionStatus(
    SessionConnection Connection,
    SessionActivity Activity,
    SessionOutcome? LastOutcome,
    string? Model,
    bool CanSend,
    bool CanStop,
    int QueuedCount);

public sealed record HostSessionInfo(string Id, string ProjectId, string ProjectPath, string? Name, string Backend);

public sealed record HostApproval(string ApprovalId, string ToolCallId, string ToolName, string ArgsJson, string? Summary,
    bool AllowSession);

public sealed record HostApprovalClosed(string ApprovalId, bool Approved, bool Accepted, string Source, string? Message);

public sealed record HostSent(string Client, string Text, bool Steer, bool FollowUp, int Images);

/// <summary>订阅时的整份状态：时间线含正在流式输出的消息；<see cref="Seq"/> 之后的帧接着这份快照。</summary>
public sealed record HostSnapshot(
    HostSessionInfo Session,
    string Epoch,
    long Seq,
    HostSessionStatus Status,
    IReadOnlyList<TimelineEntry> Timeline,
    SessionEvent.QueueChanged? Queue,
    IReadOnlyList<HostApproval> Approvals);

/// <summary>
/// 订阅结果，应答先于任何帧到达。<see cref="Snapshot"/> 为 null：紧随应答补发
/// <see cref="Replayed"/> 帧（序号 Since + 1 … <see cref="Seq"/>），之后是实时帧；
/// 否则客户端丢弃本地状态以快照为准，之后的帧从 <see cref="Seq"/> + 1 起。
/// </summary>
public sealed record HostSubscribeResult(string Epoch, long Seq, HostSnapshot? Snapshot, int Replayed);

public sealed record HostLiveSession(string Id, SessionActivity Activity, int Subscribers, bool Busy);

public sealed record HostStatus(string Epoch, int Pid, DateTimeOffset StartedAtUtc, IReadOnlyList<HostLiveSession> Sessions);

public sealed record HostCreateArgs(string ProjectPath, string? Name = null, string? Backend = null, bool Trust = false);

public sealed record HostSubscribeArgs(string SessionId, string? Epoch = null, long Since = 0);

public sealed record HostSessionArgs(string SessionId);

public sealed record HostSendArgs(string SessionId, string Text, bool Steer = false, bool FollowUp = false,
    IReadOnlyList<ChatImage>? Images = null);

/// <summary><see cref="Decision"/>：approve / approve-session / deny。</summary>
public sealed record HostApproveArgs(string SessionId, string ApprovalId, string Decision);

public sealed record HostShutdownArgs(bool Force = false);

/// <summary><see cref="EntryId"/> 取自 <see cref="HostProtocol.Ops.ForkPoints"/> 的结果。</summary>
public sealed record HostForkArgs(string SessionId, string EntryId);

public sealed record HostForkResult(HostSessionInfo Session, string ParentSessionId, string ForkEntryId);

public sealed record HostListArgs(string? ProjectPath = null);
