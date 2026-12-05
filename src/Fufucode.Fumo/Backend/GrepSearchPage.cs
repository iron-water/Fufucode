using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Fufucode.Core.Backend;

/// <summary>grep_search 的三种输出形态：content 返回命中行；另两种只汇总文件，省 token。</summary>
internal enum GrepOutputMode { Content, FilesWithMatches, Count }

/// <summary>A single search, shared by indexed, explicit-file and uncached-directory scans.</summary>
internal sealed class GrepSearchPage
{
    private const long FileLimit = 5 * 1024 * 1024;
    private const int ExcerptChars = 512;
    // Leave room below NativeAgentLoop's 64 Ki-character pruning threshold.
    private const int PageChars = 48 * 1024;
    private const int MaxRowChars = ExcerptChars + 64; // excerpt markers, line number and newline
    private readonly string _pattern;
    private readonly StringComparison _comparison;
    private readonly Regex? _regex;
    private readonly GrepOutputMode _mode;
    private readonly int _maxMatches, _context, _offset;
    private readonly List<Group> _groups = [];
    private int _matches, _bodyChars, _skippedGroups, _skippedLargeFiles, _skippedBinaryFiles;
    private long _skippedBytes;
    private bool _full;
    private Cursor? _resume, _lastHit;
    private bool SkipWindow => _offset - _skippedGroups >= _groups.Count;
    public bool Done => BudgetError || (_full && !SkipWindow);
    public bool BudgetError { get; private set; }
    public bool CursorNotReached => _resume is not null;

    internal readonly record struct Cursor(string File, int Line)
    {
        public static bool TryParse(string? text, out Cursor cursor)
        {
            cursor = default;
            if (string.IsNullOrEmpty(text)) return false;
            var split = text.IndexOf(':');
            if (split <= 0 || split == text.Length - 1 ||
                !int.TryParse(text.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var line) || line <= 0)
                return false;
            cursor = new(text[(split + 1)..], line);
            return true;
        }

        public string Format() => FormattableString.Invariant($"{Line}:{File}");
    }

    private sealed class Group(string file)
    {
        public string File { get; } = file;
        public int Matches;
        public readonly StringBuilder Body = new();
        public int AppendLine(int number, bool match, string text)
        {
            var start = Body.Length;
            Body.Append(number).Append(match ? ": " : "- ").AppendLine(text);
            return Body.Length - start;
        }
    }

    public GrepSearchPage(string pattern, bool caseSensitive, int maxMatches, int context, int offset, Cursor? cursor,
        GrepOutputMode mode = GrepOutputMode.Content)
    {
        _mode = mode;
        _pattern = pattern;
        _comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (pattern.AsSpan().IndexOfAny(@"\.^$|?*+()[]{}") >= 0)
            _regex = new Regex(pattern, RegexOptions.Compiled | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromSeconds(5));
        (_maxMatches, _context, _offset, _resume) = (maxMatches, context, offset, cursor);
    }

    private void SkipLegacyWindow()
    {
        _skippedGroups += _groups.Count;
        _groups.Clear();
        _matches = _bodyChars = 0;
        _full = false;
        _lastHit = null;
    }

    public void Scan(string path, string relative, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Done) return;
        if (_full) SkipLegacyWindow();

        // A cursor only selects a position in the normal, filtered traversal. It never opens a path.
        var resumeAfter = 0;
        if (_resume is { } cursor)
        {
            if (!string.Equals(cursor.File, relative, StringComparison.Ordinal)) return;
            resumeAfter = cursor.Line;
        }
        try
        {
            var size = new FileInfo(path).Length;
            if (size > FileLimit) { _skippedLargeFiles++; _skippedBytes += size; return; }

            // 二进制文件（前 8 KiB 含 NUL，且非 UTF-16/32 BOM）与 read_file 同口径跳过：
            // 逐行解码二进制只会产生乱码命中，既浪费预算也误导模型。
            if (IsBinaryFile(path)) { _skippedBinaryFiles++; return; }

            // 聚合模式（files_with_matches / count）不写命中行正文。
            if (_mode != GrepOutputMode.Content) { ScanAggregate(path, relative, resumeAfter, ct); return; }

            Group? group = null;
            Queue<(int Number, string Text)>? before = null;
            int number = 0, after = 0;
            int? footerChars = null;
            foreach (var line in File.ReadLines(path))
            {
                ct.ThrowIfCancellationRequested();
                number++;
                if (number == resumeAfter) _resume = null;

                string? match = null;
                if (!_full && number > resumeAfter && Find(line, out var index, out var length))
                {
                    var headerChars = group is null ? relative.Length + 24 : 0;
                    footerChars ??= JsonSerializer.Serialize(relative).Length + 256;
                    var reserve = headerChars + footerChars.Value + (1 + (before?.Count ?? 0) + _context) * MaxRowChars;
                    if (_bodyChars + reserve > PageChars && group is null && SkipWindow && _matches > 0)
                        SkipLegacyWindow(); // Do not lose the first hit of a new file to a skipped window.
                    if (_bodyChars + reserve <= PageChars)
                    {
                        match = MatchExcerpt(line, index, length);
                        _bodyChars += headerChars;
                    }
                    else if (_matches == 0)
                    {
                        BudgetError = true;
                        return;
                    }
                    else _full = true;
                }

                if (match is not null)
                {
                    if (group is null) _groups.Add(group = new(relative));
                    while (before is not null && before.TryDequeue(out var row))
                        _bodyChars += group.AppendLine(row.Number, false, row.Text);
                    _bodyChars += group.AppendLine(number, true, match);
                    group.Matches++;
                    _lastHit = new Cursor(relative, number);
                    _full = ++_matches == _maxMatches;
                    after = _context;
                }
                else if (after > 0)
                {
                    _bodyChars += group!.AppendLine(number, false, ContextExcerpt(line));
                    after--;
                }
                else if (!_full && _context > 0)
                {
                    before ??= new(_context);
                    if (before.Count == _context) before.Dequeue();
                    before.Enqueue((number, ContextExcerpt(line)));
                }
                // Context after the last hit may contain more hits. Resume at the hit, not here.
                if (_full && after == 0) break;
            }
        }
        catch (IOException) { } // file removed/locked during enumeration
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>聚合模式：files_with_matches 每文件一条（首个命中即停）；count 扫完整个文件累加命中数。</summary>
    private void ScanAggregate(string path, string relative, int resumeAfter, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            Group? group = null;
            var number = 0;
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                number++;
                if (number == resumeAfter) _resume = null;
                if (number <= resumeAfter) continue;
                if (!Find(line, out _, out _)) continue;
                group ??= Register(relative);
                group.Matches++;
                _lastHit = new Cursor(relative, number);
                if (_mode == GrepOutputMode.FilesWithMatches) break;
            }
            if (group is null) return;
            // 一条聚合记录（纯路径或路径 + 计数）只占一行预算，但仍受 max_matches 条目数约束。
            _matches++;
            _bodyChars += relative.Length + 16;
            if (_matches >= _maxMatches || _bodyChars > PageChars) _full = true;
        }
        catch (IOException) { } // file removed/locked during enumeration
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 并行预筛：线程安全、无状态地判断文件是否值得交给 <see cref="Scan"/>。
    /// 只允许假阳性（返回 true 而逐行扫描无命中），不允许假阴性；超大、二进制与读取失败一律交回
    /// <see cref="Scan"/>，由它按原口径计数或吞掉异常，保证预筛不改变任何输出。
    /// </summary>
    public bool MayMatch(string path, CancellationToken ct)
    {
        try
        {
            if (new FileInfo(path).Length > FileLimit || IsBinaryFile(path)) return true;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            if (_regex is null) return ContainsLiteral(reader, ct);
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (_regex.IsMatch(line)) return true;
            }
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>分块字面检索：块间保留 pattern.Length-1 个字符的重叠，跨行命中只会是假阳性。</summary>
    private bool ContainsLiteral(StreamReader reader, CancellationToken ct)
    {
        var keep = _pattern.Length - 1;
        var buffer = ArrayPool<char>.Shared.Rent(Math.Max(64 * 1024, _pattern.Length * 2));
        try
        {
            var filled = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = reader.Read(buffer, filled, buffer.Length - filled);
                if (read == 0) return false;
                filled += read;
                if (new ReadOnlySpan<char>(buffer, 0, filled).IndexOf(_pattern, _comparison) >= 0) return true;
                var tail = Math.Min(keep, filled);
                Array.Copy(buffer, filled - tail, buffer, 0, tail);
                filled = tail;
            }
        }
        finally { ArrayPool<char>.Shared.Return(buffer); }
    }

    private Group Register(string relative)
    {
        var group = new Group(relative);
        _groups.Add(group);
        return group;
    }

    /// <summary>前 8 KiB 含 NUL 字节（且不是 UTF-16/32 BOM 文本）即二进制，与 read_file 口径一致。</summary>
    private static bool IsBinaryFile(string path)
    {
        Span<byte> buffer = stackalloc byte[8192];
        int read;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
            read = stream.Read(buffer);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        if (read == 0) return false;
        // UTF-16 LE/BE 与 UTF-8 BOM 都是合法文本，即使后续字节含 NUL。
        if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF))) return false;
        if (read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) return false;
        // UTF-32 BE（00 00 FE FF）不以 UTF-16 BOM 开头，单独识别。
        if (read >= 4 && buffer[0] == 0 && buffer[1] == 0 && buffer[2] == 0xFE && buffer[3] == 0xFF) return false;
        return buffer[..read].IndexOf((byte)0) >= 0;
    }

    private bool Find(string line, out int index, out int length)
    {
        if (_regex is null)
        {
            index = line.IndexOf(_pattern, _comparison);
            length = _pattern.Length;
            return index >= 0;
        }
        var matches = _regex.EnumerateMatches(line);
        if (matches.MoveNext()) { (index, length) = (matches.Current.Index, matches.Current.Length); return true; }
        index = length = 0;
        return false;
    }

    private static string ContextExcerpt(string text) => text.Length <= ExcerptChars ? text : Slice(text, 0, ExcerptChars) + "…";

    private static string MatchExcerpt(string text, int index, int length)
    {
        if (text.Length <= ExcerptChars) return text;
        if (length > ExcerptChars)
            return Slice(text, index, ExcerptChars / 2) + "…" + Slice(text, index + length - ExcerptChars / 2, ExcerptChars / 2) + " [长匹配已节选]";
        var start = Math.Clamp(index - (ExcerptChars - length) / 2, 0, text.Length - ExcerptChars);
        return (start > 0 ? "…" : "") + Slice(text, start, ExcerptChars) + (start + ExcerptChars < text.Length ? "…" : "");
    }

    private static string Slice(string text, int start, int length)
    {
        var end = start + length;
        if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start--;
        if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end++;
        return text[start..end];
    }

    public string Format()
    {
        if (_mode != GrepOutputMode.Content) return FormatAggregate();
        var output = new StringBuilder();
        if (_groups.Count == 0 && _skippedGroups == 0) output.Append("未找到匹配项。");
        else if (_offset - _skippedGroups >= _groups.Count)
            output.Append($"[offset {_offset} 超出结果范围；共 {_skippedGroups + _groups.Count} 个命中文件]");
        else
        {
            foreach (var group in _groups.OrderByDescending(g => g.Matches).ThenBy(g => g.File, StringComparer.Ordinal).Skip(_offset - _skippedGroups))
                output.Append("## ").Append(group.File).Append(" (").Append(group.Matches).AppendLine(" 处命中)").Append(group.Body);
        }
        AppendSkipNotes(output);
        if (_full && !SkipWindow && _lastHit is { } last)
        {
            if (_skippedLargeFiles > 0 || _skippedBinaryFiles > 0) output.AppendLine();
            output.AppendLine("[本页已达命中或输出上限；保持原查询，用 cursor 继续。下一页可能无命中。]");
            output.Append("next_cursor: ").Append(JsonSerializer.Serialize(last.Format()));
        }
        return output.ToString().TrimEnd();
    }

    /// <summary>聚合模式输出：files_with_matches 每行一个路径，count 每行 `路径: 命中数`。无 cursor。</summary>
    private string FormatAggregate()
    {
        var output = new StringBuilder();
        if (_groups.Count == 0) output.Append("未找到匹配项。");
        else
        {
            foreach (var group in _groups.OrderBy(g => g.File, StringComparer.Ordinal))
            {
                if (_mode == GrepOutputMode.Count)
                    output.Append(group.File).Append(": ").Append(group.Matches).AppendLine();
                else
                    output.AppendLine(group.File);
            }
        }
        AppendSkipNotes(output);
        if (_full)
            output.Append("\n[已达条目预算；请用 glob 或更窄的 path 收窄，或改用 output_mode: content 查看命中行]");
        return output.ToString().TrimEnd();
    }

    private void AppendSkipNotes(StringBuilder output)
    {
        if (_skippedLargeFiles > 0)
            output.Append($"\n[另有 {_skippedLargeFiles} 个超过 {FileLimit / (1024 * 1024)}MB 的文件未参与检索（合计 {_skippedBytes / (1024 * 1024)}MB）]");
        if (_skippedBinaryFiles > 0)
            output.Append($"\n[另有 {_skippedBinaryFiles} 个二进制文件未参与检索；需要文本内容请用 read_file 确认]");
    }
}
