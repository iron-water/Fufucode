using System.Text;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.App.Streaming;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

/// <summary>
/// 把会话事件按稳定行号投影成 <see cref="TuiEvent"/>。队列与活动只按事件跟踪（事件与帧同序），不回读会话属性；
/// 历史只在打开或重同步时投影一次，从不在逐字回调里读。
/// </summary>
internal sealed class FumoEventProjection(ChannelWriter<TuiEvent> writer, int initialMessages = 0, int initialTools = 0,
    int initialThinking = 0)
{
    private sealed class Draft(MessageRole role, IReadOnlyList<TuiImage>? images)
    {
        public readonly MessageRole Role = role;
        public readonly string TextKind = role == MessageRole.User ? "user" : "assistant";
        public readonly IReadOnlyList<TuiImage>? Images = images;
        public readonly Dictionary<int, ToolDraft> Tools = [];
        public readonly Dictionary<int, StringBuilder> UserBuffers = [];
    }

    private sealed class ToolDraft(string name)
    {
        public string Name { get; set; } = name;
        public StringBuilder Arguments { get; } = new();
        public ToolCallStatus Status { get; set; } = ToolCallStatus.Pending;
        public string? StatusText { get; set; }
        public long? DurationMs { get; set; }
    }
    private readonly Dictionary<string, Draft> _messages = new(StringComparer.Ordinal);
    private readonly FuiAgentActivityTracker _agents = new();
    private readonly object _gate = new();
    private string? _lastError;
    private IReadOnlyList<TuiImage>? _nextUserImages;
    private int _messageCount = initialMessages;
    private int _toolCount = initialTools;
    private int _thinkingCount = initialThinking;
    private int _errorCount;
    private SessionEvent.QueueChanged? _queue;
    private SessionActivity _activity;

    public int MessageCount { get { lock (_gate) return _messageCount; } }
    public int ToolCount { get { lock (_gate) return _toolCount; } }
    public int ThinkingCount { get { lock (_gate) return _thinkingCount; } }
    public int ErrorCount { get { lock (_gate) return _errorCount; } }
    public int QueuedCount { get { lock (_gate) return _queue?.QueuedCount ?? 0; } }

    public void ExpectUserImages(IReadOnlyList<TuiImage>? images)
    {
        lock (_gate) _nextUserImages = images is { Count: > 0 } ? images : null;
    }

    public void SeedAgents(IReadOnlyList<NativeSubagentJobSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return;
        FuiAgentActivitySnapshot seeded;
        lock (_gate) seeded = _agents.Seed(snapshots);
        writer.TryWrite(new TuiEvent.AgentsChanged(seeded));
    }

    /// <summary>订阅时的状态：活动与队列从这里接着按事件跟踪；仍在流式输出的消息补成可续写的行。</summary>
    public void Seed(HostSessionState state, IEnumerable<TimelineEntry> timeline)
    {
        lock (_gate)
        {
            _activity = state.Activity;
            _queue = state.Queue.Count == 0
                ? null
                : new SessionEvent.QueueChanged(state.Queue.Count, state.Queue.Select(q => q.Text).ToArray())
                    { Steering = state.Queue.Select(q => q.Steering).ToArray() };
            foreach (var entry in timeline)
                if (entry.Message is { IsComplete: false } streaming) SeedStreaming(streaming);
        }
    }

    private void SeedStreaming(ChatMessage message)
    {
        var draft = new Draft(message.Role, null);
        _messages[message.Id] = draft;
        var role = message.Role == MessageRole.User ? "user" : "assistant";
        for (var i = 0; i < message.Blocks.Count; i++)
            switch (message.Blocks[i])
            {
                case TextBlock t when message.Role == MessageRole.User:
                    if (!TryEmitUserNotificationRows(message.Id, i, t.Text, images: null, isFinal: true, out _))
                        Row(message.Id, i, role, t.Text);
                    break;
                case TextBlock t: Row(message.Id, i, role, t.Text); break;
                case ThinkingBlock t: Row(message.Id, i, "thinking", t.Text); break;
                case ToolCallBlock t:
                    var tool = draft.Tools[i] = new(t.ToolName) { Status = t.Status, StatusText = t.StatusText, DurationMs = t.DurationMs };
                    tool.Arguments.Append(t.InputJson);
                    Row(message.Id, i, "tool", ToolText(t.ToolName, t.InputJson, t.Status, t.Output ?? t.StatusText),
                        snapshot: Snapshot(t));
                    break;
            }
    }

    public static IReadOnlyList<TuiLine> ReadHistory(SessionHistory history, IReadOnlyList<PureAgentMessage>? nativeHistory,
        string? sessionFilePath) =>
        ReadHistoryWithSources(history, nativeHistory, sessionFilePath).Lines;

    /// <summary>宿主给的历史（<see cref="HostHistory"/>）转成可投影的条目树。</summary>
    public static SessionHistory ToSessionHistory(HostHistory history)
    {
        var tree = new SessionHistory();
        tree.ApplyEntriesResponse(history.Entries, replace: true);
        return tree;
    }

    public static (IReadOnlyList<TuiLine> Lines, IReadOnlyList<string?> Sources) ReadHistoryWithSources(HostHistory history) =>
        ReadHistoryWithSources(ToSessionHistory(history), history.Native, history.FilePath);

    public static (IReadOnlyList<TuiLine> Lines, IReadOnlyList<string?> Sources) ReadHistoryWithSources(
        SessionHistory history, IReadOnlyList<PureAgentMessage>? nativeHistory, string? sessionFilePath,
        IEnumerable<TimelineEntry>? activeTimeline = null)
    {
        var lines = new List<TuiLine>();
        var sources = new List<string?>();
        void Add(TuiLine line, string source) { lines.Add(line); sources.Add(source); }
        var streamingToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        List<string[]>? streamingToolNameBatches = null;
        if (activeTimeline is not null)
        {
            foreach (var item in activeTimeline)
            {
                if (item.Message is not { IsComplete: false, Role: MessageRole.Assistant } streaming) continue;
                var names = new List<string>();
                foreach (var block in streaming.Blocks)
                {
                    if (block is not ToolCallBlock tc) continue;
                    if (!string.IsNullOrEmpty(tc.ToolCallId)) streamingToolCallIds.Add(tc.ToolCallId);
                    names.Add(tc.ToolName);
                }
                if (names.Count > 0) (streamingToolNameBatches ??= []).Add(names.ToArray());
            }
        }
        // The Pi-shaped entries omit native image references. Join by the persisted native entry identity,
        // without eagerly reading assets, following paths outside this session's .assets folder, or copying base64 into text.
        var assetsRoot = string.IsNullOrWhiteSpace(sessionFilePath)
            ? null
            : Path.GetFullPath(sessionFilePath + ".assets");
        var imageGroups = nativeHistory?
            .Where(m => m.Role == PureAgentRole.User && m.Images is { Count: > 0 })
            .ToLookup(m => "native_" + m.EntryId, m => ToHistoryImages(m.Images!, assetsRoot));
        // Pair persisted tool results back onto their assistant tool calls so resumed sessions render
        // completed cyan tool cards with expandable outputs rather than duplicate raw toolResult rows.
        var toolResultsByCallId = new Dictionary<string, (string Content, bool IsError, bool Cancelled)>(StringComparer.Ordinal);
        var pairedResultEntryIds = new HashSet<string>(StringComparer.Ordinal);
        if (nativeHistory is not null)
        {
            var knownCallIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var msg in nativeHistory)
            {
                if (msg.Role == PureAgentRole.Assistant && msg.ToolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                        if (!string.IsNullOrEmpty(call.Id)) knownCallIds.Add(call.Id);
                }
                if (msg.Role == PureAgentRole.Assistant && msg.WebSearches is { Count: > 0 } searches)
                {
                    foreach (var search in searches)
                    {
                        if (string.IsNullOrEmpty(search.Id)) continue;
                        toolResultsByCallId[search.Id] = (
                            PureWebSearchFormat.FormatOutput(search),
                            !string.IsNullOrWhiteSpace(search.Error),
                            false);
                    }
                }
            }
            foreach (var msg in nativeHistory)
            {
                if (msg.Role != PureAgentRole.Tool || string.IsNullOrEmpty(msg.ToolCallId)) continue;
                var content = msg.Content ?? "";
                var isError = msg.ToolIsError ??
                              (content.StartsWith("<tool_use_error>", StringComparison.OrdinalIgnoreCase) ||
                               content.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));
                var cancelled = msg.ToolCancelled == true ||
                                (isError && content.Contains("canceled before completion", StringComparison.OrdinalIgnoreCase));
                toolResultsByCallId[msg.ToolCallId] = (content, isError && !cancelled, cancelled);
                if (knownCallIds.Contains(msg.ToolCallId))
                    pairedResultEntryIds.Add("native_" + msg.EntryId);
            }
        }
        // 跳过仍由 snapshot.Timeline 未封口流式消息接管的在途助手条目，避免恢复时上下重复或误标为 Completed。
        string? lastAssistantEntryId = null;
        if (streamingToolNameBatches is { Count: > 0 })
        {
            for (var i = history.Entries.Count - 1; i >= 0; i--)
            {
                if (history.Entries[i] is { OnCurrentBranch: true, Message.Role: "assistant" } candidate)
                {
                    lastAssistantEntryId = candidate.Id;
                    break;
                }
            }
        }
        foreach (var entry in history.Entries)
        {
            if (!entry.OnCurrentBranch || entry.Message is not { } message) continue;
            if (message.Role == "toolResult" && pairedResultEntryIds.Contains(entry.Id)) continue;
            if (message.Role == "assistant" && (streamingToolCallIds.Count > 0 || streamingToolNameBatches is { Count: > 0 }))
            {
                var entryTools = message.Content.OfType<PiToolCallBlock>().ToArray();
                if (entryTools.Length > 0)
                {
                    var coveredById = entryTools.Any(t => !string.IsNullOrEmpty(t.Id) && streamingToolCallIds.Contains(t.Id));
                    var coveredByTrailingFallback = !coveredById &&
                        string.Equals(entry.Id, lastAssistantEntryId, StringComparison.Ordinal) &&
                        streamingToolNameBatches is { Count: > 0 } &&
                        entryTools.Any(t => string.IsNullOrEmpty(t.Id) || !toolResultsByCallId.ContainsKey(t.Id)) &&
                        streamingToolNameBatches.Any(batch =>
                            batch.Length == entryTools.Length &&
                            batch.SequenceEqual(entryTools.Select(t => t.Name), StringComparer.Ordinal));
                    if (coveredById || coveredByTrailingFallback) continue;
                }
            }
            var kind = message.Role switch { "user" => "user", "assistant" => "assistant", "toolResult" => "tool", _ => "info" };
            var images = imageGroups?[entry.Id].FirstOrDefault();
            foreach (var block in message.Content)
                switch (block)
                {
                    case PiTextBlock text:
                        if (kind is "user" or "info" &&
                            SubagentNotificationParser.TrySplit(text.Text, out var notificationSegments))
                        {
                            foreach (var seg in notificationSegments)
                            {
                                if (seg.Kind == "user" && images is { Count: > 0 })
                                {
                                    Add(new("user", WithImages(seg.Text, images.Count), Images: images), entry.Id);
                                    images = null;
                                }
                                else
                                {
                                    Add(new(seg.Kind, seg.Text, seg.Tool), entry.Id);
                                }
                            }
                            break;
                        }
                        Add(new(kind, WithImages(text.Text, images?.Count ?? 0), Images: images), entry.Id);
                        images = null;
                        break;
                    case PiThinkingBlock thinking: Add(new("thinking", thinking.Thinking), entry.Id); break;
                    case PiToolCallBlock tool:
                    {
                        var arguments = tool.Arguments?.GetRawText() ?? "";
                        ToolCallSnapshot snapshot;
                        string toolText;
                        if (!string.IsNullOrEmpty(tool.Id) &&
                            toolResultsByCallId.TryGetValue(tool.Id, out var paired))
                        {
                            var status = paired.Cancelled ? ToolCallStatus.Cancelled
                                : paired.IsError ? ToolCallStatus.Failed
                                : ToolCallStatus.Completed;
                            snapshot = new ToolCallSnapshot(tool.Name, arguments, status, null, paired.Content, paired.IsError);
                            toolText = ToolText(tool.Name, arguments, status, paired.Content);
                        }
                        else
                        {
                            snapshot = new ToolCallSnapshot(tool.Name, arguments, ToolCallStatus.Completed);
                            toolText = $"{tool.Name} {arguments}".TrimEnd();
                        }
                        Add(new("tool", toolText, snapshot), entry.Id);
                        break;
                    }
                }
            if (images is { Count: > 0 })
                Add(new(kind, WithImages("", images.Count), Images: images), entry.Id);
        }
        return (lines, sources);
    }

    public void OnEvent(SessionEvent e)
    {
        lock (_gate)
        {
            switch (e)
            {
                case SessionEvent.MessageStarted started:
                    _messages[started.MessageId] = new(started.Role,
                        started.Role == MessageRole.User ? _nextUserImages : null);
                    _messageCount++;
                    if (started.Role == MessageRole.User) _nextUserImages = null;
                    break;
                case SessionEvent.BlockStarted { Kind: MessageBlockKind.ToolCall } start when _messages.TryGetValue(start.MessageId, out var message):
                    var name = string.IsNullOrEmpty(start.ToolName) ? start.ToolCallId ?? "工具" : start.ToolName;
                    message.Tools[start.ContentIndex] = new(name);
                    _toolCount++;
                    Row(start.MessageId, start.ContentIndex, "tool", name + " ",
                        snapshot: Snapshot(message.Tools[start.ContentIndex]));
                    break;
                case SessionEvent.BlockStarted { Kind: MessageBlockKind.Thinking }:
                    _thinkingCount++;
                    break;
                case SessionEvent.TextAppended text when _messages.TryGetValue(text.MessageId, out var message):
                    if (message.Role == MessageRole.User)
                    {
                        if (!message.UserBuffers.TryGetValue(text.ContentIndex, out var userBuf))
                            message.UserBuffers[text.ContentIndex] = userBuf = new StringBuilder();
                        userBuf.Append(text.Delta);
                        if (TryEmitUserNotificationRows(text.MessageId, text.ContentIndex, userBuf.ToString(),
                                images: null, isFinal: false, out _))
                            break;
                    }
                    Row(text.MessageId, text.ContentIndex, message.TextKind, text.Delta, append: true);
                    break;
                case SessionEvent.ThinkingAppended thinking:
                    Row(thinking.MessageId, thinking.ContentIndex, "thinking", thinking.Delta, append: true);
                    break;
                case SessionEvent.ToolCallAppended args when _messages.TryGetValue(args.MessageId, out var message) &&
                    message.Tools.TryGetValue(args.ContentIndex, out var tool):
                    tool.Arguments.Append(args.JsonFragment);
                    Row(args.MessageId, args.ContentIndex, "tool", args.JsonFragment, append: true,
                        snapshot: Snapshot(tool));
                    break;
                case SessionEvent.ToolCallStatusChanged status when _messages.TryGetValue(status.MessageId, out var message) &&
                    message.Tools.TryGetValue(status.ContentIndex, out var tool):
                    tool.Status = status.Status;
                    tool.StatusText = status.StatusText;
                    tool.DurationMs = status.DurationMs;
                    Row(status.MessageId, status.ContentIndex, "tool",
                        ToolText(tool.Name, tool.Arguments.ToString(), status.Status, status.StatusText),
                        snapshot: Snapshot(tool));
                    break;
                case SessionEvent.BlockFinished { FinalBlock: ToolCallBlock tool } finished when
                    _messages.TryGetValue(finished.MessageId, out var message) &&
                    message.Tools.TryGetValue(finished.ContentIndex, out var draft):
                    draft.Name = tool.ToolName;
                    draft.Status = tool.Status;
                    draft.StatusText = tool.StatusText;
                    draft.DurationMs = tool.DurationMs;
                    Row(finished.MessageId, finished.ContentIndex, "tool",
                        ToolText(tool.ToolName, tool.InputJson, tool.Status, tool.Output ?? tool.StatusText),
                        snapshot: Snapshot(tool));
                    break;
                case SessionEvent.MessageFinished final:
                    // Native BlockFinished immediately precedes this authoritative snapshot. Replace, don't append.
                    var role = final.FinalMessage.Role == MessageRole.User ? "user" : "assistant";
                    var images = _messages.GetValueOrDefault(final.MessageId)?.Images;
                    for (var i = 0; i < final.FinalMessage.Blocks.Count; i++)
                        switch (final.FinalMessage.Blocks[i])
                        {
                            case TextBlock t when final.FinalMessage.Role == MessageRole.User:
                                if (TryEmitUserNotificationRows(final.MessageId, i, t.Text, images, isFinal: true, out var remainingImages))
                                {
                                    images = remainingImages;
                                    break;
                                }
                                Row(final.MessageId, i, role, WithImages(t.Text, images?.Count ?? 0), images: images);
                                images = null;
                                break;
                            case TextBlock t:
                                Row(final.MessageId, i, role, WithImages(t.Text, images?.Count ?? 0), images: images);
                                images = null;
                                break;
                            case ThinkingBlock t: Row(final.MessageId, i, "thinking", t.Text); break;
                            case ToolCallBlock t:
                                Row(final.MessageId, i, "tool",
                                    ToolText(t.ToolName, t.InputJson, t.Status, t.Output ?? t.StatusText),
                                    snapshot: Snapshot(t)); break;
                        }
                    if (images is { Count: > 0 })
                        Row(final.MessageId, final.FinalMessage.Blocks.Count, role, WithImages("", images.Count), images: images);
                    _messages.Remove(final.MessageId);
                    break;
                case SessionEvent.ActivityChanged { Activity: SessionActivity.Idle }:
                    _activity = SessionActivity.Idle;
                    break;
                case SessionEvent.ActivityChanged activity:
                    _activity = activity.Activity;
                    if (activity.Activity == SessionActivity.Running) _lastError = null;
                    writer.TryWrite(new TuiEvent.Status(activity.Activity switch
                    {
                        SessionActivity.Cancelling => "正在停止", SessionActivity.Compacting => "正在压缩上下文",
                        SessionActivity.Retrying => "正在重试", _ => "运行中"
                    }, true));
                    break;
                case SessionEvent.SessionError error:
                    _lastError = error.Message;
                    _errorCount++;
                    Notice("error", error.Message);
                    break;
                case SessionEvent.TurnSettled settled:
                    if (settled.Outcome == SessionOutcome.Failed && settled.Summary is { Length: > 0 } reason && reason != _lastError)
                        Notice("error", reason);
                    var pending = _queue;
                    var queued = pending?.QueuedCount ?? 0;
                    writer.TryWrite(new TuiEvent.Status(queued > 0 ? FormatQueueStatus(pending, queued) : settled.Outcome switch
                    {
                        SessionOutcome.Completed => "已完成", SessionOutcome.Failed => "失败", SessionOutcome.Interrupted => "已中断",
                        SessionOutcome.Truncated => settled.Summary ?? "结果不完整", _ => settled.Summary ?? "结果未知"
                    }, queued > 0));
                    if (queued == 0)
                    {
                        writer.TryWrite(new TuiEvent.QueueUpdated([]));
                        writer.TryWrite(new TuiEvent.TurnFinished(settled.Outcome switch
                        {
                            SessionOutcome.Completed => FuiTurnOutcome.Completed,
                            SessionOutcome.Failed => FuiTurnOutcome.Failed,
                            SessionOutcome.Interrupted => FuiTurnOutcome.Interrupted,
                            _ => FuiTurnOutcome.Other
                        }, settled.Summary));
                    }
                    break;
                case SessionEvent.QueueChanged queue:
                {
                    _queue = queue.QueuedCount > 0 ? queue : null;
                    var entries = new FuiQueueEntry[queue.QueuedTexts.Count];
                    for (var i = 0; i < queue.QueuedTexts.Count; i++)
                    {
                        var steering = queue.Steering is { } flags && i < flags.Count && flags[i];
                        entries[i] = new(queue.QueuedTexts[i], steering);
                    }
                    writer.TryWrite(new TuiEvent.QueueUpdated(entries));
                    if (queue.QueuedCount > 0)
                        writer.TryWrite(new TuiEvent.Status(FormatQueueStatus(queue, queue.QueuedCount), true));
                    else if (_activity != SessionActivity.Idle)
                        writer.TryWrite(new TuiEvent.Status("运行中", true));
                    break;
                }
                case SessionEvent.QueueCleared queue:
                    _queue = null;
                    writer.TryWrite(new TuiEvent.QueueUpdated([]));
                    foreach (var text in queue.ClearedTexts) Notice("info", "已取消排队：" + text);
                    break;
                case SessionEvent.SubagentUpdated subagent:
                    writer.TryWrite(new TuiEvent.AgentsChanged(_agents.Apply(subagent)));
                    break;
            }
        }
    }

    private static string FormatQueueStatus(SessionEvent.QueueChanged? queue, int total)
    {
        if (queue?.Steering is not { Count: > 0 } flags)
            return $"运行中 · 排队 {total}";
        var steer = 0;
        for (var i = 0; i < flags.Count && i < total; i++)
            if (flags[i]) steer++;
        var follow = Math.Max(0, total - steer);
        return (steer, follow) switch
        {
            (> 0, > 0) => $"运行中 · 插队 {steer} · 排队 {follow}",
            (> 0, 0) => $"运行中 · 插队 {steer}",
            _ => $"运行中 · 排队 {follow}"
        };
    }

    private bool TryEmitUserNotificationRows(string messageId, int contentIndex, string text,
        IReadOnlyList<TuiImage>? images, bool isFinal, out IReadOnlyList<TuiImage>? remainingImages)
    {
        remainingImages = images;
        if (SubagentNotificationParser.TrySplit(text, out var segments))
        {
            for (var k = 0; k < segments.Count; k++)
            {
                var key = k == 0 ? $"{messageId}:{contentIndex}" : $"{messageId}:{contentIndex}:n{k}";
                var seg = segments[k];
                if (seg.Kind == "user" && remainingImages is { Count: > 0 })
                {
                    writer.TryWrite(new TuiEvent.Message(key, "user",
                        WithImages(seg.Text, remainingImages.Count), Append: false, Images: remainingImages));
                    remainingImages = null;
                }
                else
                {
                    writer.TryWrite(new TuiEvent.Message(key, seg.Kind, seg.Text, Append: false, Tool: seg.Tool));
                }
            }
            return true;
        }
        return !isFinal && SubagentNotificationParser.StartsWithOpeningTag(text);
    }

    private void Row(string message, int index, string kind, string text, bool append = false,
        ToolCallSnapshot? snapshot = null, IReadOnlyList<TuiImage>? images = null) =>
        writer.TryWrite(new TuiEvent.Message($"{message}:{index}", kind, text, append, snapshot, images));

    private void Notice(string kind, string text) => writer.TryWrite(new TuiEvent.Message(Guid.NewGuid().ToString("N"), kind, text));

    private static string WithImages(string text, int count) =>
        count == 0 ? text : (text.Length == 0 ? "" : text + "\n") + $"[图片 × {count}]";

    private static IReadOnlyList<TuiImage> ToHistoryImages(IReadOnlyList<PureImageAttachment> attachments, string? assetsRoot)
    {
        var list = new TuiImage[attachments.Count];
        for (var i = 0; i < attachments.Count; i++)
        {
            var att = attachments[i];
            var label = att.FilePath is { Length: > 0 } fp ? Path.GetFileName(fp) : $"图片 {i + 1}";
            list[i] = new TuiImage(label, att.MimeType, LoadBytes: () => LoadPersistedImage(att, assetsRoot), MaxRows: 12);
        }
        return list;
    }

    private static byte[]? LoadPersistedImage(PureImageAttachment att, string? assetsRoot)
    {
        if (!string.IsNullOrEmpty(att.Base64Data))
        {
            var maxBase64 = (long)ProjectFiles.MaxAttachmentBytes * 4 / 3 + 32;
            if (att.Base64Data.Length > maxBase64) return null;
            try { return Convert.FromBase64String(att.Base64Data); }
            catch (FormatException) { return null; }
        }
        if (assetsRoot is null || string.IsNullOrWhiteSpace(att.FilePath)) return null;
        try
        {
            if (!Directory.Exists(assetsRoot) || File.GetAttributes(assetsRoot).HasFlag(FileAttributes.ReparsePoint))
                return null;
            var full = Path.GetFullPath(att.FilePath);
            var parent = Path.GetDirectoryName(full);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (parent is null || !string.Equals(parent, assetsRoot, comparison)) return null;
            if (!File.Exists(full) || File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) return null;
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 8192);
            if (stream.Length is <= 0 or > ProjectFiles.MaxAttachmentBytes) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string ToolText(string name, string args, ToolCallStatus state, string? output) =>
        $"{name} [{state switch { ToolCallStatus.Running => "执行中", ToolCallStatus.Completed => "完成", ToolCallStatus.Failed => "失败", ToolCallStatus.Cancelled => "已取消", _ => "待执行" }}] {args}".TrimEnd() +
        (string.IsNullOrEmpty(output) ? "" : "\n" + output);

    private static ToolCallSnapshot Snapshot(ToolDraft tool) =>
        new(tool.Name, tool.Arguments.ToString(), tool.Status, tool.StatusText, null, false, tool.DurationMs);

    private static ToolCallSnapshot Snapshot(ToolCallBlock tool) =>
        new(tool.ToolName, tool.InputJson, tool.Status, tool.StatusText, tool.Output,
            tool.IsErrorOutput, tool.DurationMs);
}
