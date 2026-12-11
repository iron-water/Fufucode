using System.Text.Json;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>本机活跃宿主（App / FUI / CLI）在 &lt;dataRoot&gt;/browser-relay/endpoints 登记的路由档案。</summary>
public sealed record BrowserRelayEndpoint(
    int Pid,
    string HostId,
    string HostType,
    string ProjectPath,
    string ProjectName,
    string? SessionId,
    string? SessionTitle,
    int Port,
    string Token,
    IReadOnlyList<string> Capabilities,
    DateTimeOffset StartedAtUtc);

/// <summary>已配对设备账本记录（仅存令牌 SHA-256 哈希，不存明文）。</summary>
public sealed record BrowserRelayDeviceRecord(
    string DeviceId,
    string Label,
    string? UserAgent,
    string TokenSha256,
    DateTimeOffset CreatedUtc,
    DateTimeOffset LastSeenUtc);

/// <summary>网页采集附带的图片数据。</summary>
public sealed record BrowserRelayCollectImage(string Data, string MimeType, string? Caption = null);

/// <summary>从浏览器扩展投递到宿主对话草稿的富上下文请求。</summary>
public sealed record BrowserRelayCollectRequest(
    string Title,
    string Url,
    string Content,
    string? Selector = null,
    string? Kind = null,
    string? TargetSessionId = null,
    IReadOnlyList<BrowserRelayCollectImage>? Images = null,
    JsonElement? Metadata = null);

/// <summary>宿主运行态快照（兼容旧版外部浏览器状态字段）。</summary>
public sealed record BrowserRelayStatusSnapshot(
    bool Running,
    int Port,
    bool Connected,
    DateTimeOffset? LastSeenUtc,
    string? LastError,
    string? ClientId,
    string? BrowserName,
    string? BrowserVersion,
    string? ActiveUrl,
    int TabCount,
    IReadOnlyList<string> Capabilities,
    bool HandshakeComplete,
    bool WebSocketConnected);

/// <summary>远程与侧栏会话控制中使用的轻量事件帧，带单调递增序号以支持断线续传。</summary>
public sealed record BrowserRelayStreamFrame(long Seq, string Type, JsonElement Payload, DateTimeOffset TimestampUtc);

/// <summary>反向控制扩展页面时的审批请求（无 UI 依赖版本）。</summary>
public sealed record BrowserRelayApprovalRequest(
    string Action,
    string Host,
    string Address,
    bool IsExtensionEscalation = false);

/// <summary>已连接到统一浏览器网关的单个浏览器实例状态（H7 多浏览器与单代理独占）。</summary>
public sealed record BrowserRelayClientInfo(
    string BrowserId,
    string? BrowserName,
    string? BrowserVersion,
    string? ActiveUrl,
    string? LastHost,
    int TabCount,
    IReadOnlyList<string> Capabilities,
    DateTimeOffset LastSeenUtc,
    bool WebSocketConnected,
    string? ClaimedByAgent);
