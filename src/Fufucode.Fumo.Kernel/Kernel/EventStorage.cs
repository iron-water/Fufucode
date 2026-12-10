using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fufucode.Core.Backend;

public sealed partial class KernelEventLog
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private string? _file;
    private long _length;
    public Func<string>? RulesStamp { get; set; }
    public long CurrentGeneration { get { lock (_gate) return _events.LastOrDefault()?.Generation ?? 1; } }
    public string? CurrentCheckpoint { get { lock (_gate) return _events.LastOrDefault()?.Checkpoint; } }
    public GenerationFrame? Frame { get { lock (_gate) return _events.FindLast(e => e.Kind is "frame" or "generation")?.Frame; } }
    public SessionSelection? LastSelection { get { lock (_gate) return _events.FindLast(e => e.Selection is not null)?.Selection; } }
    public int Count { get { lock (_gate) return _events.Count; } }
    private string ToolVersion(KernelEvent entry) => entry.Frame is { } f
        ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(f.Tools, Json)))[..16]
        : _events.LastOrDefault()?.ToolsVersion ?? "1";

    public void Bind(string? path)
    {
        if (path is null) return;
        lock (_gate)
        {
            if (_file == Path.GetFullPath(path)) return;
            if (_file is not null || _events.Count != 0) throw new InvalidOperationException("非空日志不能重绑到其他文件。");
            _file = Path.GetFullPath(path);
            Refresh();
        }
    }
    public bool Refresh()
    {
        lock (_gate)
        {
            if (_file is null || !File.Exists(_file)) return false;
            using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length == _length) return false;
            if (stream.Length < _length) throw new InvalidDataException("只追加事件日志被缩短。");
            stream.Position = stream.Length - 1;
            if (stream.ReadByte() != '\n') throw new InvalidDataException("日志末行不完整；保留原件，不追加到残行。");
            stream.Position = _length;
            var additions = Parse(stream, _events.Count);
            _events.AddRange(additions);
            foreach (var entry in additions) foreach (var listener in _listeners) listener.TryWrite(entry);
            _length = stream.Position;
            return true;
        }
    }
    public static List<KernelEvent> Parse(Stream stream, long after = 0)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        List<KernelEvent> result = [];
        while (reader.ReadLine() is { } line)
        {
            var e = JsonSerializer.Deserialize<KernelEvent>(line, Json);
            if (e is null || string.IsNullOrEmpty(e.Kind) || e.Sequence != ++after || e.Generation < 1)
                throw new InvalidDataException("事件日志格式或序号无效；原文件未改动。");
            result.Add(stream is FileStream file ? MapImages(e, image =>
            {
                if (image.FilePath is not { } leaf) return image;
                if (leaf != Path.GetFileName(leaf) || leaf is "." or ".." || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("会话图片引用必须是资产目录内的文件名。");
                return image with { FilePath = Path.Combine(file.Name + ".assets", leaf) };
            }) : e);
        }
        return result;
    }
    private void Persist(KernelEvent entry)
    {
        if (_file is null) return;
        using var span = Diagnostics.PerfTracer.Step("persist.event", "kind", entry.Kind);
        span.Tag("sequence", entry.Sequence);
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        using var stream = new FileStream(_file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        if (stream.Length != _length) throw new IOException("另一客户端已追加事件，请重新读取后再试。");
        stream.Position = _length;
        // 写入前先序列化；磁盘写入失败直接报错，不能假装内存里的事件已经持久化。
        var stored = MapImages(entry, image =>
        {
            if (image.FilePath is not { Length: > 0 } path)
            {
                if (string.IsNullOrEmpty(image.Base64Data)) return image;
                var saved = SessionImageStore.Save(_file, image.Base64Data, image.MimeType);
                if (string.IsNullOrEmpty(saved)) return image;
                return image with { Base64Data = "", FilePath = Path.GetFileName(saved) };
            }
            var folder = _file + ".assets"; var leaf = Path.GetFileName(path);
            var target = Path.Combine(folder, leaf);
            if (!File.Exists(target)) { Directory.CreateDirectory(folder); File.Copy(path, target); }
            return image with { Base64Data = "", FilePath = leaf };
        });
        var bytes = JsonSerializer.SerializeToUtf8Bytes(stored, Json);
        stream.Write(bytes);
        stream.WriteByte((byte)'\n');
        stream.Flush(flushToDisk: true);
        span.Tag("bytes", bytes.Length + 1);
        _length = stream.Position;
    }

    private static KernelEvent MapImages(KernelEvent e, Func<PureImageAttachment, PureImageAttachment> map)
    {
        PureAgentMessage Message(PureAgentMessage m) => m.Images is { Count: > 0 } images ? m with { Images = images.Select(map).ToArray() } : m;
        PureToolResult Result(PureToolResult r) => r.Images is { Count: > 0 } images ? r with { Images = images.Select(map).ToArray() } : r;
        return e with
        {
            Message = e.Message is { } message ? Message(message) : null,
            View = e.View?.Select(Message).ToArray(),
            Result = e.Result is { } result ? Result(result) : null
        };
    }
}

/// <summary>换代记录只决定视图；原始消息、工具原文和已退休的视图仍可按事件序号读取。</summary>
public sealed class ContextRenderer : IContextRenderer
{
    public IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events)
    {
        List<PureAgentMessage> view = [];
        var outcomes = new Dictionary<string, PureToolResult>(StringComparer.Ordinal);
        foreach (var entry in events)
        {
            if (entry.Kind == "result" && entry.Result is { } res)
            {
                var callId = !string.IsNullOrEmpty(entry.Call?.Id) ? entry.Call.Id : res.Id;
                if (!string.IsNullOrEmpty(callId)) outcomes[callId] = res;
            }
            if (entry.Kind == "generation" && entry.View is { } replacement)
                view = replacement.Select(m => AttachToolOutcome(m, outcomes)).ToList();
            if (entry.Kind == "message" && entry.Message is { } message)
                view.Add(AttachToolOutcome(message, outcomes));
        }
        return view;
    }

    public static List<PureAgentMessage> Transcript(IEnumerable<KernelEvent> events)
    {
        var messages = new List<PureAgentMessage>();
        var outcomes = new Dictionary<string, PureToolResult>(StringComparer.Ordinal);
        foreach (var entry in events)
        {
            if (entry.Kind == "result" && entry.Result is { } res)
            {
                var callId = !string.IsNullOrEmpty(entry.Call?.Id) ? entry.Call.Id : res.Id;
                if (!string.IsNullOrEmpty(callId)) outcomes[callId] = res;
            }
            if (entry.Kind == "message" && entry.Message is { } message)
                messages.Add(AttachToolOutcome(message, outcomes));
        }
        return messages;
    }

    private static PureAgentMessage AttachToolOutcome(PureAgentMessage message,
        IReadOnlyDictionary<string, PureToolResult> outcomes)
    {
        if (message.Role != PureAgentRole.Tool || string.IsNullOrEmpty(message.ToolCallId))
            return message;
        if (message.ToolIsError is not null || !outcomes.TryGetValue(message.ToolCallId, out var res))
            return message;
        return message with
        {
            ToolIsError = !res.Success,
            ToolCancelled = res.Cancelled ? true : message.ToolCancelled,
            ToolExitCode = res.ExitCode ?? message.ToolExitCode,
        };
    }
}
