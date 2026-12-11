using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private const int WriteFileMaxResultChars = 100 * 1024;
    private const int WriteFileFullInspectBytes = 16 * 1024 * 1024;
    private const int WriteFileSampleBytes = 256 * 1024;
    private const int MaxWriteDiffPreviewChars = 24 * 1024;
    private const int MaxEditableFileBytes = int.MaxValue;
    private static int _codePagesRegistered;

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

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly Primitive WriteFile = new(new(new("write_file",
            "新建、整篇覆盖或追加文件（默认无 BOM UTF-8；已有文件自动沿用原编码、BOM 与 CRLF/LF 行尾并保留符号链接与权限，覆盖时返回 diff）。支持单文件 path/content（可选 append: true）或批量 files（二选一），自动建父目录。已有文件的局部修改优先用 edit_file。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "content": { "type": "string" },
                    "append": { "type": "boolean" },
                    "files": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "path": { "type": "string" },
                                "content": { "type": "string" },
                                "append": { "type": "boolean" }
                            },
                            "required": ["path", "content"]
                        }
                    }
                }
            }
            """), ToolEffect.Write, PathArgument: "path")
    {
        MaxResultChars = WriteFileMaxResultChars,
        CustomClaims = BuildWriteFileClaims,
    },
        static (d, c, t) => d.ExecuteWriteFileAsync(c, t));

    private static IReadOnlyList<ResourceClaim> BuildWriteFileClaims(PureToolCall call, string root)
        => BuildMultiOrSingleWriteClaims(call, root, allowFilesArray: true);

    private static IReadOnlyList<ResourceClaim> BuildMultiOrSingleWriteClaims(PureToolCall call, string root, bool allowFilesArray)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [new("*", ResourceAccess.Barrier)];

            var keys = new HashSet<string>(PathComparer);
            if (allowFilesArray &&
                doc.RootElement.TryGetProperty("files", out var filesElem) &&
                filesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("path", out var pElem) ||
                        pElem.ValueKind != JsonValueKind.String ||
                        pElem.GetString() is not { Length: > 0 } pStr)
                        return [new("*", ResourceAccess.Barrier)];
                    keys.Add(KernelPathResolver.ResolveRealPath(Path.GetFullPath(pStr, root)));
                }
                return keys.Count > 0
                    ? keys.OrderBy(k => k, PathComparer).Select(k => new ResourceClaim(k, ResourceAccess.Write)).ToArray()
                    : [new("*", ResourceAccess.Barrier)];
            }

            if (doc.RootElement.TryGetProperty("path", out var singlePath) &&
                singlePath.ValueKind == JsonValueKind.String &&
                singlePath.GetString() is { Length: > 0 } sp)
            {
                return [new(KernelPathResolver.ResolveRealPath(Path.GetFullPath(sp, root)), ResourceAccess.Write)];
            }
            return [new("*", ResourceAccess.Barrier)];
        }
        catch
        {
            return [new("*", ResourceAccess.Barrier)];
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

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
            if (DetectBomEncoding(bytes) is not null || bytes.AsSpan().Contains((byte)0))
                return null;
            return TryDecodeFallbackCodePage(bytes);
        }
    }

    private static (string Text, Encoding Encoding)? TryDecodeFallbackCodePage(ReadOnlySpan<byte> bytes)
    {
        if (Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var ansiCp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        var candidates = new List<int>(6);
        if (ansiCp is 932 or 949 or 950) candidates.Add(ansiCp);
        candidates.Add(54936); // GB18030（兼容 GBK 且无损覆盖全 Unicode）
        candidates.Add(936);
        if (ansiCp is > 0 and not (65001 or 1200 or 1201 or 12000 or 12001) && !candidates.Contains(ansiCp))
            candidates.Add(ansiCp);
        if (!candidates.Contains(1252))
            candidates.Add(1252);

        foreach (var cp in candidates)
        {
            Encoding strict;
            try
            {
                strict = Encoding.GetEncoding(cp, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch (ArgumentException)
            {
                continue;
            }
            catch (NotSupportedException)
            {
                continue;
            }

            if (strict.IsSingleByte && ContainsSuspiciousControlByte(bytes))
                continue;

            try
            {
                var decoded = strict.GetString(bytes);
                var roundtrip = strict.GetBytes(decoded);
                if (bytes.SequenceEqual(roundtrip))
                    return (decoded, strict);
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    private static bool ContainsSuspiciousControlByte(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or (byte)'\v' or 0x1B))
                return true;
        }
        return false;
    }

    private static bool IsWindowsReservedDeviceName(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return true;
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        return !string.IsNullOrEmpty(stem) && WindowsReservedDeviceNames.Contains(stem);
    }

    private static string? CheckTargetWritableKind(string writeTarget, string displayPath, string verb)
    {
        if (IsWindowsReservedDeviceName(writeTarget))
            return $"'{displayPath}' 指向系统保留设备名，不能{verb}。";
        if (Directory.Exists(writeTarget))
            return $"'{displayPath}' 是目录，不能用{verb}操作。";
        if (File.Exists(writeTarget))
        {
            try
            {
                if (File.GetAttributes(writeTarget).HasFlag(FileAttributes.Device))
                    return $"'{displayPath}' 不是普通文件（设备或特殊句柄），不能{verb}。";
            }
            catch (IOException ex)
            {
                return $"无法检查 '{displayPath}' 属性：{ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"无法检查 '{displayPath}' 属性：{ex.Message}";
            }
        }
        return null;
    }

    // 同进程所有会话共享；按路径字典序加锁以避免多文件并行批写互相死锁。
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

    private sealed class MultiPathLease(List<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (var i = leases.Count - 1; i >= 0; i--)
                leases[i].Dispose();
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

    private static Task<IDisposable> AcquirePathAsync(string target, CancellationToken ct) =>
        AcquirePathsAsync([target], ct);

    private static async Task<IDisposable> AcquirePathsAsync(IEnumerable<string> targets, CancellationToken ct)
    {
        var keys = targets
            .Select(ResolveRealPath)
            .Distinct(PathComparer)
            .OrderBy(p => p, PathComparer)
            .ToArray();

        var leases = new List<IDisposable>(keys.Length);
        try
        {
            foreach (var key in keys)
            {
                PathLock entry;
                lock (PathLocksGate)
                {
                    if (!PathLocks.TryGetValue(key, out entry!)) PathLocks[key] = entry = new PathLock();
                    entry.Users++;
                }
                try
                {
                    await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                    leases.Add(new PathLease(key, entry));
                }
                catch
                {
                    ReleasePathReference(key, entry);
                    throw;
                }
            }
            return new MultiPathLease(leases);
        }
        catch
        {
            for (var i = leases.Count - 1; i >= 0; i--)
                leases[i].Dispose();
            throw;
        }
    }

    private static (byte[] Bytes, Encoding ActualEncoding, bool UpgradedToUtf8) EncodeWithPreamble(
        string content, Encoding encoding, bool includePreamble = true)
    {
        var actualEncoding = encoding;
        var text = content;
        if (includePreamble && encoding.Preamble.Length > 0 && text.StartsWith('\uFEFF'))
            text = text[1..];

        byte[] preamble = includePreamble ? actualEncoding.Preamble.ToArray() : [];
        try
        {
            var bodyCount = actualEncoding.GetByteCount(text);
            var bytes = new byte[preamble.Length + bodyCount];
            if (preamble.Length > 0) preamble.CopyTo(bytes, 0);
            actualEncoding.GetBytes(text, bytes.AsSpan(preamble.Length));
            return (bytes, actualEncoding, false);
        }
        catch (EncoderFallbackException) when (encoding.CodePage != Utf8NoBom.CodePage)
        {
            // 原窄编码无法无损表示新增字符时自动升级为无 BOM UTF-8，避免丢字或变成 '?'。
            var body = content.StartsWith('\uFEFF') ? content[1..] : content;
            return (Utf8NoBom.GetBytes(body), Utf8NoBom, true);
        }
    }

    private static string ResolveWriteTarget(string target)
    {
        var resolved = ResolveRealPath(target);
        try
        {
            var info = new FileInfo(resolved);
            if (info.LinkTarget is not null)
                return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? resolved;
        }
        catch
        {
        }
        return resolved;
    }

    private async Task<WriteCommitOutcome> WriteTextAtomicWithTargetAsync(
        string target, string content, Encoding encoding, bool existedHint, CancellationToken ct)
    {
        var (bytes, actualEncoding, upgradedToUtf8) = EncodeWithPreamble(content, encoding, includePreamble: true);
        await WriteBytesAtomicAsync(target, bytes, existedHint, ct).ConfigureAwait(false);
        return new WriteCommitOutcome(bytes.Length, actualEncoding, upgradedToUtf8);
    }

    private Task WriteAllTextAtomicAsync(string target, string content, Encoding encoding, CancellationToken ct) =>
        WriteTextAtomicWithTargetAsync(target, content, encoding, File.Exists(ResolveWriteTarget(target)), ct);

    private async Task WriteBytesAtomicAsync(string target, byte[] bytes, bool existedHint, CancellationToken ct)
    {
        var writeTarget = ResolveWriteTarget(target);
        if (SecurityEvaluator?.FileAction(target, "write") == Security.SecurityAction.Deny ||
            (!string.Equals(writeTarget, target, PathComparison) &&
             SecurityEvaluator?.FileAction(writeTarget, "write") == Security.SecurityAction.Deny))
            throw new UnauthorizedAccessException("安全策略禁止写入。");

        var writeDir = Path.GetDirectoryName(writeTarget);
        if (!string.IsNullOrEmpty(writeDir) && !Directory.Exists(writeDir))
            Directory.CreateDirectory(writeDir);

        var temp = writeTarget + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            if (existedHint && File.Exists(writeTarget))
            {
                try
                {
                    // File.Replace 在 Windows 下调用 ReplaceFileW，保留原文件 DACL、时间戳与属性，同时不破坏指向它的符号链接。
                    File.Replace(temp, writeTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (Exception ex) when (ex is FileNotFoundException or PlatformNotSupportedException or IOException)
                {
                    File.Move(temp, writeTarget, overwrite: true);
                }
            }
            else
            {
                File.Move(temp, writeTarget, overwrite: true);
            }
            InvalidateWorkspaceIndex();
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed record WriteCommitOutcome(int BytesWritten, Encoding ActualEncoding, bool UpgradedToUtf8);

    private sealed record ExistingFileInspect(
        bool Existed,
        long LengthBytes,
        Encoding Encoding,
        string? LineEnding,
        string? FullText,
        int? PreviousLines,
        bool BinaryOrLargeSkippedDiff);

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

    private static string? DetectMajorityLineEnding(string text)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') crlf++;
            else lf++;
        }
        if (crlf == 0 && lf == 0) return null;
        return crlf >= lf ? "\r\n" : "\n";
    }

    private static async Task<ExistingFileInspect> InspectExistingForWriteAsync(string writeTarget, CancellationToken ct)
    {
        if (!File.Exists(writeTarget))
            return new(false, 0, Utf8NoBom, null, null, null, false);

        var info = new FileInfo(writeTarget);
        if (info.Length == 0)
            return new(true, 0, Utf8NoBom, null, string.Empty, 0, false);

        if (info.Length <= WriteFileFullInspectBytes)
        {
            var (existingBytes, tooLarge) = await ReadFileBytesBoundedAsync(writeTarget, WriteFileFullInspectBytes, ct).ConfigureAwait(false);
            if (!tooLarge && existingBytes is not null)
            {
                if (TryDecodeEditable(existingBytes) is { } decoded)
                {
                    return new(true, existingBytes.Length, decoded.Encoding, DetectMajorityLineEnding(decoded.Text),
                        decoded.Text, CountTextLines(decoded.Text), false);
                }
                return new(true, existingBytes.Length, DetectBomEncoding(existingBytes) ?? Utf8NoBom, null, null, null, true);
            }
        }

        // 大文件：仅采样头部检测 BOM / UTF-8 / 兼容代码页 / CRLF 风格，避免读爆内存也不退化瞎猜。
        var (sampleBytes, _) = await ReadFileBytesBoundedAsync(writeTarget, WriteFileSampleBytes, ct).ConfigureAwait(false);
        sampleBytes ??= [];
        var encoding = DetectBomEncoding(sampleBytes);
        string? eol = null;
        if (encoding is not null)
        {
            try
            {
                var sampleLen = TrimTrailingIncompleteBomChars(sampleBytes, encoding);
                var sampleText = encoding.GetString(sampleBytes, encoding.Preamble.Length, Math.Max(0, sampleLen - encoding.Preamble.Length));
                eol = DetectMajorityLineEnding(sampleText);
            }
            catch
            {
            }
        }
        else if (!sampleBytes.AsSpan().Contains((byte)0))
        {
            var utf8Len = TrimTrailingIncompleteUtf8(sampleBytes);
            var sampleSlice = sampleBytes.AsSpan(0, utf8Len);
            try
            {
                var utf8Sample = Utf8NoBomStrict.GetString(sampleSlice);
                encoding = Utf8NoBom;
                eol = DetectMajorityLineEnding(utf8Sample);
            }
            catch (DecoderFallbackException)
            {
                var fallbackSample = sampleBytes.AsSpan(0, TrimTrailingIncompleteDbcs(sampleBytes));
                if (TryDecodeFallbackCodePage(fallbackSample) is { } fb)
                {
                    encoding = fb.Encoding;
                    eol = DetectMajorityLineEnding(fb.Text);
                }
            }
        }

        return new(true, info.Length, encoding ?? Utf8NoBom, eol, null, null, true);
    }

    private static int TrimTrailingIncompleteUtf8(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.Length;
        if (end == 0) return 0;
        var back = Math.Min(4, end);
        for (var i = 1; i <= back; i++)
        {
            var b = bytes[end - i];
            if (b < 0x80) return end;
            if ((b & 0xC0) == 0xC0)
            {
                var expected = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2;
                return i < expected ? end - i : end;
            }
        }
        return end;
    }

    private static int TrimTrailingIncompleteDbcs(ReadOnlySpan<byte> bytes)
    {
        // 如果采样切片末尾停在高字节且它前面不是成对高字节，退掉最后 1 字节以免把截断双字节字符误判为乱码。
        if (bytes.Length == 0) return 0;
        var trailingHigh = 0;
        for (var i = bytes.Length - 1; i >= 0 && bytes[i] >= 0x80; i--) trailingHigh++;
        return (trailingHigh & 1) == 1 ? bytes.Length - 1 : bytes.Length;
    }

    private static int TrimTrailingIncompleteBomChars(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        if (encoding.CodePage == Utf8Bom.CodePage) return TrimTrailingIncompleteUtf8(bytes);
        if (encoding.CodePage is 1200 or 1201) return bytes.Length & ~1;
        if (encoding.CodePage is 12000 or 12001) return bytes.Length & ~3;
        return bytes.Length;
    }

    private static string ApplyLineEndingConvention(string text, string? targetEol)
    {
        if (targetEol is null || !text.Contains('\n')) return text;
        if (targetEol == "\r\n")
        {
            // 若新内容已是纯 CRLF 则直接保持；否则统一把独立 \n 转成 \r\n。
            return text.Contains('\r') ? text : text.Replace("\n", "\r\n");
        }
        // 原文件明确是 LF（如 .sh / POSIX 文件）且调用方传入 CRLF：规范回 LF 避免污染脚本。
        return text.Replace("\r\n", "\n");
    }

    private static string DescribeEncodingName(Encoding encoding) => encoding.CodePage switch
    {
        65001 when encoding.Preamble.Length > 0 => "UTF-8 BOM",
        65001 => "UTF-8",
        1200 => "UTF-16 LE BOM",
        1201 => "UTF-16 BE BOM",
        12000 => "UTF-32 LE BOM",
        12001 => "UTF-32 BE BOM",
        54936 => "GB18030",
        936 => "GBK",
        1252 => "Windows-1252",
        _ => string.IsNullOrEmpty(encoding.WebName) ? $"CP{encoding.CodePage}" : encoding.WebName,
    };

    private static string FormatConventionsNote(ExistingFileInspect inspect, Encoding actualEncoding, bool upgradedToUtf8, string? appliedEol)
    {
        var notes = new List<string>(3);
        if (upgradedToUtf8)
            notes.Add($"新增字符超出 {DescribeEncodingName(inspect.Encoding)} 范围，已自动转为无 BOM UTF-8");
        else if (inspect.Existed && actualEncoding.CodePage != 65001)
            notes.Add($"保留原 {DescribeEncodingName(actualEncoding)} 编码");
        else if (inspect.Existed && actualEncoding.Preamble.Length > 0)
            notes.Add($"保留原 {DescribeEncodingName(actualEncoding)}");

        if (inspect.Existed && appliedEol is not null)
            notes.Add($"保留原 {(appliedEol == "\r\n" ? "CRLF" : "LF")} 行尾");

        return notes.Count == 0 ? string.Empty : "，" + string.Join("，", notes);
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
        var buffer = new byte[Math.Min(64 * 1024, Math.Max(1, maxBytes))];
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

    private sealed record WriteSpec(string RelPath, string Content, bool Append, string Target, string WriteTarget);

    private async Task<PureToolResult> ExecuteWriteFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

        var hasFiles = doc.RootElement.TryGetProperty("files", out var filesElem) && filesElem.ValueKind != JsonValueKind.Null;
        var hasPath = doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.ValueKind != JsonValueKind.Null;
        var hasContent = doc.RootElement.TryGetProperty("content", out var contentElem) && contentElem.ValueKind != JsonValueKind.Null;

        if (hasFiles && (hasPath || hasContent))
            return new PureToolResult(call.Id, false, "path/content 与 files 不能同时提供，请二选一。");

        var specs = new List<WriteSpec>();
        if (hasFiles)
        {
            if (filesElem.ValueKind != JsonValueKind.Array || filesElem.GetArrayLength() == 0)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");
            var idx = 0;
            foreach (var item in filesElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"files[{idx}] 必须是对象。");
                if (!item.TryGetProperty("path", out var fpElem) || fpElem.ValueKind != JsonValueKind.String ||
                    fpElem.GetString() is not { } fp || string.IsNullOrWhiteSpace(fp))
                    return new PureToolResult(call.Id, false, $"files[{idx}] 缺少必需参数 'path'。");
                if (!item.TryGetProperty("content", out var fcElem) || fcElem.ValueKind != JsonValueKind.String ||
                    fcElem.GetString() is not { } fc)
                    return new PureToolResult(call.Id, false, $"files[{idx}] 缺少必需参数 'content'（字符串）。");
                var appendItem = item.TryGetProperty("append", out var faElem) && faElem.ValueKind == JsonValueKind.True;
                var t = ResolveWritablePath(fp, out var err);
                if (t is null) return new PureToolResult(call.Id, false, $"files[{idx}] {err}");
                specs.Add(new(fp, fc, appendItem, t, ResolveWriteTarget(t)));
                idx++;
            }
        }
        else
        {
            if (!hasPath || pathElem.ValueKind != JsonValueKind.String ||
                pathElem.GetString() is not { } relPath || string.IsNullOrWhiteSpace(relPath))
                return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");
            if (!hasContent || contentElem.ValueKind != JsonValueKind.String || contentElem.GetString() is not { } content)
                return new PureToolResult(call.Id, false, "缺少必需参数 'content'（字符串）。");
            var append = doc.RootElement.TryGetProperty("append", out var appElem) && appElem.ValueKind == JsonValueKind.True;
            var target = ResolveWritablePath(relPath, out var error);
            if (target is null) return new PureToolResult(call.Id, false, error);
            specs.Add(new(relPath, content, append, target, ResolveWriteTarget(target)));
        }

        using var lease = await AcquirePathsAsync(specs.Select(s => s.Target), ct).ConfigureAwait(false);

        // 先对全部目标做类型与权限预检，避免批写半途失败留下半成品。
        foreach (var spec in specs)
        {
            if (CheckTargetWritableKind(spec.WriteTarget, spec.RelPath, "写入") is { } kindError)
                return new PureToolResult(call.Id, false, kindError);
            if (SecurityEvaluator?.FileAction(spec.Target, "write") == Security.SecurityAction.Deny ||
                (!string.Equals(spec.WriteTarget, spec.Target, PathComparison) &&
                 SecurityEvaluator?.FileAction(spec.WriteTarget, "write") == Security.SecurityAction.Deny))
                return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止写入 '{spec.RelPath}'。");
        }

        var reports = new List<string>(specs.Count);
        var perFileDiffBudget = Math.Max(4 * 1024, MaxWriteDiffPreviewChars / Math.Max(1, specs.Count));
        foreach (var spec in specs)
        {
            var singleReport = await ExecuteSingleWriteSpecAsync(spec, perFileDiffBudget, ct).ConfigureAwait(false);
            reports.Add(singleReport);
        }

        if (specs.Count == 1)
            return new PureToolResult(call.Id, true, reports[0]);

        return new PureToolResult(call.Id, true, $"已成功写入 {specs.Count} 个文件：\n" + string.Join("\n\n", reports));
    }

    private async Task<string> ExecuteSingleWriteSpecAsync(WriteSpec spec, int diffBudgetChars, CancellationToken ct)
    {
        var inspect = await InspectExistingForWriteAsync(spec.WriteTarget, ct).ConfigureAwait(false);
        var writeDir = Path.GetDirectoryName(spec.WriteTarget);
        if (!string.IsNullOrEmpty(writeDir) && !Directory.Exists(writeDir))
            Directory.CreateDirectory(writeDir);

        var appliedEol = inspect.Existed ? inspect.LineEnding : null;
        var preparedContent = ApplyLineEndingConvention(spec.Content, appliedEol);

        if (spec.Append)
        {
            var includePreamble = !inspect.Existed || inspect.LengthBytes == 0;
            if (!includePreamble && preparedContent.StartsWith('\uFEFF'))
                preparedContent = preparedContent[1..];

            var (bytes, actualEncoding, upgradedToUtf8) = EncodeWithPreamble(preparedContent, inspect.Encoding, includePreamble);
            if (!includePreamble && upgradedToUtf8)
            {
                // 若原非 UTF-8 文件内容已在内存可解码且新增内容超出窄编码，安全转码整文件为无 BOM UTF-8，避免混合编码损坏。
                if (inspect.FullText is not null)
                {
                    var combined = inspect.FullText + preparedContent;
                    var commit = await WriteTextAtomicWithTargetAsync(spec.Target, combined, Utf8NoBom, inspect.Existed, ct).ConfigureAwait(false);
                    var addedLines = CountTextLines(preparedContent);
                    var conv = FormatConventionsNote(inspect, Utf8NoBom, upgradedToUtf8: true, preparedContent.Contains('\n') ? appliedEol : null);
                    return $"已成功追加文件 '{spec.RelPath}'（原 {inspect.PreviousLines} 行，+{addedLines} 行，整文件共 {commit.BytesWritten} 字节{conv}）。";
                }
            }

            await AppendBytesAsync(spec.Target, spec.WriteTarget, bytes, ct).ConfigureAwait(false);
            var deltaLines = CountTextLines(preparedContent);
            var eolNote = preparedContent.Contains('\n') ? appliedEol : null;
            var convAppend = FormatConventionsNote(inspect, actualEncoding, upgradedToUtf8: false, eolNote);
            var action = !inspect.Existed || inspect.LengthBytes == 0 ? "新建/写入" : "追加";
            return $"已成功{action}文件 '{spec.RelPath}'（{(inspect.Existed ? $"原 {inspect.PreviousLines?.ToString() ?? "未知"} 行，" : "")}+{deltaLines} 行，本次写入 {bytes.Length} 字节{convAppend}）。";
        }

        var outcome = await WriteTextAtomicWithTargetAsync(
            spec.Target, preparedContent, inspect.Encoding, inspect.Existed, ct).ConfigureAwait(false);
        var newLines = CountTextLines(preparedContent);
        var eolForNote = preparedContent.Contains('\n') ? appliedEol : null;
        var convNote = FormatConventionsNote(inspect, outcome.ActualEncoding, outcome.UpgradedToUtf8, eolForNote);

        var summary = !inspect.Existed
            ? $"已成功写入文件 '{spec.RelPath}'（新建，{newLines} 行，{outcome.BytesWritten} 字节）。"
            : inspect.PreviousLines is { } oldLines
                ? $"已成功写入文件 '{spec.RelPath}'（覆盖，原 {oldLines} 行 → {newLines} 行，{outcome.BytesWritten} 字节{convNote}）。"
                : $"已成功写入文件 '{spec.RelPath}'（覆盖，{newLines} 行，{outcome.BytesWritten} 字节{convNote}）。";

        if (!inspect.Existed) return summary;
        if (inspect.BinaryOrLargeSkippedDiff || inspect.FullText is null)
            return summary + (inspect.LengthBytes > WriteFileFullInspectBytes ? "\n（原文件超过 16 MiB，已跳过覆盖 diff 预览）" : "");

        var diffPreview = BuildTextDiffPreview(inspect.FullText, preparedContent, diffBudgetChars, ct);
        return string.IsNullOrEmpty(diffPreview) ? summary : $"{summary}\n{diffPreview}";
    }

    private async Task AppendBytesAsync(string target, string writeTarget, byte[] bytes, CancellationToken ct)
    {
        if (SecurityEvaluator?.FileAction(target, "write") == Security.SecurityAction.Deny ||
            (!string.Equals(writeTarget, target, PathComparison) &&
             SecurityEvaluator?.FileAction(writeTarget, "write") == Security.SecurityAction.Deny))
            throw new UnauthorizedAccessException("安全策略禁止写入。");

        await using var stream = new FileStream(writeTarget, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        InvalidateWorkspaceIndex();
    }
}
