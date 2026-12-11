using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.App.Abstractions;

public sealed record ChatImage(string Data, string MimeType);

public enum ChatInputPartKind
{
    Text,
    PastedContent,
    File,
    Document,
    Directory,
    Archive,
    Image,
    BinaryMetadata
}

/// <summary>
/// 结构化用户输入片段：把用户指令、隔离粘贴块、文件/文档切片、目录树、图片和二进制元信息
/// 作为显式强类型 Part 传给后端，避免提交时被迫压扁成单一无结构字符串。
/// </summary>
public sealed record ChatInputPart(
    ChatInputPartKind Kind,
    string Text = "",
    ChatImage? Image = null,
    string? Label = null,
    string? Path = null,
    string? MimeType = null,
    string? Selector = null,
    string? ContentHash = null,
    int? RefId = null,
    bool IsTruncated = false);

/// <summary>
/// 完整的结构化提交载荷。保留 <see cref="Text"/> 与 <see cref="Images"/> 投影以兼容既有后端，
/// 同时携带 <see cref="Parts"/> 供支持结构化输入的内核按块处理与展示。
/// </summary>
public sealed record ChatPromptPayload(
    string Text,
    IReadOnlyList<ChatImage> Images,
    IReadOnlyList<ChatInputPart> Parts,
    string? DisplayText = null);

public interface IChatAttachments
{
    bool CanSendImages { get; }
    Task SendWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken cancellationToken = default);

    /// <summary>发送结构化多模态输入；默认回退到 <see cref="SendWithImagesAsync"/> 保持零破坏兼容。</summary>
    Task SendStructuredAsync(ChatPromptPayload payload, CancellationToken cancellationToken = default) =>
        SendWithImagesAsync(payload.Text, payload.Images, cancellationToken);
}

/// <summary>
/// 可选能力：会话能回看自己最后一条用户消息，用于「重发上一条」的 restart 入口。
/// 只有把历史握在自己里的后端（FUMO）能实现；冻结的 <see cref="IChatSession"/> 不因此改动。
/// </summary>
public interface IResumableChatSession
{
    /// <summary>最后一条有内容的用户消息；没有时为 null。</summary>
    string? LastUserPrompt { get; }
}
public interface IExecutionModeSession
{
    bool SupportsExecutionModes { get; }
    string ExecutionMode { get; }
    event System.Action<string>? ExecutionModeChanged;
    Task SetExecutionModeAsync(string mode, CancellationToken cancellationToken = default);
}
