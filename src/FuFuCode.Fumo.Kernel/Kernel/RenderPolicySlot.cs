using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>只在换代时运行候选策略；持久化其结果，回放不再执行插件。</summary>
public sealed class RenderPolicySlot
{
    private IContextRenderer? _active, _pending;
    private bool _explicit;
    private readonly Queue<(long Rounds, long Tokens, decimal? Cost)> _baseline = [];
    private readonly HashSet<IContextRenderer> _rejected = new(ReferenceEqualityComparer.Instance);
    private int _observe;
    private long _since;
    private IReadOnlyList<PureAgentMessage> _fallback = [];
    public void Stage(IContextRenderer? candidate) { _explicit = true; _pending = candidate; if (candidate is not null) _rejected.Remove(candidate); }

    internal IReadOnlyList<PureAgentMessage> AtBoundary(KernelEventLog log, IReadOnlyList<PureAgentMessage> normal, IContextRenderer? provided)
    {
        var candidate = _explicit ? _pending : provided;
        if (candidate is null || _rejected.Contains(candidate)) { _active = null; return normal; }
        try
        {
            var input = JsonSerializer.Deserialize<KernelEvent[]>(JsonSerializer.SerializeToUtf8Bytes(log.Read()))!;
            var render = Task.Run(() => candidate.Render(input).ToArray());
            var view = render.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            if (view.Length == 0 && normal.Count != 0 || view.Any(m => m is null || m.Content is null) || view.Skip(1).Any(m => m.Role == PureAgentRole.System))
                throw new InvalidDataException("候选渲染返回了无效的前缀。");
            var verified = view.ToList(); PureCSharpAgentEngine.RepairToolCallPairing(verified);
            if (!verified.SequenceEqual(view)) throw new InvalidDataException("候选渲染破坏了工具调用配对。");
            if (!ReferenceEquals(candidate, _active)) _observe = 3;
            _active = candidate; _since = log.Count; _fallback = normal.ToArray();
            log.Append(new("renderer-active", Detail: candidate.GetType().FullName));
            return JsonSerializer.Deserialize<PureAgentMessage[]>(JsonSerializer.SerializeToUtf8Bytes(view))!;
        }
        catch (Exception e)
        { _rejected.Add(candidate); _active = null; _observe = 0; log.Append(new("renderer-rejected", Detail: e.Message)); return normal; }
    }
    internal IReadOnlyList<PureAgentMessage>? ObserveTurn(KernelEventLog log, long rounds, IReadOnlyList<PureUsage> usage)
    {
        var tokens = usage.Sum(u => u.TotalTokens ?? (u.InputTokens ?? 0) + (u.OutputTokens ?? 0));
        decimal? cost = usage.Count != 0 && usage.All(u => u.Cost.HasValue) ? usage.Sum(u => u.Cost!.Value) : null;
        if (_active is null)
        { if (_baseline.Count == 5) _baseline.Dequeue(); _baseline.Enqueue((rounds, tokens, cost)); return null; }
        if (_observe-- <= 0 || _baseline.Count == 0) return null;
        var priced = _baseline.Where(x => x.Cost.HasValue).ToArray();
        bool worse = rounds > Math.Max(4, 2 * _baseline.Average(x => x.Rounds)) || tokens > Math.Max(4096, 2 * _baseline.Average(x => x.Tokens)) ||
            cost is > 0 && priced.Length > 0 && cost > 2 * priced.Average(x => x.Cost!.Value);
        return worse ? Rollback(log, "观察期成本或轮数超过阈值。") : null;
    }
    internal IReadOnlyList<PureAgentMessage>? Rollback(KernelEventLog log, string reason)
    {
        if (_active is null) return null;
        _rejected.Add(_active); _active = null; _observe = 0; log.Append(new("renderer-rollback", Detail: reason));
        return _fallback.Concat(ContextRenderer.Transcript(log.Read(_since))).ToArray();
    }
}
