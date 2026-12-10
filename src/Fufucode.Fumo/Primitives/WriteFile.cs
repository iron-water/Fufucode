using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private const int WriteFileMaxResultChars = 8 * 1024;
    private const int WriteFileFullInspectBytes = 2 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8NoBomStrict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding Utf8BomStrict = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16LeBom = new(bigEndian: false, byteOrderMark: true);
    private static readonly UnicodeEncoding Utf16LeBomStrict = new(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16BeBom = new(bigEndian: true, byteOrderMark: true);
    private static readonly UnicodeEncoding Utf16BeBomStrict = new(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly UTF32Encoding Utf32LeBom = new(bigEndian: false, byteOrderMark: true);
    private static readonly UTF32Encoding Utf32LeBomStrict = new(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
    private static readonly UTF32Encoding Utf32BeBom = new(bigEndian: true, byteOrderMark: true);
    private static readonly UTF32Encoding Utf32BeBomStrict = new(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);

    private static readonly Primitive WriteFile = new(new(new("write_file",
            "新建或整篇覆盖文件（默认无 BOM UTF-8，覆盖已有文件时沿用原编码与 BOM），自动建父目录。已有文件的局部修改用 edit_file。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "content": { "type": "string" }
                },
                "required": ["path", "content"]
            }
            """), ToolEffect.Write, PathArgument: "path") { MaxResultChars = WriteFileMaxResultChars },
        static (d, c, t) => d.ExecuteWriteFileAsync(c, t));

    private static bool HasWideBom(ReadOnlySpan<byte> bytes) =>
        (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) ||
        (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF) ||
        (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) ||
        (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF);

    private static Encoding? DetectBomEncoding(ReadOnlySpan<byte> bytes)
    {
        // 先检查 4 字节 UTF-32 BOM，避免 UTF-32 LE (FF FE 00 00) 被误判为 UTF-16 LE (FF FE)。
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            return Utf32LeBom;
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return Utf32BeBom;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Utf8Bom;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Utf16LeBom;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Utf16BeBom;
        return null;
    }

    private static (string Text, Encoding Encoding)? TryDecodeEditable(byte[] bytes)
    {
        try
        {
            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
                return (Utf32LeBomStrict.GetString(bytes, 4, bytes.Length - 4), Utf32LeBom);
            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                return (Utf32BeBomStrict.GetString(bytes, 4, bytes.Length - 4), Utf32BeBom);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return (Utf8BomStrict.GetString(bytes, 3, bytes.Length - 3), Utf8Bom);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return (Utf16LeBomStrict.GetString(bytes, 2, bytes.Length - 2), Utf16LeBom);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return (Utf16BeBomStrict.GetString(bytes, 2, bytes.Length - 2), Utf16BeBom);
            if (bytes.AsSpan().Contains((byte)0))
                return null;
            return (Utf8NoBomStrict.GetString(bytes), Utf8NoBom);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// 写盘前守卫（对应 SWE-agent ACI 的 linter）：JSON/JSONC 目标必须是可解析的结构。
    /// 直接把坏 JSON 写进磁盘，会让模型在后续回合拿到一个自己造成的、更难定位的错误；
    /// 在写盘前拒绝并指出行号，成本更低。允许注释与尾随逗号，避免误伤 JSONC 配置。
    /// </summary>
    private static string? ValidateStructuredText(string target, string content)
    {
        if (!target.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            !target.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(content)) return null;
        try
        {
            using var _ = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            return null;
        }
        catch (JsonException error)
        {
            var line = error.LineNumber is { } number ? $"第 {number + 1} 行" : "未知位置";
            return $"写入被拒绝：'{Path.GetFileName(target)}' 的内容不是合法 JSON（{line}）。" +
                   $"请修正后再写盘，原始错误：{error.Message}";
        }
    }

    // 同进程所有会话共享；外部编辑器/进程不参与此锁，原子替换并非跨进程 CAS。
    private static readonly object PathLocksGate = new();
    private static readonly Dictionary<string, PathLock> PathLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class PathLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class PathLease(string path, PathLock entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            // 幂等：重复 Dispose 不能二次 Release 或把引用计数减成负数。
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            entry.Semaphore.Release();
            ReleasePathReference(path, entry);
        }
    }

    private static void ReleasePathReference(string path, PathLock entry)
    {
        lock (PathLocksGate)
        {
            if (--entry.Users != 0) return;
            PathLocks.Remove(path);
            entry.Semaphore.Dispose();
        }
    }

    private static async Task<IDisposable> AcquirePathAsync(string target, CancellationToken ct)
    {
        var path = ResolveRealPath(target);
        PathLock entry;
        lock (PathLocksGate)
        {
            if (!PathLocks.TryGetValue(path, out entry!)) PathLocks[path] = entry = new PathLock();
            entry.Users++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new PathLease(path, entry);
        }
        catch
        {
            ReleasePathReference(path, entry);
            throw;
        }
    }

    private static byte[] EncodeWithPreamble(string content, Encoding encoding)
    {
        var preamble = encoding.Preamble;
        var bodyCount = encoding.GetByteCount(content);
        var bytes = new byte[preamble.Length + bodyCount];
        preamble.CopyTo(bytes);
        encoding.GetBytes(content, bytes.AsSpan(preamble.Length));
        return bytes;
    }

    private async Task WriteAllTextAtomicAsync(string target, string content, Encoding encoding,
        CancellationToken ct)
    {
        if (SecurityEvaluator?.FileAction(target, "write") == Security.SecurityAction.Deny)
            throw new UnauthorizedAccessException("安全策略禁止写入。");
        var bytes = EncodeWithPreamble(content, encoding);
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            InvalidateWorkspaceIndex();
            RecordObservedBytes(target, bytes);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static int CountTextLines(string text)
    {
        if (text.Length == 0) return 0;
        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && i < text.Length - 1) lines++;
        }
        return lines;
    }

    private static async Task<Encoding> SniffExistingEncodingAsync(string target, CancellationToken ct)
    {
        var header = new byte[4];
        await using var stream = new FileStream(target, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 16, useAsync: true);
        var read = await stream.ReadAsync(header, ct).ConfigureAwait(false);
        return DetectBomEncoding(header.AsSpan(0, read)) ?? Utf8NoBom;
    }

    private async Task<PureToolResult> ExecuteWriteFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) ||
            pathElem.ValueKind != JsonValueKind.String ||
            pathElem.GetString() is not { } relPath ||
            string.IsNullOrWhiteSpace(relPath))
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        if (!doc.RootElement.TryGetProperty("content", out var contentElem) ||
            contentElem.ValueKind != JsonValueKind.String || contentElem.GetString() is not { } content)
            return new PureToolResult(call.Id, false, "缺少必需参数 'content'（字符串）。");

        var target = ResolveWritablePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (Directory.Exists(target))
            return new PureToolResult(call.Id, false, $"'{relPath}' 是目录，不能用 write_file 覆盖。");

        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        // 新建文件默认无 BOM UTF-8（避免污染 .sh/.json/.py 等）；覆盖已有文件时沿用原编码与 BOM。
        Encoding encoding = Utf8NoBom;
        var existed = File.Exists(target);
        int? previousLines = null;
        if (existed)
        {
            var info = new FileInfo(target);
            if (info.Length <= WriteFileFullInspectBytes)
            {
                var (existingBytes, tooLarge) = await ReadFileBytesBoundedAsync(target, WriteFileFullInspectBytes, ct).ConfigureAwait(false);
                if (!tooLarge && existingBytes is not null)
                {
                    if (CheckObservationStale(target, relPath, existingBytes, "写入") is { } stale)
                        return new PureToolResult(call.Id, false, stale);
                    if (TryDecodeEditable(existingBytes) is { } decoded)
                    {
                        encoding = decoded.Encoding;
                        previousLines = CountTextLines(decoded.Text);
                    }
                    else
                    {
                        encoding = DetectBomEncoding(existingBytes) ?? Utf8NoBom;
                    }
                }
                else
                {
                    if (await CheckWriteObservationStaleAsync(target, relPath, info.Length, ct).ConfigureAwait(false) is { } stale)
                        return new PureToolResult(call.Id, false, stale);
                    encoding = await SniffExistingEncodingAsync(target, ct).ConfigureAwait(false);
                }
            }
            else
            {
                if (await CheckWriteObservationStaleAsync(target, relPath, info.Length, ct).ConfigureAwait(false) is { } stale)
                    return new PureToolResult(call.Id, false, stale);
                encoding = await SniffExistingEncodingAsync(target, ct).ConfigureAwait(false);
            }
        }

        if (ValidateStructuredText(target, content) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        await WriteAllTextAtomicAsync(target, content, encoding, ct).ConfigureAwait(false);
        var newLines = CountTextLines(content);
        var detail = !existed
            ? $"新建，{newLines} 行，{content.Length} 字符"
            : previousLines is { } oldLines
                ? $"覆盖，原 {oldLines} 行 → {newLines} 行，{content.Length} 字符"
                : $"覆盖，{newLines} 行，{content.Length} 字符";
        return new PureToolResult(call.Id, true, $"已成功写入文件 '{relPath}'（{detail}）。");
    }
}
