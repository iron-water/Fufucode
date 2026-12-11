using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FuFuCode.Core.Security;

namespace FuFuCode.Core.Backend;

/// <summary>单次子代理工具调用统计（类似 Claude Code toolStats）。</summary>
public sealed record SubagentToolStats(int Read, int Search, int Edit, int Command, int Other)
{
    public int Total => Read + Search + Edit + Command + Other;

    public string FormatSummary()
    {
        if (Total == 0) return "0";
        var parts = new List<string>(5);
        if (Read > 0) parts.Add($"read={Read}");
        if (Search > 0) parts.Add($"search={Search}");
        if (Edit > 0) parts.Add($"edit={Edit}");
        if (Command > 0) parts.Add($"cmd={Command}");
        if (Other > 0) parts.Add($"other={Other}");
        return $"{Total} ({string.Join(", ", parts)})";
    }

    public static SubagentToolStats Classify(IEnumerable<SubagentToolTrace> trace)
    {
        int read = 0, search = 0, edit = 0, cmd = 0, other = 0;
        foreach (var step in trace)
        {
            switch (step.Tool)
            {
                case "read_file" or "list_dir": read++; break;
                case "grep_search" or "glob_files": search++; break;
                case "write_file" or "edit_file": edit++; break;
                case "run_command": cmd++; break;
                default: other++; break;
            }
        }
        return new(read, search, edit, cmd, other);
    }
}

/// <summary>不可变子代理结果句柄：正常结果全文直出，超长时分页续读；补丁文件随淘汰或会话释放自动清理。</summary>
internal sealed class SubagentRecord
{
    internal const int InlineReportChars = 16_384;
    internal const int InlinePatchChars = 16_384;
    internal const int DefaultPageChars = 16_000;
    internal const int MaxPageChars = 32_000;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<string, string> _sections;
    private readonly SecurityToolDispatcher? _security;
    private readonly string? _patchPath;
    private readonly string? _patchSha256;
    private readonly object _pinGate = new();
    private int _pins;
    private bool _deleteWhenUnpinned;

    public string Id { get; }
    public string? CandidateBase { get; }
    public string Header { get; }
    public long Size { get; }

    public SubagentRecord(SubagentResult result, SecurityToolDispatcher? security)
    {
        _security = security;
        Id = result.JobId!;
        _patchPath = result.PatchPath;
        _patchSha256 = result.PatchSha256;
        CandidateBase = result.PatchSha256 is not null ? result.BaseHead : null;

        var commands = new StringBuilder();
        var trace = new StringBuilder();
        var commandCount = 0;
        foreach (var step in result.ToolTrace ?? [])
        {
            trace.Append(step.Tool).AppendLine(step.Success ? ": ok" : ": failed");
            if (step.Tool is "read_file" or "list_dir" or "grep_search" or "glob_files")
                trace.AppendLine(step.ArgumentsJson).AppendLine(step.Summary);
            if (step.Tool != "run_command") continue;
            commands.Append('#').Append(++commandCount).Append(step.Success ? " ok " : " failed ")
                .AppendLine(step.ArgumentsJson).AppendLine(step.Summary);
        }

        _sections = new(StringComparer.Ordinal)
        {
            ["report"] = result.Content.Length != 0 ? result.Content : result.Error ?? string.Empty,
            ["commands"] = commands.ToString(),
            ["trace"] = trace.ToString(),
            ["files"] = JsonSerializer.Serialize(result.ChangedFiles ?? [], Json),
        };
        if (result.EvidencePatch is { } patch) _sections["patch"] = patch;

        var label = string.IsNullOrWhiteSpace(result.DisplayName) ? result.AgentName : result.DisplayName;
        var header = new StringBuilder()
            .Append("[子代理 ").Append(label).Append(" · ").Append(result.Workspace.ToWireName());
        if (!string.IsNullOrWhiteSpace(result.Description))
            header.Append(" · ").Append(result.Description);
        var statusLabel = result.Stopped ? "stopped" : !result.Success ? "failed" : result.Truncated ? "incomplete" : "completed";
        header.AppendLine("]")
            .Append("jobId: ").AppendLine(Id)
            .Append("status: ").AppendLine(statusLabel);
        if (result.Turn > 1)
            header.Append("turn: ").AppendLine(result.Turn.ToString());
        if (!string.IsNullOrWhiteSpace(result.ResolvedModel))
            header.Append("model: ").AppendLine(result.ResolvedModel);
        if (result.Truncated)
            header.AppendLine("note: 达到轮次预算上限，结论可能不完整。");
        if (result.SchemaWarning is { Length: > 0 } warn)
            header.Append("schemaWarning: ").AppendLine(warn);
        if (result.ParentWorkspaceDirty && result.Workspace == SubagentWorkspace.Worktree)
            header.AppendLine("note: 父工作区有未提交改动；worktree 基于提交创建，不含这些改动。");
        if (result.BaseHead is { } head)
            header.Append("baseHead: ").AppendLine(head);
        if (result.ChangedFiles is { Count: > 0 } changed)
            header.Append("changedFiles: ").AppendLine(string.Join(", ", changed));
        if (result.PatchPath is { } path)
        {
            header.Append("patchSha256: ").AppendLine(result.PatchSha256)
                .Append("patchPath: ").AppendLine(path);
            if (result.Applied)
                header.AppendLine("applied: true（已通过 git apply --check 并干净合回父工作区）");
            else if (result.ApplyError is { Length: > 0 } applyErr)
                header.Append("applied: false（合回失败：").Append(applyErr).AppendLine("）");
            else
                header.AppendLine("applied: false（候选补丁，未应用、未验收）");
            if (result.EvidencePatch is null)
                header.AppendLine("note: 非 UTF-8 补丁，未生成改写文本；请核对原始补丁文件。");
        }
        else if (result.Workspace == SubagentWorkspace.Worktree && result.ChangedFiles is { Count: 0 })
        {
            header.AppendLine("note: 未产生候选补丁。");
        }

        var stats = result.ToolStats ?? SubagentToolStats.Classify(result.ToolTrace ?? []);
        header.Append("tools: ").Append(stats.FormatSummary());
        if (result.DurationMs is { } ms) header.Append(" · ").Append(ms).Append(" ms");
        if (FormatUsage(result.Usage) is { } usageText) header.Append(" · ").Append(usageText);

        Header = header.ToString();
        Size = Header.Length + _sections.Values.Sum(s => (long)s.Length);
    }

    public PureToolResult Card(string callId, SubagentResult result, int? inlineReportLimit = null, int? inlinePatchLimit = null)
    {
        var reportLimit = inlineReportLimit ?? InlineReportChars;
        var patchLimit = inlinePatchLimit ?? InlinePatchChars;
        var text = new StringBuilder(Header);
        if (result.Error is { Length: > 0 } error)
            text.Append("\nerror: ").Append(SliceInline(callId, error, reportLimit, "report"));
        if (result.Content.Length != 0)
            text.Append("\n\n").Append(SliceInline(callId, result.Content, reportLimit, "report"));
        if (result.EvidencePatch is { Length: > 0 } patch && !result.Applied)
        {
            var safePatch = Filter(callId, patch);
            if (safePatch.Success)
            {
                if (safePatch.Content.Length <= patchLimit)
                {
                    text.Append("\n\n<patch>\n").Append(safePatch.Content.TrimEnd('\r', '\n')).Append("\n</patch>");
                }
                else
                {
                    text.Append($"\n\n[补丁共 {safePatch.Content.Length} 字符，用 action=\"read_result\" jobId=\"{Id}\" section=\"patch\" offset=0 分页读取]");
                }
            }
        }
        return new(callId, result.Success, text.ToString());
    }

    public async Task<IDisposable> PinCandidateAsync(CancellationToken ct)
    {
        lock (_pinGate) _pins++;
        FileStream? stream = null;
        try
        {
            if (_patchPath is null || _patchSha256 is null || !File.Exists(_patchPath) ||
                (File.GetAttributes(_patchPath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("没有可复核的原始补丁文件。");
            stream = File.Open(_patchPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            if (Convert.ToHexStringLower(hash) != _patchSha256)
                throw new IOException("候选补丁的 SHA-256 已改变。");
            return new CandidatePin(this, stream);
        }
        catch
        {
            stream?.Dispose();
            ReleasePin();
            throw;
        }
    }

    public void MarkEvicted()
    {
        string? toDelete = null;
        lock (_pinGate)
        {
            _deleteWhenUnpinned = true;
            if (_pins == 0) toDelete = _patchPath;
        }
        TryDelete(toDelete);
    }

    private void ReleasePin()
    {
        string? toDelete = null;
        lock (_pinGate)
        {
            if (_pins > 0) _pins--;
            if (_pins == 0 && _deleteWhenUnpinned) toDelete = _patchPath;
        }
        TryDelete(toDelete);
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public PureToolResult Page(string callId, JsonElement args)
    {
        var section = args.TryGetProperty("section", out var s)
            ? (s.ValueKind == JsonValueKind.String ? s.GetString() : null)
            : "report";
        if (section is null || !_sections.TryGetValue(section, out var body))
            return new(callId, false, "该任务没有所请求的证据段。");
        var safe = Filter(callId, body);
        if (!safe.Success) return safe;
        var content = safe.Content;
        var offset = 0;
        if (args.TryGetProperty("offset", out var o) && o.ValueKind != JsonValueKind.Null &&
            (o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out offset) ||
             offset < 0 || offset > content.Length ||
             (offset > 0 && offset < content.Length && char.IsSurrogatePair(content, offset - 1))))
            return new(callId, false, "offset 无效；请使用上一页的 nextOffset。");

        var limit = DefaultPageChars;
        if (args.TryGetProperty("limit", out var l) && l.ValueKind != JsonValueKind.Null)
        {
            if (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out var requested) || requested < 1)
                return new(callId, false, "limit 必须是大于 0 的整数。");
            limit = Math.Clamp(requested, 1, MaxPageChars);
        }

        var end = End(content, offset, limit);
        return new(callId, true, JsonSerializer.Serialize(new
        {
            jobId = Id,
            section,
            offset,
            totalChars = content.Length,
            nextOffset = end < content.Length ? end : (int?)null,
            filtered = content != body,
            text = content[offset..end],
        }, Json));
    }

    private PureToolResult Filter(string id, string text)
    {
        var result = new PureToolResult(id, true, text);
        return _security?.FilterOutput(result) ?? result;
    }

    private string SliceInline(string id, string text, int limit, string section)
    {
        var filtered = Filter(id, text);
        var safe = filtered.Content;
        if (!filtered.Success) return safe;
        var end = End(safe, 0, limit);
        return end == safe.Length
            ? safe
            : $"{safe[..end]}\n…[已截断：共 {safe.Length} 字符，用 action=\"read_result\" jobId=\"{Id}\" section=\"{section}\" offset={end} 续读]";
    }

    private static int End(string text, int offset, int length)
    {
        var end = offset + Math.Min(length, text.Length - offset);
        return end < text.Length && end > offset && char.IsSurrogatePair(text, end - 1) ? end - 1 : end;
    }

    private static string? FormatUsage(PureUsage? usage)
    {
        if (usage is null || usage.IsEmpty) return null;
        var parts = new List<string>(4);
        if (usage.InputTokens is { } input) parts.Add($"in={input}");
        if (usage.CacheReadTokens is > 0 and var cached) parts.Add($"cached={cached}");
        if (usage.OutputTokens is { } output) parts.Add($"out={output}");
        if (usage.TotalTokens is { } total) parts.Add($"total={total}");
        return parts.Count == 0 ? null : "tokens " + string.Join(' ', parts);
    }

    private sealed class CandidatePin(SubagentRecord owner, FileStream stream) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            stream.Dispose();
            owner.ReleasePin();
        }
    }
}

internal sealed record SubagentGrant(IReadOnlyDictionary<string, SubagentRecord> Items, SubagentRecord? Basis);

/// <summary>会话私有的近期结果存储：LRU 淘汰自动清理 .patch 文件，Dispose 清空会话临时目录。</summary>
internal sealed class SubagentResultStore : IDisposable
{
    internal const string Unavailable = "结果引用不存在、已过期或未授权给当前代理。";

    private readonly Func<int> _maxRecentProvider;
    private readonly Dictionary<string, SubagentRecord> _recent = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, LinkedListNode<string>> _nodes = new(StringComparer.Ordinal);
    private long _chars;
    private bool _disposed;

    public string ArtifactDirectory { get; }

    public SubagentResultStore(string? artifactDirectory = null, Func<int>? maxRecentProvider = null)
    {
        _maxRecentProvider = maxRecentProvider ?? (static () => SubagentPolicy.DefaultMaxRetainedJobs);
        ArtifactDirectory = string.IsNullOrWhiteSpace(artifactDirectory)
            ? Path.Combine(Path.GetTempPath(), "fufucode-subagent-session-" + Guid.NewGuid().ToString("N")[..12])
            : artifactDirectory;
    }

    public string AllocatePatchPath(string jobId, int turn = 1)
    {
        Directory.CreateDirectory(ArtifactDirectory);
        var suffix = turn <= 1 ? jobId : $"{jobId}-t{turn}";
        return Path.Combine(ArtifactDirectory, $"patch-{suffix}.patch");
    }

    public void Publish(SubagentRecord item)
    {
        List<SubagentRecord>? evicted = null;
        lock (_recent)
        {
            if (_disposed)
            {
                item.MarkEvicted();
                return;
            }
            // 同一 jobId 多轮追问（send）更新最新结果时，替换旧记录并回收未钉住的旧补丁，避免队列重复项。
            if (_recent.Remove(item.Id, out var previous))
            {
                _chars -= previous.Size;
                if (_nodes.Remove(item.Id, out var existingNode))
                    _order.Remove(existingNode);
                (evicted ??= []).Add(previous);
            }
            var maxRecent = Math.Clamp(_maxRecentProvider(), SubagentPolicy.MinMaxRetainedJobs, SubagentPolicy.MaxMaxRetainedJobs);
            var historyChars = Math.Max(8L * 1024 * 1024, (long)maxRecent * 256 * 1024);
            while (_order.First is { } oldest && (_order.Count >= maxRecent || _chars + item.Size > historyChars))
            {
                var oldestId = oldest.Value;
                _order.RemoveFirst();
                _nodes.Remove(oldestId);
                if (_recent.Remove(oldestId, out var old))
                {
                    _chars -= old.Size;
                    (evicted ??= []).Add(old);
                }
            }
            _recent[item.Id] = item;
            _nodes[item.Id] = _order.AddLast(item.Id);
            _chars += item.Size;
        }
        if (evicted is not null)
            foreach (var old in evicted) old.MarkEvicted();
    }

    public SubagentRecord? Find(string id)
    {
        lock (_recent) return _recent.GetValueOrDefault(id);
    }

    public static string? Id(JsonElement args) =>
        args.TryGetProperty("jobId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;

    public SubagentGrant? Bind(JsonElement args, IReadOnlyDictionary<string, SubagentRecord>? inherited)
    {
        var hasRefs = args.TryGetProperty("contextRefs", out var refs) && refs.ValueKind != JsonValueKind.Null;
        var hasBase = args.TryGetProperty("baseRef", out var basis) && basis.ValueKind != JsonValueKind.Null;
        if (!hasRefs && !hasBase) return null;
        if (hasRefs && refs.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("contextRefs 必须是 jobId 数组。");

        var grant = new Dictionary<string, SubagentRecord>(StringComparer.Ordinal);
        SubagentRecord? candidate = null;
        lock (_recent)
        {
            SubagentRecord Add(JsonElement value)
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } id ||
                    (inherited?.GetValueOrDefault(id) ?? _recent.GetValueOrDefault(id)) is not { } item)
                    throw new ArgumentException(Unavailable);
                return grant[id] = item;
            }
            if (hasRefs) foreach (var value in refs.EnumerateArray()) Add(value);
            if (hasBase && (candidate = Add(basis)).CandidateBase is null)
                throw new ArgumentException("baseRef 必须指向含候选补丁的任务。");
        }
        return grant.Count == 0 ? null : new(grant, candidate);
    }

    public void Dispose()
    {
        SubagentRecord[] all;
        lock (_recent)
        {
            if (_disposed) return;
            _disposed = true;
            all = _recent.Values.ToArray();
            _recent.Clear();
            _order.Clear();
            _nodes.Clear();
            _chars = 0;
        }
        foreach (var item in all) item.MarkEvicted();
        try
        {
            if (Directory.Exists(ArtifactDirectory))
                Directory.Delete(ArtifactDirectory, recursive: true);
        }
        catch { }
    }
}
