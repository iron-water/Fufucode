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

namespace FuFuCode.Core.Backend;

/// <summary>grep_search 的三种输出形态：content 返回命中行；另两种只汇总文件，省 token。</summary>
internal enum GrepOutputMode { Content, FilesWithMatches, Count }

/// <summary>
/// grep_search 的匹配选项，语义对齐 ripgrep：大小写默认敏感，<c>word</c>/<c>line</c> 约束命中边界，
/// <c>invert</c> 反选，<c>onlyMatching</c> 一行多处时逐处输出。
/// </summary>
internal readonly record struct GrepQuery(string Pattern, bool IgnoreCase, bool Literal, bool Multiline,
    bool Invert = false, bool OnlyMatching = false, bool MatchWord = false, bool MatchWholeLine = false);

/// <summary>
/// 并行预筛结论：<see cref="Known"/> 表示结论可用，<see cref="Scan"/> 表示还需串行 <see cref="GrepSearchPage.Scan"/>；
/// 二进制、超大与非 UTF-8 直接由预筛判定，串行扫描不再重复开文件嗅探。
/// </summary>
internal readonly record struct GrepProbe(bool Known, bool Scan, int Count, bool Binary, bool Oversize, bool NonUtf8,
    long Size)
{
    /// <summary>没有预筛结论（游标续页等串行路径）：Scan 自行嗅探二进制与大小。</summary>
    public static readonly GrepProbe Unknown = default;
    /// <summary>预筛判定为文本且可能命中，需要串行扫描。</summary>
    public static readonly GrepProbe Rescan = new(true, true, 0, false, false, false, 0);
    /// <summary>预筛判定为非 UTF-8：串行扫描用宽松解码继续，并记入跳过说明。</summary>
    public static readonly GrepProbe NonUtf8Text = new(true, true, 0, false, false, true, 0);
    /// <summary>没有命中，跳过。</summary>
    public static readonly GrepProbe Skip = new(true, false, 0, false, false, false, 0);

    public static GrepProbe OfBinary(long size) => new(true, false, 0, true, false, false, size);
    public static GrepProbe OfOversize(long size) => new(true, false, 0, false, true, false, size);
    public static GrepProbe OfAggregate(int count) => new(true, false, count, false, false, false, 0);
}

/// <summary>A single search, shared by indexed, explicit-file and uncached-directory scans.</summary>
internal sealed class GrepSearchPage
{
    internal const long DefaultFileLimit = 5 * 1024 * 1024;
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
    private readonly bool _multiline, _invert, _onlyMatching, _word, _wholeLine;
    private readonly GrepOutputMode _mode;
    private readonly int _maxMatches, _context;
    private readonly long _fileLimit;
    private readonly List<Group> _groups = [];
    private int _matches, _bodyChars, _skippedLargeFiles, _skippedBinaryFiles, _nonUtf8Files;
    private long _skippedBytes, _totalHits;
    private bool _full;
    private readonly bool _resumed;
    private Cursor? _resume, _lastHit;
    public bool Done => BudgetError || _full;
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
    public GrepSearchPage(GrepQuery query, int maxMatches, int context, Cursor? cursor,
        GrepOutputMode mode = GrepOutputMode.Content, long fileLimit = DefaultFileLimit)
    {
        _mode = mode;
        _multiline = query.Multiline;
        _invert = query.Invert;
        _onlyMatching = query.OnlyMatching;
        _word = query.MatchWord;
        _wholeLine = query.MatchWholeLine;
        _fileLimit = fileLimit > 0 ? fileLimit : DefaultFileLimit;
        // 多行模式按整文件匹配：统一换行为 \n，模式里的 \r\n 同样归一。
        _pattern = query.Multiline ? NormalizeNewlines(query.Pattern) : query.Pattern;
        _comparison = query.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!query.Literal && query.Pattern.AsSpan().IndexOfAny(@"\.^$|?*+()[]{}") >= 0)
            _regex = CreateRegex(query.Pattern, query.IgnoreCase, query.Multiline);
        (_maxMatches, _context, _resume) = (maxMatches, context, cursor);
        _resumed = cursor is not null;
    }

    /// <summary>
    /// 先用 NonBacktracking（线性时间，不会灾难性回溯），模式用到它不支持的反向引用、环视等构造时回退到
    /// 回溯引擎 + 5 秒匹配超时。
    /// </summary>
    internal static Regex CreateRegex(string pattern, bool ignoreCase, bool multiline)
    {
        var options = (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant;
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

    public void NoteNonUtf8() => _nonUtf8Files++;

    /// <summary>
    /// 串行扫描一个文件（宽松 UTF-8 解码，非法字节替换）。顺序、预算、游标都只在这里推进。
    /// <paramref name="probe"/> 带预筛结论时不再重复 stat/嗅探二进制。
    /// </summary>
    public void Scan(string path, string relative, CancellationToken ct, in GrepProbe probe)
    {
        ct.ThrowIfCancellationRequested();
        if (Done) return;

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
        if (probe.Known && probe.Count > 0) return; // 聚合结论不该走到这里
        try
        {
            long size;
            if (probe.Known)
            {
                if (probe.Binary) return;
                if (probe.Oversize) return;
                size = probe.Size > 0 ? probe.Size : new FileInfo(path).Length;
            }
            else
            {
                size = new FileInfo(path).Length;
                if (size > _fileLimit) { _skippedLargeFiles++; _skippedBytes += size; return; }
                // 二进制文件（前 8 KiB 含 NUL，且非 UTF-16/32 BOM）与 read_file 同口径跳过：
                // 逐行解码二进制只会产生乱码命中，既浪费预算也误导模型。
                if (IsBinaryFile(path)) { _skippedBinaryFiles++; return; }
            }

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
        var rows = new List<string>(4);
        int number = 0, after = 0;
        int? footerChars = null;
        foreach (var line in File.ReadLines(path))
        {
            ct.ThrowIfCancellationRequested();
            number++;
            if (number == resumeAfter) _resume = null;

            rows.Clear();
            if (!_full && number > resumeAfter) CollectRows(line, rows);

            if (rows.Count > 0)
            {
                // 整行的命中行原子写入：预算不足时不写半行，游标停在上一个已完整输出的行。
                var headerChars = group is null ? relative.Length + 24 : 0;
                footerChars ??= JsonSerializer.Serialize(relative).Length + 256;
                var pending = (1 + (before?.Count ?? 0) + rows.Count + _context) * MaxRowChars;
                if (_bodyChars + headerChars + footerChars.Value + pending > PageChars)
                {
                    if (_matches == 0) { BudgetError = true; return; }
                    _full = true;
                    break;
                }

                if (group is null) _groups.Add(group = new(relative));
                _bodyChars += headerChars + footerChars.Value;
                while (before is not null && before.TryDequeue(out var row))
                    _bodyChars += group.AppendLine(row.Number, false, row.Text);
                foreach (var text in rows) _bodyChars += group.AppendLine(number, true, text);
                group.Matches += rows.Count;
                _lastHit = new Cursor(relative, number);
                _matches += rows.Count;
                _full = _matches >= _maxMatches;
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

    /// <summary>收集当前行要输出的命中行：普通模式一行一处，only_matching 一行逐处，反选输出整行。</summary>
    private void CollectRows(string line, List<string> rows)
    {
        if (_invert)
        {
            if (!TryFind(line, 0, out _, out _)) rows.Add(ContextExcerpt(line));
            return;
        }
        if (!_onlyMatching)
        {
            if (TryFind(line, 0, out var index, out var length)) rows.Add(MatchExcerpt(line, index, length));
            return;
        }
        for (var at = 0; at <= line.Length && TryFind(line, at, out var found, out var foundLength);)
        {
            rows.Add(MatchText(line, found, foundLength));
            at = found + Math.Max(foundLength, 1);
        }
    }

    /// <summary>
    /// 从 <paramref name="startAt"/> 起找第一处满足 word/line 约束的匹配（rg 的 <c>-w</c>/<c>-x</c>）。
    /// </summary>
    private bool TryFind(string line, int startAt, out int index, out int length)
    {
        index = length = 0;
        if (_regex is null)
        {
            var from = startAt;
            while (from + _pattern.Length <= line.Length)
            {
                var at = line.IndexOf(_pattern, from, _comparison);
                if (at < 0) return false;
                if (Accept(line.AsSpan(), at, _pattern.Length)) { index = at; length = _pattern.Length; return true; }
                from = at + 1;
            }
            return false;
        }
        foreach (var match in _regex.EnumerateMatches(line.AsSpan(startAt)))
        {
            var at = startAt + match.Index;
            if (Accept(line.AsSpan(), at, match.Length)) { index = at; length = match.Length; return true; }
        }
        return false;
    }

    private bool Accept(ReadOnlySpan<char> text, int index, int length)
    {
        if (_wholeLine && (index != 0 || length != text.Length)) return false;
        if (!_word) return true;
        if (index > 0 && IsWordChar(text[index - 1])) return false;
        var end = index + length;
        return end >= text.Length || !IsWordChar(text[end]);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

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
    /// 并行预筛：线程安全、无状态，只开一次文件——首个 64 KiB 块同时用于二进制嗅探与内容扫描。
    /// content 模式只允许假阳性（交给 Scan 逐行确认）；聚合模式直接给出精确计数，命中文件不必再读第二遍。
    /// 超大、二进制、读取失败与非 UTF-8 都带回明确结论，串行扫描不再重复嗅探。
    /// </summary>
    public GrepProbe Probe(string path, CancellationToken ct)
    {
        FileStream? stream = null;
        StreamReader? reader = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            var size = stream.Length;
            if (size > _fileLimit) return GrepProbe.OfOversize(size);
            if (IsBinary(stream)) return GrepProbe.OfBinary(size);
            stream.Position = 0;
            reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: true, 64 * 1024,
                leaveOpen: true);
            if (_multiline)
            {
                var text = NormalizeNewlines(reader.ReadToEnd());
                if (!HasMatch(text)) return GrepProbe.Skip;
                if (!Aggregate) return new GrepProbe(true, true, 0, false, false, false, size);
                var count = CountMatches(text, ct);
                return count == 0 ? GrepProbe.Skip : GrepProbe.OfAggregate(count);
            }
            if (!Aggregate)
            {
                if (_regex is null)
                {
                    if (_invert || _onlyMatching || _word || _wholeLine)
                        return HasLineHit(reader, ct) ? new GrepProbe(true, true, 0, false, false, false, size) : GrepProbe.Skip;
                    return ContainsLiteral(reader, ct) ? new GrepProbe(true, true, 0, false, false, false, size) : GrepProbe.Skip;
                }
                return HasLineHit(reader, ct) ? new GrepProbe(true, true, 0, false, false, false, size) : GrepProbe.Skip;
            }
            // 字面量不含换行（非多行模式已拒绝），分块命中必然是某一行的命中：files 模式可直接判定。
            if (_mode == GrepOutputMode.FilesWithMatches && _regex is null && !_invert && !_word && !_wholeLine)
                return ContainsLiteral(reader, ct) ? GrepProbe.OfAggregate(1) : GrepProbe.Skip;
            var lines = CountLines(ReadLines(reader), ct);
            return lines == 0 ? GrepProbe.Skip : GrepProbe.OfAggregate(lines);
        }
        catch (DecoderFallbackException) { return GrepProbe.NonUtf8Text; }
        catch (IOException) { return GrepProbe.Rescan; }
        catch (UnauthorizedAccessException) { return GrepProbe.Rescan; }
        finally
        {
            reader?.Dispose();
            stream?.Dispose();
        }
    }

    private static IEnumerable<string> ReadLines(TextReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>逐行判定是否存在命中（含反选与 word/line 约束）：files 模式首个命中即停。</summary>
    private bool HasLineHit(TextReader reader, CancellationToken ct)
    {
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            var hit = TryFind(line, 0, out _, out _);
            if (_invert ? !hit : hit) return true;
        }
        return false;
    }

    /// <summary>多行模式下用整段文本判定是否命中。</summary>
    private bool HasMatch(string text)
    {
        foreach (var _ in Matches(text)) return true;
        return false;
    }

    /// <summary>聚合模式：files_with_matches 首个命中即停；count 统计命中行数。</summary>
    private int CountLines(IEnumerable<string> lines, CancellationToken ct)
    {
        var count = 0;
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            var hit = TryFind(line, 0, out _, out _);
            if (_invert ? hit : !hit) continue;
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
        var group = new Group(relative) { Matches = count };
        _groups.Add(group);
        _totalHits += count;
        _lastHit = new Cursor(relative, 0);
        _matches++;
        _bodyChars += relative.Length + 16;
        if (_matches >= _maxMatches || _bodyChars > PageChars) _full = true;
    }

    /// <summary>登记预筛判定的跳过统计（二进制 / 超大），不重复开文件。</summary>
    public void NoteSkipped(in GrepProbe probe)
    {
        if (probe.Binary) { _skippedBinaryFiles++; return; }
        if (probe.Oversize) { _skippedLargeFiles++; _skippedBytes += probe.Size; }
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

    /// <summary>流首块（≤8 KiB）含 NUL 且不是 UTF-16/32 BOM 文本即二进制，与 read_file 口径一致。</summary>
    private static bool IsBinary(FileStream stream)
    {
        Span<byte> buffer = stackalloc byte[8192];
        var read = stream.Read(buffer);
        return read > 0 && IsBinaryContent(buffer[..read]);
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
        return read > 0 && IsBinaryContent(buffer[..read]);
    }

    private static bool IsBinaryContent(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return false;
        // UTF-16 LE/BE 与 UTF-8 BOM 都是合法文本，即使后续字节含 NUL。
        if (buffer.Length >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF))) return false;
        if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) return false;
        // UTF-32 BE（00 00 FE FF）不以 UTF-16 BOM 开头，单独识别。
        if (buffer.Length >= 4 && buffer[0] == 0 && buffer[1] == 0 && buffer[2] == 0xFE && buffer[3] == 0xFF) return false;
        return buffer.IndexOf((byte)0) >= 0;
    }

    /// <summary>
    /// 整段文本上满足 word/line 约束的全部匹配（多行模式）；空匹配向前推进一个字符，避免死循环。
    /// </summary>
    private IEnumerable<(int Index, int Length)> Matches(string text)
    {
        if (_regex is null)
        {
            for (var at = text.IndexOf(_pattern, _comparison); at >= 0;
                 at = at + _pattern.Length >= text.Length ? -1 : text.IndexOf(_pattern, at + _pattern.Length, _comparison))
            {
                if (Accept(text.AsSpan(), at, _pattern.Length)) yield return (at, _pattern.Length);
            }
            yield break;
        }
        for (var match = _regex.Match(text); match.Success; match = match.NextMatch())
            if (Accept(text.AsSpan(), match.Index, match.Length)) yield return (match.Index, match.Length);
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

    /// <summary>rg <c>-o</c> 的行文本：只给匹配本身，超长时截断并标记。</summary>
    private static string MatchText(string text, int index, int length) =>
        length <= ExcerptChars ? text.Substring(index, length) : Slice(text, index, ExcerptChars) + "…";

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
        if (_groups.Count == 0) output.Append("未找到匹配项。");
        else
        {
            foreach (var group in _groups)
                output.Append("## ").Append(group.File).Append(" (").Append(group.Matches).Append(" 处命中)\n").Append(group.Body);
        }
        AppendSkipNotes(output);
        if (_full && _lastHit is { } last)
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

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#}GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#}MB",
        _ => $"{Math.Max(1, bytes / 1024)}KB",
    };

    private void AppendSkipNotes(StringBuilder output)
    {
        if (_skippedLargeFiles > 0)
            output.Append($"\n[另有 {_skippedLargeFiles} 个超过 {FormatSize(_fileLimit)} 的文件未参与检索（合计 {FormatSize(_skippedBytes)}）]");
        if (_skippedBinaryFiles > 0)
            output.Append($"\n[另有 {_skippedBinaryFiles} 个二进制文件未参与检索；需要文本内容请用 read_file 确认]");
        if (_nonUtf8Files > 0)
            output.Append($"\n[另有 {_nonUtf8Files} 个文件不是 UTF-8（可能是 GBK），其中的非 ASCII 文本无法匹配；需要时用 run_command 按原编码检索]");
    }
}
