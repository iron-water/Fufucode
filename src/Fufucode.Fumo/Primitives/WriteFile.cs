using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Fufucode.Core.Diagnostics;
using Fufucode.Core.Shell;
namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive WriteFile = new(new(new("write_file",
            "新建或整篇覆盖文件，自动建父目录。已有文件的局部修改用 edit_file。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "content": { "type": "string" }
                },
                "required": ["path", "content"]
            }
            """), ToolEffect.Write, PathArgument: "path"),
        static (d, c, t) => d.ExecuteWriteFileAsync(c, t));

    private static (string Text, Encoding Encoding)? TryDecodeEditable(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(true, true).GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true));
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), Encoding.Unicode);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), Encoding.BigEndianUnicode);
        try
        {
            return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// 写盘前守卫（对应 SWE-agent ACI 的 linter）：JSON 目标必须是可解析的结构。
    /// 直接把坏 JSON 写进磁盘，会让模型在后续回合拿到一个自己造成的、更难定位的错误；
    /// 在写盘前拒绝并指出行号，成本更低。允许注释与尾随逗号，避免误伤 JSONC 配置。
    /// </summary>
    private static string? ValidateStructuredText(string target, string content)
    {
        if (!target.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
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

    private async Task WriteAllTextAtomicAsync(string target, string content, Encoding encoding,
        CancellationToken ct)
    {
        if (SecurityEvaluator?.FileAction(target, "write") == Security.SecurityAction.Deny)
            throw new UnauthorizedAccessException("安全策略禁止写入。");
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await File.WriteAllTextAsync(temp, content, encoding, ct).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            InvalidateWorkspaceIndex();
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private async Task<PureToolResult> ExecuteWriteFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) || pathElem.GetString() is not { } relPath)
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        if (!doc.RootElement.TryGetProperty("content", out var contentElem) ||
            contentElem.ValueKind != JsonValueKind.String || contentElem.GetString() is not { } content)
            return new PureToolResult(call.Id, false, "缺少必需参数 'content'（字符串）。");

        var target = ResolveSafePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // 覆盖已有文件时沿用其原编码与 BOM，避免把 UTF-16/BOM 文件写成 UTF-8。
        var encoding = Encoding.UTF8;
        if (File.Exists(target))
        {
            var existing = TryDecodeEditable(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false));
            if (existing is { } decoded) encoding = decoded.Encoding;
        }

        if (ValidateStructuredText(target, content) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        FileChangeJournal.Capture(call.Id, target);
        await WriteAllTextAtomicAsync(target, content, encoding, ct).ConfigureAwait(false);
        return new PureToolResult(call.Id, true, $"已成功写入文件 '{relPath}'（{content.Length} 字符）。");
    }
}
