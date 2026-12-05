using System.Text.Json;

namespace Fufucode.Core.Backend;

/// <summary>在真正派发与返回之间拍照，包括命令写盘后失败或被取消的情况。</summary>
public sealed class WorkspaceTimeline(ShadowGitHistory history, KernelEventLog log, bool perRound = false, Action<string>? onRound = null)
{
    private readonly SemaphoreSlim _writes = new(1);
    public ShadowGitHistory History => history;
    public async Task EnsureBaseline(CancellationToken ct)
    {
        if (log.CurrentCheckpoint is not null) return;
        var id = await history.CheckpointAsync(ct).ConfigureAwait(false);
        log.Append(new("baseline") { Checkpoint = id });
    }
    public async Task EndRound(CancellationToken ct) { if (perRound) { var id = await history.CheckpointAsync(ct); log.Append(new("round-checkpoint") { Checkpoint = id }); onRound?.Invoke(id); } }
    public Capability Track(Capability tool) => perRound || !tool.Descriptor.ChangesWorkspace ? tool : tool with
    {
        Execute = async (call, ct) =>
        {
            if (tool.Descriptor.IsReadOnlyCall?.Invoke(call) == true)
                return await tool.Execute(call, ct).ConfigureAwait(false);
            await _writes.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var before = await history.CheckpointAsync(ct).ConfigureAwait(false);
                log.Append(new("before", Call: call) { Checkpoint = before });
                try { return await tool.Execute(call, ct).ConfigureAwait(false); }
                finally
                {
                    var after = await history.CheckpointAsync(CancellationToken.None).ConfigureAwait(false);
                    log.Append(new("checkpoint", Call: call, ExternalEffects: tool.Descriptor.ExternalEffects) { Checkpoint = after });
                }
            }
            finally { _writes.Release(); }
        }
    };

    public IEnumerable<Capability> Tools()
    {
        yield return new(CapabilityDescriptor.Meta(new("workspace_diff", "比较本会话的两个工作区检查点。",
            """{"type":"object","properties":{"from":{"type":"string"},"to":{"type":"string"}},"required":["from","to"]}"""), ToolEffect.Read) with { MaxResultChars = 48 * 1024 },
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return new(call.Id, false, "工具参数必须是 JSON 对象。");
                if (!TryReadCheckpointId(doc, "from", out var fromId, out var fromErr))
                    return new(call.Id, false, fromErr!);
                if (!TryReadCheckpointId(doc, "to", out var toId, out var toErr))
                    return new(call.Id, false, toErr!);
                var diff = await history.DiffAsync(fromId!, toId!, ct).ConfigureAwait(false);
                return new(call.Id, true, string.IsNullOrEmpty(diff) ? "（两个检查点之间无差异）" : diff);
            });
        yield return new(CapabilityDescriptor.Meta(new("workspace_restore", ShadowGitHistory.RestoreNotice,
            """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""), ToolEffect.Write) with { MaxResultChars = 4 * 1024 },
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return new(call.Id, false, "工具参数必须是 JSON 对象。");
                if (!TryReadCheckpointId(doc, "id", out var id, out var err))
                    return new(call.Id, false, err!);
                await history.RestoreAsync(id!, ct).ConfigureAwait(false);
                return new(call.Id, true, ShadowGitHistory.RestoreNotice);
            });
        yield return new(CapabilityDescriptor.Meta(new("recall", "按事件序号闭区间取回原文；长结果用 offset、limit 分页。",
            """{"type":"object","properties":{"from":{"type":"integer"},"to":{"type":"integer"},"offset":{"type":"integer"},"limit":{"type":"integer"}},"required":["from","to"]}"""), ToolEffect.Read) with { MaxResultChars = 48 * 1024 },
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
                var totalEvents = log.Count;
                if (totalEvents == 0)
                    return Task.FromResult(new PureToolResult(call.Id, false, "当前会话尚无事件记录。"));
                if (first < 1 || last < first || last > totalEvents)
                    return Task.FromResult(new PureToolResult(call.Id, false,
                        $"事件范围 {first}..{last} 无效；当前可用范围为 1..{totalEvents}。"));
                var events = log.Read(first - 1).Take(last - first + 1);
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
            var oid = WorkspaceGit.Oid(raw);
            if (!log.Read().Any(e => e.Checkpoint == oid))
            {
                error = $"此检查点不属于本会话：'{raw}'。";
                return false;
            }
            id = oid;
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            error = $"检查点 ID '{raw}' 无效：{ex.Message}";
            return false;
        }
    }
}
