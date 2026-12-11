using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>在真正派发与返回之间拍照，包括命令写盘后失败或被取消的情况；工作区不支持影子检查点时诚实降级。</summary>
public sealed class WorkspaceTimeline : IWorkspaceTimeline
{
    private readonly ShadowGitHistory? _history;
    private readonly KernelEventLog _log;
    private readonly bool _perRound;
    private readonly Action<string>? _onRound;
    private readonly SemaphoreSlim _writes = new(1);
    private string? _unavailableReason;
    private int _unavailableLogged;

    public WorkspaceTimeline(ShadowGitHistory history, KernelEventLog log, bool perRound = false, Action<string>? onRound = null)
        : this(history ?? throw new ArgumentNullException(nameof(history)), log, perRound, onRound, unavailableReason: null) { }

    private WorkspaceTimeline(ShadowGitHistory? history, KernelEventLog log, bool perRound, Action<string>? onRound, string? unavailableReason)
    {
        _history = history;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _perRound = perRound;
        _onRound = onRound;
        _unavailableReason = unavailableReason;
    }

    public static WorkspaceTimeline Unavailable(KernelEventLog log, string reason, bool perRound = false, Action<string>? onRound = null) =>
        new(null, log, perRound, onRound, string.IsNullOrWhiteSpace(reason) ? "当前工作区未启用影子检查点。" : reason);

    public const string ToolName = CapabilityNames.Workspace;
    public const string RecallToolName = CapabilityNames.Recall;

    public static PureToolDefinition WorkspaceDefinition { get; } = new(
        ToolName,
        "查看或还原工作区检查点：diff 比较 from/to 两个检查点；restore 按 id 还原。" + ShadowGitHistory.RestoreNotice,
        """{"type":"object","required":["action"],"properties":{"action":{"type":"string","enum":["diff","restore"]},"from":{"type":"string"},"to":{"type":"string"},"id":{"type":"string"}}}""");

    public static PureToolDefinition RecallDefinition { get; } = new(
        RecallToolName,
        "按事件序号闭区间取回原文；长结果用 offset、limit 分页。",
        """{"type":"object","required":["from","to"],"properties":{"from":{"type":"integer"},"to":{"type":"integer"},"offset":{"type":"integer"},"limit":{"type":"integer"}}}""");

    /// <summary>仅 <c>workspace(action="diff")</c> 只读；<c>restore</c> 或无效参数均视为变更。</summary>
    public static bool IsReadOnlyWorkspaceCall(PureToolCall call) => HasWorkspaceAction(call, "diff");

    /// <summary>是否为工作区还原动作（供观察守卫清空已读摘要）。</summary>
    public static bool IsRestoreCall(PureToolCall call) => HasWorkspaceAction(call, "restore");

    private static bool HasWorkspaceAction(PureToolCall call, string expected)
    {
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("action", out var action) &&
                   action.ValueKind == JsonValueKind.String &&
                   string.Equals(action.GetString(), expected, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public bool IsAvailable => _history is not null && Volatile.Read(ref _unavailableReason) is null;
    public string? UnavailableReason => Volatile.Read(ref _unavailableReason);
    public ShadowGitHistory History => _history ?? throw new NotSupportedException(UnavailableReason ?? "当前工作区未启用影子检查点。");
    public ShadowGitHistory? TryGetHistory() => _history;

    private void MarkUnavailable(string reason)
    {
        var normalized = string.IsNullOrWhiteSpace(reason) ? "当前工作区未启用影子检查点。" : reason;
        Interlocked.CompareExchange(ref _unavailableReason, normalized, null);
        if (Interlocked.Exchange(ref _unavailableLogged, 1) == 0)
            _log.Append(new("history-unavailable", Detail: Volatile.Read(ref _unavailableReason)));
    }

    public async Task EnsureBaseline(CancellationToken ct)
    {
        if (_log.CurrentCheckpoint is not null) return;
        if (!IsAvailable)
        {
            MarkUnavailable(UnavailableReason ?? "当前工作区未启用影子检查点。");
            return;
        }
        try
        {
            var id = await _history!.CheckpointAsync(ct).ConfigureAwait(false);
            _log.Append(new("baseline") { Checkpoint = id });
        }
        catch (NotSupportedException ex)
        {
            MarkUnavailable(ex.Message);
        }
    }

    public async Task EndRound(CancellationToken ct)
    {
        if (!_perRound || !IsAvailable) return;
        try
        {
            var id = await _history!.CheckpointAsync(ct).ConfigureAwait(false);
            _log.Append(new("round-checkpoint") { Checkpoint = id });
            _onRound?.Invoke(id);
        }
        catch (NotSupportedException ex)
        {
            MarkUnavailable(ex.Message);
        }
    }

    public Capability Track(Capability tool) =>
        _perRound || !tool.Descriptor.ChangesWorkspace || tool.Descriptor.TracksOwnCheckpoints
            ? tool
            : tool with
            {
                Execute = (call, ct) => tool.Descriptor.IsReadOnlyCall?.Invoke(call) == true
                    ? tool.Execute(call, ct)
                    : RunTrackedAsync(call, token => tool.Execute(call, token), tool.Descriptor.ExternalEffects, ct)
            };

    /// <summary>围绕一次父工作区写入动作前后各拍一次影子 Git 检查点（受 _writes 串行保护）；不可用时降级放行。</summary>
    public async Task<PureToolResult> RunTrackedAsync(PureToolCall call, Func<CancellationToken, Task<PureToolResult>> action,
        bool externalEffects = false, CancellationToken ct = default)
    {
        if (_perRound || !IsAvailable) return await action(ct).ConfigureAwait(false);
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsAvailable) return await action(ct).ConfigureAwait(false);
            try
            {
                var before = await _history!.CheckpointAsync(ct).ConfigureAwait(false);
                _log.Append(new("before", Call: call) { Checkpoint = before });
            }
            catch (NotSupportedException ex)
            {
                MarkUnavailable(ex.Message);
                return await action(ct).ConfigureAwait(false);
            }
            try { return await action(ct).ConfigureAwait(false); }
            finally
            {
                if (IsAvailable)
                {
                    try
                    {
                        var after = await _history!.CheckpointAsync(CancellationToken.None).ConfigureAwait(false);
                        _log.Append(new("checkpoint", Call: call, ExternalEffects: externalEffects) { Checkpoint = after });
                    }
                    catch (NotSupportedException ex)
                    {
                        MarkUnavailable(ex.Message);
                    }
                }
            }
        }
        finally { _writes.Release(); }
    }

    /// <summary>
    /// 把工作区还原到本会话的某个检查点。先给当前现场拍一个检查点（<c>restore-point</c>）作为撤销点，
    /// 还原后记 <c>restored</c>；与工具写入共用串行锁。返回撤销点。
    /// </summary>
    public async Task<string> RestoreToAsync(string checkpointId, CancellationToken ct)
    {
        if (_history is null) throw new NotSupportedException(UnavailableReason ?? "当前工作区未启用影子检查点。");
        var id = OwnedCheckpoint(checkpointId);
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var undo = await _history.CheckpointAsync(ct).ConfigureAwait(false);
            _log.Append(new("restore-point", Detail: id) { Checkpoint = undo });
            await _history.RestoreAsync(id, ct).ConfigureAwait(false);
            _log.Append(new("restored", Detail: undo) { Checkpoint = id });
            return undo;
        }
        finally { _writes.Release(); }
    }

    private string OwnedCheckpoint(string raw)
    {
        string oid;
        try { oid = WorkspaceGit.Oid(raw); }
        catch (ArgumentException ex) { throw new ArgumentException($"检查点 ID '{raw}' 无效：{ex.Message}", ex); }
        if (!_log.Read().Any(e => e.Checkpoint == oid)) throw new ArgumentException($"此检查点不属于本会话：'{raw}'。");
        return oid;
    }

    public IEnumerable<Capability> Tools()
    {
        yield return new(CapabilityDescriptor.Meta(WorkspaceDefinition, ToolEffect.Write) with
        {
            MaxResultChars = 48 * 1024,
            IsReadOnlyCall = IsReadOnlyWorkspaceCall
        },
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
                if (!args.TryGetProperty("action", out var actionElem) || actionElem.ValueKind != JsonValueKind.String)
                    return new PureToolResult(call.Id, false, "缺少必需字符串参数 'action'（diff / restore）。");

                switch (actionElem.GetString())
                {
                    case "diff":
                    {
                        if (_history is null)
                            return new PureToolResult(call.Id, false, $"当前工作区未启用检查点：{UnavailableReason ?? "不可用"}");
                        if (!TryReadCheckpointId(doc, "from", out var fromId, out var fromErr))
                            return new PureToolResult(call.Id, false, fromErr!);
                        if (!TryReadCheckpointId(doc, "to", out var toId, out var toErr))
                            return new PureToolResult(call.Id, false, toErr!);
                        var diff = await _history.DiffAsync(fromId!, toId!, ct).ConfigureAwait(false);
                        return new PureToolResult(call.Id, true, string.IsNullOrEmpty(diff) ? "（两个检查点之间无差异）" : diff);
                    }
                    case "restore":
                    {
                        if (_history is null)
                            return new PureToolResult(call.Id, false, $"当前工作区未启用检查点：{UnavailableReason ?? "不可用"}");
                        if (!TryReadCheckpointId(doc, "id", out var id, out var err))
                            return new PureToolResult(call.Id, false, err!);
                        try
                        {
                            await _history.RestoreAsync(id!, ct).ConfigureAwait(false);
                            return new PureToolResult(call.Id, true, ShadowGitHistory.RestoreNotice);
                        }
                        catch (NotSupportedException ex)
                        {
                            MarkUnavailable(ex.Message);
                            return new PureToolResult(call.Id, false, $"无法还原工作区检查点：{ex.Message}");
                        }
                    }
                    default:
                        return new PureToolResult(call.Id, false,
                            $"未知 action '{actionElem.GetString()}'；支持 diff / restore。");
                }
            });
        yield return new(CapabilityDescriptor.Meta(RecallDefinition, ToolEffect.Read) with { MaxResultChars = 48 * 1024 },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。"));
                if (!args.TryGetProperty("from", out var fromElem) || fromElem.ValueKind != JsonValueKind.Number || !fromElem.TryGetInt32(out var first) ||
                    !args.TryGetProperty("to", out var toElem) || toElem.ValueKind != JsonValueKind.Number || !toElem.TryGetInt32(out var last))
                    return Task.FromResult(new PureToolResult(call.Id, false, "缺少必需整数参数 'from' 或 'to'。"));
                var totalEvents = _log.Count;
                if (totalEvents == 0)
                    return Task.FromResult(new PureToolResult(call.Id, false, "当前会话尚无事件记录。"));
                if (first < 1 || last < first || last > totalEvents)
                    return Task.FromResult(new PureToolResult(call.Id, false,
                        $"事件范围 {first}..{last} 无效；当前可用范围为 1..{totalEvents}。"));
                var events = _log.Read(first - 1).Take(last - first + 1);
                var text = string.Join('\n', events.Select(e => $"[{e.Sequence} {e.Kind}] " +
                    (e.Result?.Content ?? (e.Message is { } m ? JsonSerializer.Serialize(m) : JsonSerializer.Serialize(e)))));
                var offset = 0;
                if (args.TryGetProperty("offset", out var o) && o.ValueKind != JsonValueKind.Null)
                {
                    if (o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out offset) || offset < 0)
                        return Task.FromResult(new PureToolResult(call.Id, false, "参数 'offset' 必须是非负整数。"));
                }
                var limit = 16_000;
                if (args.TryGetProperty("limit", out var l) && l.ValueKind != JsonValueKind.Null)
                {
                    if (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out var requestedLimit) || requestedLimit < 1)
                        return Task.FromResult(new PureToolResult(call.Id, false, "参数 'limit' 必须是大于 0 的整数。"));
                    limit = Math.Clamp(requestedLimit, 1, 32_000);
                }
                if (offset > text.Length)
                    return Task.FromResult(new PureToolResult(call.Id, false,
                        $"offset {offset} 超出区间文本长度（共 {text.Length} 字符）。"));
                if (offset < text.Length && char.IsLowSurrogate(text[offset]))
                    offset++;
                var count = Math.Min(limit, text.Length - offset);
                if (count > 0 && offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]))
                    count--;
                return Task.FromResult(new PureToolResult(call.Id, true, text.Substring(offset, count) +
                    (offset + count < text.Length ? $"\n[recall {first}..{last}，共 {text.Length} 字符，next offset={offset + count}]" : "")));
            });
    }
    private bool TryReadCheckpointId(JsonDocument doc, string key, out string? id, out string? error)
    {
        id = null;
        if (!doc.RootElement.TryGetProperty(key, out var elem) || elem.ValueKind != JsonValueKind.String ||
            elem.GetString() is not { Length: > 0 } raw)
        {
            error = $"缺少必需参数 '{key}'。";
            return false;
        }
        try
        {
            id = OwnedCheckpoint(raw);
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
