using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Fufucode.Core.Reading;

namespace Fufucode.Fui;

internal sealed record ExtractedInput(
    string Text,
    FileAttachment[] Attachments,
    IReadOnlyList<string> AutoAttachedPaths);

internal sealed record ShellRunResult(
    string Command,
    int ExitCode,
    string Output,
    bool IncludeInContext,
    bool TimedOut,
    string Stdout = "",
    string Stderr = "",
    long DurationMs = 0);

internal static partial class ComposerInputExtractor
{
    private static readonly string[] QueuePrefixes = ["->", "=>"];

    [GeneratedRegex(@"^([\t ]*)(\d+|[A-Za-z]+)([.)])(?=[\t ]|$)")]
    private static partial Regex EnumeratedItemRegex();

    [GeneratedRegex(@"^(?=[MDCLXVI])M{0,3}(?:CM|CD|D?C{0,3})(?:XC|XL|L?X{0,3})(?:IX|IV|V?I{0,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex RomanNumeralRegex();

    internal static bool TryParseShellCommand(string text, out bool includeInContext, out string command)
    {
        includeInContext = false;
        command = "";
        if (string.IsNullOrEmpty(text)) return false;
        if (text.StartsWith("!!", StringComparison.Ordinal))
        {
            command = text[2..].Trim();
            includeInContext = false;
            return command.Length > 0;
        }
        if (text.StartsWith('!') && !text.StartsWith("!=", StringComparison.Ordinal))
        {
            command = text[1..].Trim();
            includeInContext = true;
            return command.Length > 0;
        }
        return false;
    }

    internal static bool TryParseQueueShorthand(string text, out string body)
    {
        body = "";
        foreach (var prefix in QueuePrefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            body = text[prefix.Length..].Trim();
            return body.Length > 0;
        }
        return false;
    }

    internal static IReadOnlyList<string> SplitQueuedMessages(string text)
    {
        var source = text.Trim();
        if (source.Length == 0) return [];
        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var first = ParseEnumeratedItem(lines[0], 0);
        if (first is null) return [source];
        var items = new List<EnumeratedItem> { first };
        for (var i = 1; i < lines.Length; i++)
        {
            var next = ParseEnumeratedItem(lines[i], i);
            if (next is not null && string.Equals(next.Indent, first.Indent, StringComparison.Ordinal))
                items.Add(next);
        }
        if (items.Count < 2 || items.Any(item => item.Punctuation != first.Punctuation) || !IsSequential(items))
            return [source];
        var messages = new List<string>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var start = items[i];
            var endLine = i + 1 < items.Count ? items[i + 1].Line : lines.Length;
            var block = new StringBuilder(start.Content);
            for (var lineIdx = start.Line + 1; lineIdx < endLine; lineIdx++)
                block.Append('\n').Append(lines[lineIdx]);
            var msg = block.ToString().Trim();
            if (msg.Length == 0) return [source];
            messages.Add(msg);
        }
        return messages.Count > 0 ? messages : [source];
    }

    internal static async Task<ExtractedInput> ExtractAsync(string text, IReadOnlyList<FileAttachment> existing,
        ProjectFiles files, string projectRoot, CancellationToken ct)
    {
        var attachments = new List<FileAttachment>(existing);
        var addedPaths = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return new(text, [.. attachments], addedPaths);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rangesToRemove = new List<(int Start, int End)>();

        foreach (var token in ScanTokensOutsideCodeFences(text))
        {
            ct.ThrowIfCancellationRequested();
            if (attachments.Count >= ProjectFiles.MaxAttachments) break;
            if (token.IsDataImage)
            {
                var comma = token.Value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (comma > 5)
                {
                    var mime = token.Value[5..comma];
                    var b64 = token.Value[(comma + 8)..];
                    FileAttachment? inlineImg = null;
                    try { inlineImg = ProjectFiles.CreateDataUriImageAttachment(mime, b64); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException) { }
                    if (inlineImg is not null)
                    {
                        if (!attachments.Any(a => a.MimeType is not null && a.Digest.SequenceEqual(inlineImg.Digest)))
                        {
                            attachments.Add(inlineImg);
                            addedPaths.Add(inlineImg.Path);
                        }
                        rangesToRemove.Add((token.Start, token.End));
                    }
                }
                continue;
            }
            if (token.IsAtMention)
            {
                var rawMention = Unquote(token.Value[1..]);
                if (rawMention.Length == 0) continue;
                var isExternalImage = false;
                string? lineSel = null;
                string? pageSel = null;
                var resolvedPath = rawMention;
                if (SmartPasteRouter.TryResolveLocalReference(rawMention, projectRoot, out var fullResolved,
                        out _, out var lSel, out var pSel))
                {
                    resolvedPath = fullResolved;
                    lineSel = lSel;
                    pageSel = pSel;
                }
                FileAttachment? read;
                if (files.TryGetProjectRelativePath(resolvedPath, out var relPath))
                {
                    // Project-scoped paths (relative or rooted inside projectRoot) MUST go through
                    // ProjectFiles and never fall back to external reads on security denial.
                    read = await TryReadProjectAttachmentAsync(files, relPath, ct, lineSel, pageSel);
                }
                else if (LooksLikeExternalImagePath(resolvedPath))
                {
                    read = await TryReadUserImageFileAsync(resolvedPath, files, ct);
                    isExternalImage = read is not null;
                }
                else if (Path.IsPathRooted(resolvedPath) && (File.Exists(resolvedPath) || Directory.Exists(resolvedPath)))
                {
                    read = await TryReadExternalAttachmentAsync(files, resolvedPath, ct, lineSel, pageSel);
                }
                else
                {
                    read = null;
                }
                if (read is null) continue;
                if (!attachments.Any(a => (a.Path.Equals(read.Path, comparison) && string.Equals(a.Selector, read.Selector, StringComparison.Ordinal)) ||
                                          (a.MimeType is not null && a.Digest.SequenceEqual(read.Digest))))
                {
                    attachments.Add(read);
                    addedPaths.Add(read.Path);
                }
                if (isExternalImage) rangesToRemove.Add((token.Start, token.End));
                continue;
            }
            if (LooksLikeExternalImagePath(token.Value))
            {
                var candidate = Unquote(token.Value);
                if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(candidate, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
                    candidate = fileUri.LocalPath;
                else if (OperatingSystem.IsWindows())
                    candidate = SmartPasteRouter.ConvertWindowsForeignPath(candidate);
                FileAttachment? img = files.TryGetProjectRelativePath(candidate, out var relImagePath)
                    ? await TryReadProjectImageAsync(files, relImagePath, ct)
                    : await TryReadUserImageFileAsync(candidate, files, ct);
                if (img is null) continue;
                if (!attachments.Any(a => a.Path.Equals(img.Path, comparison) ||
                                          (a.MimeType is not null && a.Digest.SequenceEqual(img.Digest))))
                {
                    attachments.Add(img);
                    addedPaths.Add(img.Path);
                }
                rangesToRemove.Add((token.Start, token.End));
            }
        }

        var finalText = RemoveTokenRanges(text, rangesToRemove);
        return new(finalText, [.. attachments], addedPaths);
    }

    internal static bool HasPotentialReference(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var token in ScanTokensOutsideCodeFences(text))
        {
            if (token.IsAtMention || token.IsDataImage || LooksLikeExternalImagePath(token.Value)) return true;
        }
        return false;
    }

    internal static Task<ShellRunResult> ExecuteShellAsync(string workingDirectory, string command,
        bool includeInContext, CancellationToken ct) =>
        ExecuteShellStreamingAsync(workingDirectory, command, includeInContext, null, ct);

    internal static async Task<ShellRunResult> ExecuteShellStreamingAsync(string workingDirectory, string command,
        bool includeInContext, Action<string>? onLine, CancellationToken ct)
    {
        var (exe, args) = ResolveShell(command);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory)
                ? Environment.CurrentDirectory : workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["TERM"] = "dumb";

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        process.Start();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

        async Task<string> ReadStreamAsync(StreamReader reader)
        {
            var sb = new StringBuilder();
            while (true)
            {
                string? line;
                try { line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (line is null) break;
                if (sb.Length < 20_000)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(line);
                }
                onLine?.Invoke(line);
            }
            return sb.ToString();
        }

        var stdoutTask = ReadStreamAsync(process.StandardOutput);
        var stderrTask = ReadStreamAsync(process.StandardError);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        var stdout = "";
        var stderr = "";
        try { stdout = await stdoutTask.ConfigureAwait(false); } catch { }
        try { stderr = await stderrTask.ConfigureAwait(false); } catch { }
        sw.Stop();
        var cleanStdout = stdout.TrimEnd('\r', '\n');
        var cleanStderr = stderr.TrimEnd('\r', '\n');
        if (cleanStdout.Length > 16384)
            cleanStdout = cleanStdout[..16384] + "\n… [输出已截断]";
        if (cleanStderr.Length > 16384)
            cleanStderr = cleanStderr[..16384] + "\n… [输出已截断]";
        var combined = string.IsNullOrEmpty(stderr) ? stdout
            : string.IsNullOrEmpty(stdout) ? stderr
            : stdout.TrimEnd('\r', '\n') + "\n" + stderr;
        if (combined.Length > 16384)
            combined = combined[..16384] + "\n… [输出已截断]";
        return new(command, timedOut ? -1 : process.ExitCode, combined.TrimEnd('\r', '\n'),
            includeInContext, timedOut, cleanStdout, cleanStderr, sw.ElapsedMilliseconds);
    }

    private static (string Exe, string[] Args) ResolveShell(string command)
    {
        if (OperatingSystem.IsWindows())
        {
            var pwsh = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
                .Select(dir => Path.Combine(dir.Trim(), "pwsh.exe"))
                .FirstOrDefault(File.Exists);
            if (pwsh is not null)
                return (pwsh, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command]);
            return ("powershell.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command]);
        }
        return ("/bin/sh", ["-lc", command]);
    }

    private static async Task<FileAttachment?> TryReadProjectAttachmentAsync(ProjectFiles files, string relPath,
        CancellationToken ct, string? lineSelector = null, string? pageSelector = null)
    {
        try { return await files.ReadAttachmentAsync(relPath, ct, lineSelector, pageSelector); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<FileAttachment?> TryReadExternalAttachmentAsync(ProjectFiles files, string fullPath,
        CancellationToken ct, string? lineSelector = null, string? pageSelector = null)
    {
        try { return await files.ReadExternalAttachmentAsync(fullPath, ct, lineSelector, pageSelector); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<FileAttachment?> TryReadProjectImageAsync(ProjectFiles files, string relPath, CancellationToken ct)
    {
        if (ImageFormats.MimeForPath(relPath) is null) return null;
        return await TryReadProjectAttachmentAsync(files, relPath, ct);
    }

    internal static async Task<FileAttachment?> TryReadUserImageFileAsync(string path, ProjectFiles? files, CancellationToken ct)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var mime = ImageFormats.MimeForPath(full);
            if (mime is null || !File.Exists(full)) return null;
            if (files is not null && !files.CanReadExternalFile(full)) return null;
            var info = new FileInfo(full);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length <= 0 ||
                info.Length > ProjectFiles.MaxAttachmentBytes)
                return null;
            var bytes = await File.ReadAllBytesAsync(full, ct);
            if (files is not null && !files.CanReadExternalFile(full)) return null;
            if (!ProjectImage.TryInspect(bytes, mime, out var width, out var height, out var format, out var decoded))
                return null;
            var preview = decoded is not null
                ? ProjectImage.CreatePreview(decoded)
                : ProjectImage.CreatePreview(bytes, mime);
            return new(Path.GetFileName(full), "", SHA256.HashData(bytes), mime, bytes,
                width, height, format, Preview: preview, Payload: bytes,
                Source: FileAttachmentSource.External, ByteCount: bytes.Length,
                Kind: FileAttachmentKind.Image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool LooksLikeExternalImagePath(string token)
    {
        var unquoted = Unquote(token);
        if (unquoted.Length < 5 || unquoted.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            unquoted.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        return ImageFormats.MimeForPath(unquoted) is not null;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }

    private static string RemoveTokenRanges(string text, List<(int Start, int End)> ranges)
    {
        if (ranges.Count == 0) return text;
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var sb = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (var (start, end) in ranges)
        {
            if (start < cursor) continue;
            var trimEnd = start;
            var next = end;
            if (trimEnd > cursor && text[trimEnd - 1] == ' ' && next < text.Length && text[next] == ' ')
                next++;
            sb.Append(text, cursor, trimEnd - cursor);
            cursor = next;
        }
        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString().Trim();
    }

    private readonly record struct InputToken(int Start, int End, string Value, bool IsAtMention, bool IsDataImage = false);

    private static IEnumerable<InputToken> ScanTokensOutsideCodeFences(string text)
    {
        var codeRanges = SmartPasteRouter.FindCodeRanges(text);
        var rangeIdx = 0;
        var i = 0;
        while (i < text.Length)
        {
            while (rangeIdx < codeRanges.Count && codeRanges[rangeIdx].End <= i) rangeIdx++;
            if (rangeIdx < codeRanges.Count && i >= codeRanges[rangeIdx].Start)
            {
                i = codeRanges[rangeIdx].End;
                continue;
            }
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            // Skip isolated <pasted_content id="...">...</pasted_content> blocks so untrusted pasted text
            // does not auto-attach files via @mentions inside pasted logs.
            if (c == '<' && text.AsSpan(i).StartsWith("<pasted_content ", StringComparison.Ordinal))
            {
                var closeTag = text.IndexOf("</pasted_content", i + 16, StringComparison.Ordinal);
                if (closeTag > i)
                {
                    var closeGt = text.IndexOf('>', closeTag);
                    i = closeGt >= 0 ? closeGt + 1 : text.Length;
                    continue;
                }
            }

            if (c is '"' or '\'')
            {
                var start = i;
                var quote = c;
                i++;
                while (i < text.Length && text[i] != quote && text[i] != '\n') i++;
                if (i < text.Length && text[i] == quote) i++;
                yield return new(start, i, text[start..i], IsAtMention: false);
                continue;
            }

            // Support inline data:image/...;base64,... directly in draft text
            if ((c is 'd' or 'D') && text.AsSpan(i).StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('"' or '\'' or ')' or '>' or '）'))
                    i++;
                var tok = text[start..i];
                if (tok.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
                {
                    yield return new(start, i, tok, IsAtMention: false, IsDataImage: true);
                    continue;
                }
            }

            // Support @mention after whitespace, start, CJK characters, or opening/CJK punctuation (excluding emails!)
            if (c == '@' && SmartPasteRouter.CanPrecededAtMention(text, i) &&
                i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
            {
                var start = i++;
                if (i < text.Length && text[i] is '"' or '\'')
                {
                    var q = text[i++];
                    while (i < text.Length && text[i] != q && text[i] != '\n') i++;
                    if (i < text.Length && text[i] == q) i++;
                    yield return new(start, i, text[start..i], IsAtMention: true);
                    continue;
                }
                while (i < text.Length && !char.IsWhiteSpace(text[i]) &&
                       text[i] is not ('`' or '(' or ')' or '[' or ']' or '（' or '）' or '【' or '】' or '《' or '》' or '」' or '，' or '。' or '、' or '；' or '！' or '？'))
                {
                    // Stop right before trailing CJK prose glued onto an ASCII file path if current slice already has an extension.
                    if (SmartPasteRouter.IsCjkOrFullWidth(text[i]) && i > start + 2 &&
                        HasPathExtension(text[(start + 1)..i]))
                        break;
                    i++;
                }
                var trimmedEnd = TrimTrailingPunctuation(text, start + 1, i);
                if (trimmedEnd > start + 1)
                    yield return new(start, trimmedEnd, text[start..trimmedEnd], IsAtMention: true);
                continue;
            }

            // Support unquoted Windows rooted paths (C:\... or C:/...) immediately after CJK/punctuation too!
            if (char.IsAsciiLetter(c) && i + 2 < text.Length && text[i + 1] == ':' && text[i + 2] is '\\' or '/' &&
                (i == 0 || char.IsWhiteSpace(text[i - 1]) || SmartPasteRouter.IsCjkOrFullWidth(text[i - 1]) ||
                 text[i - 1] is '(' or '[' or '<' or '（' or '【' or '《' or '「' or '：' or '，' or ',' or ';'))
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) &&
                       text[i] is not ('"' or '\'' or '`' or ')' or ']' or '>' or '）' or '】' or '》' or '」' or '，' or '。' or '；'))
                {
                    if (SmartPasteRouter.IsCjkOrFullWidth(text[i]) && ImageFormats.MimeForPath(text[start..i]) is not null)
                        break;
                    i++;
                }
                var trimmedEnd = TrimTrailingPunctuation(text, start, i);
                yield return new(start, trimmedEnd, text[start..trimmedEnd], IsAtMention: false);
                continue;
            }

            var prevBoundary = i == 0 || char.IsWhiteSpace(text[i - 1]) ||
                               SmartPasteRouter.IsCjkOrFullWidth(text[i - 1]) ||
                               text[i - 1] is '(' or '[' or '<' or '（' or '【' or '《' or '「';
            var tokStart = i;
            if (SmartPasteRouter.IsCjkOrFullWidth(c))
            {
                // Advance across CJK one char at a time so adjacent '@path' or 'C:\path' is caught cleanly.
                i++;
                continue;
            }
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && !SmartPasteRouter.IsCjkOrFullWidth(text[i]) &&
                   text[i] is not ('`' or '"' or '\'' or '@'))
                i++;
            if (i == tokStart) { i++; continue; }
            if (prevBoundary)
            {
                var trimmedEnd = TrimTrailingPunctuation(text, tokStart, i);
                if (trimmedEnd > tokStart)
                    yield return new(tokStart, trimmedEnd, text[tokStart..trimmedEnd], IsAtMention: false);
            }
        }
    }

    private static bool HasPathExtension(string candidate)
    {
        var basePart = candidate;
        var q = basePart.IndexOfAny(['?', '#']);
        if (q >= 0) basePart = basePart[..q];
        var lastColon = basePart.LastIndexOf(':');
        if (lastColon > 1) basePart = basePart[..lastColon];
        var ext = Path.GetExtension(basePart);
        return ext.Length is >= 2 and <= 10 && ext.Skip(1).All(char.IsAsciiLetterOrDigit);
    }

    private static int TrimTrailingPunctuation(string text, int start, int end) =>
        SmartPasteRouter.TrimTrailingPathPunctuation(text, start, end);

    private sealed record EnumeratedItem(int Line, string Indent, string Marker, string Punctuation, string Content);

    private static EnumeratedItem? ParseEnumeratedItem(string line, int lineIndex)
    {
        var m = EnumeratedItemRegex().Match(line);
        if (!m.Success) return null;
        return new(lineIndex, m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, line[m.Length..].TrimStart());
    }

    private static bool IsSequential(List<EnumeratedItem> items)
    {
        var markers = items.Select(i => i.Marker).ToArray();
        if (markers.All(m => m.All(char.IsDigit)))
            return CheckSeq(markers, s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null);
        var allUpper = markers.All(m => m.All(char.IsUpper));
        var allLower = markers.All(m => m.All(char.IsLower));
        if (!allUpper && !allLower) return false;
        return CheckSeq(markers, DecodeRoman) || CheckSeq(markers, DecodeAlpha);
    }

    private static bool CheckSeq(string[] markers, Func<string, int?> decode)
    {
        var prev = decode(markers[0]);
        if (prev is null) return false;
        for (var i = 1; i < markers.Length; i++)
        {
            var curr = decode(markers[i]);
            if (curr is null || curr != prev + 1) return false;
            prev = curr;
        }
        return true;
    }

    private static int? DecodeRoman(string marker)
    {
        if (!RomanNumeralRegex().IsMatch(marker)) return null;
        var total = 0;
        for (var i = 0; i < marker.Length; i++)
        {
            var v = RomanValue(char.ToUpperInvariant(marker[i]));
            var next = i + 1 < marker.Length ? RomanValue(char.ToUpperInvariant(marker[i + 1])) : 0;
            total += v < next ? -v : v;
        }
        return total;
    }

    private static int RomanValue(char c) => c switch
    {
        'I' => 1, 'V' => 5, 'X' => 10, 'L' => 50, 'C' => 100, 'D' => 500, 'M' => 1000, _ => 0
    };

    private static int? DecodeAlpha(string marker)
    {
        var v = 0;
        foreach (var ch in marker)
        {
            if (!char.IsAsciiLetter(ch)) return null;
            v = checked(v * 26 + char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return v;
    }
}
