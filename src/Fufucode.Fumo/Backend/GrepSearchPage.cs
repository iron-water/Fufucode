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

/// <summary>grep_search 的匹配选项。</summary>
internal readonly record struct GrepQuery(string Pattern, bool CaseSensitive, bool Literal, bool Multiline);

/// <summary>
/// 并行预筛结果：<see cref="Scan"/> 表示交给串行 <see cref="GrepSearchPage.Scan"/>；
/// 聚合模式下预筛已精确计数时 <see cref="Count"/> &gt; 0 且不再扫描；<see cref="NonUtf8"/> 记入跳过说明。
/// </summary>
internal readonly record struct GrepProbe(bool Scan, int Count, bool NonUtf8)
{
    public static readonly GrepProbe None = new(false, 0, false);
    public static readonly GrepProbe Rescan = new(true, 0, false);
}

/// <summary>A single search, shared by indexed, explicit-file and uncached-directory scans.</summary>
internal sealed class GrepSearchPage
{
    private const long FileLimit = 5 * 1024 * 1024;
    private const int ExcerptChars = 512;
    // Leave room below NativeAgentLoop's 64 Ki-character pruning threshold.
    private const int PageChars = 48 * 1024;
    private const int MaxRowChars = ExcerptChars + 64; // excerpt markers, line number and newline
    // 多行匹配单处最多展示的行数；超出部分折叠为一行说明，游标仍指向匹配末行。
    private const int MaxSpanLines = 30;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly string _pattern;
    private readonly StringComparison _comparison;
    private readonly Regex? _regex;
    private readonly bool _multiline;
    private readonly GrepOutputMode _mode;
    private readonly int _maxMatches, _context, _offset;
    private readonly List<Group> _groups = [];
    private int _matches, _bodyChars, _skippedGroups, _skippedLargeFiles, _skippedBinaryFiles, _nonUtf8Files;
    private long _skippedBytes, _totalHits;
    private bool _full;
    private readonly bool _resumed;
    private Cursor? _resume, _lastHit;
    private bool SkipWindow => _offset - _skippedGroups >= _groups.Count;
    public bool Done => BudgetError || (_full && !SkipWindow);
    public bool BudgetError { get; private set; }
    public bool CursorNotReached => _resume is not null;
    private bool Aggregate => _mode != GrepOutputMode.Content;

    /// <summary>续页位置：content 模式为最后一处命中所在行；聚合模式行号为 0，表示"该文件之后"。</summary>
    internal readonly record struct Cursor(string File, int Line)
    {
        public static bool TryParse(string? text, out Cursor cursor)
        {
            cursor = default;
            if (string.IsNullOrEmpty(text)) return false;
            var split = text.IndexOf(':');
            if (split <= 0 || split == text.Length - 1 ||
                !int.TryParse(text.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var line) || line < 0)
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
            Body.Append(number).Append(match ? ": " : "- ").Append(text).Append('\n');
            return Body.Length - start;
        }

        public int AppendNote(string text)
        {
            var start = Body.Length;
            Body.Append("   ").Append(text).Append('\n');
            return Body.Length - start;
        }
    }

    /// <exception cref="ArgumentException">正则无效。</exception>
    public GrepSearchPage(GrepQuery query, int maxMatches, int context, int offset, Cursor? cursor,
        GrepOutputMode mode = GrepOutputMode.Content)
    {
        _mode = mode;
        _multiline = query.Multiline;
        // 多行模式按整文件匹配：统一换行为 \n，模式里的 \r\n 同样归一。
        _pattern = query.Multiline ? NormalizeNewlines(query.Pattern) : query.Pattern;
        _comparison = query.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!query.Literal && query.Pattern.AsSpan().IndexOfAny(@"\.^$|?*+()[]{}") >= 0)
            _regex = CreateRegex(query.Pattern, query.CaseSensitive, query.Multiline);
        (_maxMatches, _context, _offset, _resume) = (maxMatches, context, offset, cursor);
        _resumed = cursor is not null;
    }

    /// <summary>
    /// 先用 NonBacktracking（线性时间，不会灾难性回溯），模式用到它不支持的反向引用、环视等构造时回退到
    /// 回溯引擎 + 5 秒匹配超时。
    /// </summary>
    internal static Regex CreateRegex(string pattern, bool caseSensitive, bool multiline)
    {
        var options = (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant;
        if (multiline) options |= RegexOptions.Multiline | RegexOptions.Singleline;
        try
        {
            return new Regex(pattern, options | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, options, TimeSpan.FromSeconds(5));
        }
    }

    private static string NormalizeNewlines(string text) =>
        text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;

    private void SkipLegacyWindow()
    {
        _skippedGroups += _groups.Count;
        _groups.Clear();
        _matches = _bodyChars = 0;
        _full = false;
        _lastHit = null;
    }

    public void NoteNonUtf8() => _nonUtf8Files++;

    /// <summary>
    /// 串行扫描一个文件（宽松 UTF-8 解码，非法字节替换）。顺序、预算、游标都只在这里推进。
    /// </summary>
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
            if (Aggregate)
            {
                // 聚合游标指向上页最后一个文件：跳过它，从下一个文件继续。
                _resume = null;
                return;
            }
            resumeAfter = cursor.Line;
        }
        try
        {
            var size = new FileInfo(path).Length;
            if (size > FileLimit) { _skippedLargeFiles++; _skippedBytes += size; return; }

            // 二进制文件（前 8 KiB 含 NUL，且非 UTF-16/32 BOM）与 read_file 同口径跳过：
            // 逐行解码二进制只会产生乱码命中，既浪费预算也误导模型。
            if (IsBinaryFile(path)) { _skippedBinaryFiles++; return; }

            if (_multiline)
            {
                var text = NormalizeNewlines(File.ReadAllText(path));
                if (Aggregate) AddAggregate(relative, CountMatches(text, ct));
                else ScanMultilineContent(text, relative, resumeAfter, ct);
                return;
            }
            if (Aggregate) { AddAggregate(relative, CountLines(File.ReadLines(path), ct)); return; }
            ScanLines(path, relative, resumeAfter, ct);
        }
        catch (IOException) { } // file removed/locked during enumeration
        catch (UnauthorizedAccessException) { }
    }

    private void ScanLines(string path, string relative, int resumeAfter, CancellationToken ct)
    {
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

    /// <summary>
    /// 多行 content：每处匹配展示起止行（超过 <see cref="MaxSpanLines"/> 行折叠），起点落在已展示行内的
    /// 后续匹配并入当前展示、不重复计数；游标是最后展示的匹配末行，下一页只取起点在其后的匹配。
    /// </summary>
    private void ScanMultilineContent(string text, string relative, int resumeAfter, CancellationToken ct)
    {
        var starts = LineStarts(text);
        var total = starts.Count;
        if (resumeAfter > total) return; // 游标越过文件末尾：保持未到达，由调用方报错
        if (resumeAfter > 0) _resume = null;

        Group? group = null;
        var emitted = resumeAfter;   // 已展示（或上一页已展示）的最后一行
        var spanEnd = resumeAfter;   // 最后一处匹配的末行
        var afterUntil = 0;          // 待补的尾随上下文终点
        int? footerChars = null;

        void Flush(int until)
        {
            for (var n = emitted + 1; n <= Math.Min(until, afterUntil); n++)
                _bodyChars += group!.AppendLine(n, false, ContextExcerpt(LineText(text, starts, n)));
            emitted = Math.Max(emitted, Math.Min(until, afterUntil));
        }

        foreach (var (index, length) in Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            var start = LineOf(starts, index);
            var end = length == 0 ? start : LineOf(starts, index + length - 1);
            if (end <= resumeAfter || (start <= resumeAfter && group is null)) continue;

            var merge = group is not null && start <= spanEnd;
            if (!merge)
            {
                if (_full) break;
                var headerChars = group is null ? relative.Length + 24 : 0;
                footerChars ??= JsonSerializer.Serialize(relative).Length + 256;
                var rows = 2 * _context + Math.Min(end - start + 1, MaxSpanLines) + 1;
                var reserve = headerChars + footerChars.Value + rows * MaxRowChars;
                if (_bodyChars + reserve > PageChars)
                {
                    if (_matches == 0) { BudgetError = true; return; }
                    _full = true;
                    break;
                }
                _bodyChars += headerChars;
                if (group is null) _groups.Add(group = new(relative));
                Flush(start - 1);
                for (var n = Math.Max(emitted + 1, start - _context); n < start; n++)
                    _bodyChars += group.AppendLine(n, false, ContextExcerpt(LineText(text, starts, n)));
                emitted = Math.Max(emitted, start - 1);
                group.Matches++;
                _full = ++_matches == _maxMatches;
            }

            var first = Math.Max(emitted + 1, start);
            var shownUntil = Math.Min(end, first + MaxSpanLines - 1);
            for (var n = first; n <= shownUntil; n++)
            {
                var line = LineText(text, starts, n);
                var row = n == start && !merge
                    ? MatchExcerpt(line, index - starts[n - 1], Math.Min(length, line.Length - (index - starts[n - 1])))
                    : ContextExcerpt(line);
                _bodyChars += group!.AppendLine(n, true, row);
            }
            if (shownUntil < end)
                _bodyChars += group!.AppendNote($"…[本处匹配延续到第 {end} 行，中间 {end - shownUntil} 行未展示]");
            emitted = Math.Max(emitted, end);
            spanEnd = Math.Max(spanEnd, end);
            afterUntil = Math.Min(total, spanEnd + _context);
            _lastHit = new Cursor(relative, spanEnd);
        }
        if (group is not null) Flush(total);
    }

    /// <summary>
    /// 并行预筛：线程安全、无状态。content 模式只允许假阳性（交给 Scan 逐行确认）；
    /// 聚合模式直接给出精确计数，命中文件不必再读第二遍。超大、二进制、读取失败与非 UTF-8 一律交回 Scan，
    /// 由它按原口径计数或吞掉异常，保证预筛不改变任何输出。
    /// </summary>
    public GrepProbe Probe(string path, CancellationToken ct)
    {
        try
        {
            if (new FileInfo(path).Length > FileLimit || IsBinaryFile(path)) return GrepProbe.Rescan;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: true);
            if (_multiline)
            {
                var text = NormalizeNewlines(reader.ReadToEnd());
                if (!Aggregate) return HasMatch(text) ? GrepProbe.Rescan : GrepProbe.None;
                var count = CountMatches(text, ct);
                return count == 0 ? GrepProbe.None : new(false, count, false);
            }
            if (!Aggregate)
            {
                if (_regex is null) return ContainsLiteral(reader, ct) ? GrepProbe.Rescan : GrepProbe.None;
                while (reader.ReadLine() is { } line)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_regex.IsMatch(line)) return GrepProbe.Rescan;
                }
                return GrepProbe.None;
            }
            // 字面量不含换行（非多行模式已拒绝），分块命中必然是某一行的命中：files 模式可直接判定。
            if (_mode == GrepOutputMode.FilesWithMatches && _regex is null)
                return ContainsLiteral(reader, ct) ? new(false, 1, false) : GrepProbe.None;
            var lines = CountLines(ReadLines(reader), ct);
            return lines == 0 ? GrepProbe.None : new(false, lines, false);
        }
        catch (DecoderFallbackException) { return new(true, 0, true); }
        catch (IOException) { return GrepProbe.Rescan; }
        catch (UnauthorizedAccessException) { return GrepProbe.Rescan; }
    }

    private static IEnumerable<string> ReadLines(TextReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>聚合模式：files_with_matches 首个命中即停；count 统计命中行数。</summary>
    private int CountLines(IEnumerable<string> lines, CancellationToken ct)
    {
        var count = 0;
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            if (!Find(line, out _, out _)) continue;
            count++;
            if (_mode == GrepOutputMode.FilesWithMatches) break;
        }
        return count;
    }

    /// <summary>多行模式计数：匹配处数（files_with_matches 首个即停）。</summary>
    private int CountMatches(string text, CancellationToken ct)
    {
        var count = 0;
        foreach (var _ in Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            count++;
            if (_mode == GrepOutputMode.FilesWithMatches) break;
        }
        return count;
    }

    /// <summary>登记一个聚合条目（纯路径或路径 + 计数）：只占一行预算，受 max_matches 条目数约束。</summary>
    public void AddAggregate(string relative, int count)
    {
        if (count == 0 || Done) return;
        if (_full) SkipLegacyWindow();
        var group = new Group(relative) { Matches = count };
        _groups.Add(group);
        _totalHits += count;
        _lastHit = new Cursor(relative, 0);
        _matches++;
        _bodyChars += relative.Length + 16;
        if (_matches >= _maxMatches || _bodyChars > PageChars) _full = true;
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

    private bool HasMatch(string text) => _regex?.IsMatch(text) ?? text.Contains(_pattern, _comparison);

    /// <summary>整段文本上的全部匹配（多行模式）；空匹配向前推进一个字符，避免死循环。</summary>
    private IEnumerable<(int Index, int Length)> Matches(string text)
    {
        if (_regex is null)
        {
            for (var at = text.IndexOf(_pattern, _comparison); at >= 0;
                 at = at + _pattern.Length >= text.Length ? -1 : text.IndexOf(_pattern, at + _pattern.Length, _comparison))
                yield return (at, _pattern.Length);
            yield break;
        }
        for (var match = _regex.Match(text); match.Success; match = match.NextMatch())
            yield return (match.Index, match.Length);
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var at = text.IndexOf('\n'); at >= 0 && at + 1 < text.Length; at = text.IndexOf('\n', at + 1))
            starts.Add(at + 1);
        return starts;
    }

    private static int LineOf(List<int> starts, int index)
    {
        var found = starts.BinarySearch(index);
        return found >= 0 ? found + 1 : ~found;
    }

    private static string LineText(string text, List<int> starts, int number)
    {
        var start = starts[number - 1];
        var end = number < starts.Count ? starts[number] - 1 : text.Length;
        if (end > start && end == text.Length && text[end - 1] == '\n') end--;
        return text[start..end];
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

    /// <summary>页内按遍历顺序（与 cursor 续页顺序一致）输出。</summary>
    public string Format()
    {
        if (Aggregate) return FormatAggregate();
        var output = new StringBuilder();
        if (_groups.Count == 0 && _skippedGroups == 0) output.Append("未找到匹配项。");
        else if (_offset - _skippedGroups >= _groups.Count)
            output.Append($"[offset {_offset} 超出结果范围；共 {_skippedGroups + _groups.Count} 个命中文件]");
        else
        {
            foreach (var group in _groups.Skip(_offset - _skippedGroups))
                output.Append("## ").Append(group.File).Append(" (").Append(group.Matches).Append(" 处命中)\n").Append(group.Body);
        }
        AppendSkipNotes(output);
        if (_full && !SkipWindow && _lastHit is { } last)
        {
            output.Append('\n');
            output.Append("\n[本页已达命中或输出上限；保持原查询，用 cursor 继续。下一页可能无命中。]\n");
            output.Append("next_cursor: ").Append(JsonSerializer.Serialize(last.Format()));
        }
        return output.ToString().TrimEnd();
    }

    /// <summary>聚合模式输出：files_with_matches 每行一个路径，count 每行 `路径: 命中数`；附总计与续页游标。</summary>
    private string FormatAggregate()
    {
        var output = new StringBuilder();
        if (_groups.Count == 0)
        {
            output.Append("未找到匹配项。");
            AppendSkipNotes(output);
            return output.ToString().TrimEnd();
        }
        foreach (var group in _groups)
        {
            output.Append(group.File);
            if (_mode == GrepOutputMode.Count) output.Append(": ").Append(group.Matches);
            output.Append('\n');
        }
        var unit = _multiline ? "处" : "行";
        output.Append(_full || _resumed ? "\n[本页 " : "\n[共 ").Append(_groups.Count).Append(" 个文件");
        if (_mode == GrepOutputMode.Count) output.Append("，").Append(_totalHits).Append(' ').Append(unit).Append("命中");
        output.Append(']');
        AppendSkipNotes(output);
        if (_full && _lastHit is { } last)
        {
            output.Append("\n\n[本页已达条目上限；保持原查询，用 cursor 继续。下一页可能无命中。]\n");
            output.Append("next_cursor: ").Append(JsonSerializer.Serialize(last.Format()));
        }
        return output.ToString().TrimEnd();
    }

    private void AppendSkipNotes(StringBuilder output)
    {
        if (_skippedLargeFiles > 0)
            output.Append($"\n[另有 {_skippedLargeFiles} 个超过 {FileLimit / (1024 * 1024)}MB 的文件未参与检索（合计 {_skippedBytes / (1024 * 1024)}MB）]");
        if (_skippedBinaryFiles > 0)
            output.Append($"\n[另有 {_skippedBinaryFiles} 个二进制文件未参与检索；需要文本内容请用 read_file 确认]");
        if (_nonUtf8Files > 0)
            output.Append($"\n[另有 {_nonUtf8Files} 个文件不是 UTF-8（可能是 GBK），其中的非 ASCII 文本无法匹配；需要时用 run_command 按原编码检索]");
    }
}
