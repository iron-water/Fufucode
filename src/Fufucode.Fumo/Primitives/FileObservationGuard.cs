using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    internal const int MaxEditableFileBytes = 20 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, string> _observedFiles = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// 启用后，<c>edit_file</c> 拒绝编辑本会话尚未读取/写入或已被外部修改的文件；
    /// <c>write_file</c> 覆盖已有文件时若自上次观察后被外部修改也会拒绝。
    /// 由会话组合根（<c>NativeSessionFactory</c>）默认开启。
    /// </summary>
    public bool EnforceReadBeforeEdit { get; set; }

    /// <summary>记录指定路径当前磁盘内容的 SHA-256 摘要，供编辑前观察守卫校验。</summary>
    public void RecordObservedFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path, _workspaceRoot);
            var real = ResolveRealPath(full);
            if (!File.Exists(real)) return;
            using var stream = new FileStream(real, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024);
            if (stream.Length > MaxEditableFileBytes) return;
            var digest = Convert.ToHexStringLower(SHA256.HashData(stream));
            _observedFiles[real] = digest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    internal void RecordObservedBytes(string target, byte[] bytes)
    {
        try
        {
            _observedFiles[ResolveRealPath(target)] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    /// <summary>清空本会话的文件观察记录（如工作区回退检查点后）。</summary>
    public void ClearObservedFiles() => _observedFiles.Clear();

    /// <summary>根据工具执行结果同步观察表（<c>read_file</c> 登记摘要，<c>workspace(action="restore")</c> 清空）。</summary>
    public void ObserveToolResult(PureToolCall? call, PureToolResult? result)
    {
        if (call is null || result is not { Success: true }) return;
        if (WorkspaceTimeline.IsRestoreCall(call))
        {
            ClearObservedFiles();
            return;
        }
        if (TryExtractObservedPath(call, out var resolved))
            RecordObservedFile(resolved!);
    }

    /// <summary>
    /// 会话恢复/磁盘同步时重放历史已执行的文件读写事件：
    /// 仅当目标文件自该次会话事件之后未被外部修改（磁盘 mtime 不晚于事件时间戳）时恢复已读记录，
    /// 避免每次恢复会话都重复报错“本会话尚未读取”，同时绝不掩盖会话休眠期间的外部篡改。
    /// </summary>
    public void ReplayObservedEvents(IReadOnlyList<KernelEvent> events)
    {
        if (!EnforceReadBeforeEdit || events.Count == 0) return;
        var latest = new Dictionary<string, DateTimeOffset>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var ev in events)
        {
            if (ev.Call is not { } call) continue;
            if (WorkspaceTimeline.IsRestoreCall(call))
            {
                latest.Clear();
                ClearObservedFiles();
                continue;
            }
            if (ev.Kind is not ("result" or "executed") || ev.Result is not { Success: true } || ev.Timestamp is not { } observedAt) continue;
            if (TryExtractObservedPath(call, out var resolved))
            {
                var full = Path.GetFullPath(resolved!, _workspaceRoot);
                var real = ResolveRealPath(full);
                latest[real] = observedAt;
            }
        }
        foreach (var (real, observedAt) in latest)
        {
            try
            {
                var info = new FileInfo(real);
                if (!info.Exists) continue;
                if (info.LastWriteTimeUtc <= observedAt.UtcDateTime.AddSeconds(2))
                    RecordObservedFile(real);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
    }

    private bool TryExtractObservedPath(PureToolCall call, out string? resolved)
    {
        resolved = null;
        if (call.Name is not ("read_file" or "write_file" or "edit_file")) return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("path", out var pathElem) ||
                pathElem.ValueKind != JsonValueKind.String ||
                pathElem.GetString() is not { Length: > 0 } rawPath)
                return false;
            var path = string.Equals(call.Name, "read_file", StringComparison.Ordinal)
                ? SplitReadSelector(rawPath).Path
                : rawPath;
            resolved = ResolveReadablePath(path, _workspaceRoot, out _);
            return resolved is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private string? CheckEditObservationUnread(string target, string relPath)
    {
        if (!EnforceReadBeforeEdit) return null;
        return _observedFiles.ContainsKey(ResolveRealPath(target))
            ? null
            : $"编辑被拒绝：本会话尚未读取 '{relPath}'。请先用 read_file 查看当前内容后再编辑。";
    }

    private string? CheckObservationStale(string target, string relPath, byte[] currentBytes, string verb)
    {
        if (!EnforceReadBeforeEdit) return null;
        if (!_observedFiles.TryGetValue(ResolveRealPath(target), out var expectedHash)) return null;
        var currentHash = Convert.ToHexStringLower(SHA256.HashData(currentBytes));
        return string.Equals(expectedHash, currentHash, StringComparison.Ordinal)
            ? null
            : $"{verb}被拒绝：'{relPath}' 自上次读取/写入后已被外部修改（内容已过期）。请先用 read_file 重新读取最新内容后再{verb}。";
    }

    private async Task<string?> CheckWriteObservationStaleAsync(string target, string relPath, long fileLength, CancellationToken ct)
    {
        if (!EnforceReadBeforeEdit) return null;
        var real = ResolveRealPath(target);
        if (!_observedFiles.TryGetValue(real, out var expectedHash)) return null;
        if (fileLength > MaxEditableFileBytes)
            return $"写入被拒绝：'{relPath}' 自上次读取/写入后已被外部修改（内容已过期）。请先用 read_file 重新读取最新内容后再写入。";
        var (bytes, tooLarge) = await ReadFileBytesBoundedAsync(target, MaxEditableFileBytes, ct).ConfigureAwait(false);
        if (tooLarge || bytes is null)
            return $"写入被拒绝：'{relPath}' 自上次读取/写入后已被外部修改（内容已过期）。请先用 read_file 重新读取最新内容后再写入。";
        var currentHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return string.Equals(expectedHash, currentHash, StringComparison.Ordinal)
            ? null
            : $"写入被拒绝：'{relPath}' 自上次读取/写入后已被外部修改（内容已过期）。请先用 read_file 重新读取最新内容后再写入。";
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadFileBytesBoundedAsync(
        string path, int maxBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        if (stream.CanSeek && stream.Length > maxBytes)
            return (null, true);

        using var ms = stream.CanSeek && stream.Length is > 0 and <= int.MaxValue
            ? new MemoryStream((int)Math.Min(stream.Length, maxBytes))
            : new MemoryStream();
        var buffer = new byte[Math.Min(64 * 1024, maxBytes + 1)];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return (null, true);
            ms.Write(buffer, 0, read);
        }
        return (ms.ToArray(), false);
    }
}
