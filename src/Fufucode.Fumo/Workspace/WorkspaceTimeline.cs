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
        yield return new(new(new("workspace_diff", "比较本会话的两个工作区检查点。",
            """{"type":"object","properties":{"from":{"type":"string"},"to":{"type":"string"}},"required":["from","to"]}"""), ToolEffect.Read),
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson); return new(call.Id, true,
                await history.DiffAsync(Id(doc, "from"), Id(doc, "to"), ct));
            });
        yield return new(new(new("workspace_restore", ShadowGitHistory.RestoreNotice,
            """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""), ToolEffect.Write),
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson); await history.RestoreAsync(Id(doc, "id"), ct);
                return new(call.Id, true, ShadowGitHistory.RestoreNotice);
            });
        yield return new(new(new("recall", "按事件序号闭区间取回原文；长结果用 offset、limit 分页。",
            """{"type":"object","properties":{"from":{"type":"integer"},"to":{"type":"integer"},"offset":{"type":"integer"},"limit":{"type":"integer"}},"required":["from","to"]}"""), ToolEffect.Read),
            (call, ct) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson); var args = doc.RootElement;
                int first = args.GetProperty("from").GetInt32(), last = args.GetProperty("to").GetInt32();
                if (first < 1 || last < first || last > log.Count) throw new ArgumentOutOfRangeException("事件范围无效");
                var events = log.Read(first - 1).Take(last - first + 1);
                var text = string.Join('\n', events.Select(e => $"[{e.Sequence} {e.Kind}] " +
                    (e.Result?.Content ?? (e.Message is { } m ? JsonSerializer.Serialize(m) : JsonSerializer.Serialize(e)))));
                int offset = args.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
                int limit = args.TryGetProperty("limit", out var l) ? Math.Clamp(l.GetInt32(), 1, 32_000) : 16_000;
                if ((uint)offset > text.Length) throw new ArgumentOutOfRangeException("offset");
                int count = Math.Min(limit, text.Length - offset);
                return Task.FromResult(new PureToolResult(call.Id, true, text.Substring(offset, count) +
                    (offset + count < text.Length ? $"\n[recall {first}..{last}，next offset={offset + count}]" : "")));
            });
    }
    private string Id(JsonDocument doc, string key)
    {
        var id = WorkspaceGit.Oid(doc.RootElement.GetProperty(key).GetString() ?? "");
        return log.Read().Any(e => e.Checkpoint == id) ? id : throw new ArgumentException("此检查点不属于本会话。");
    }
}
