using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Fufucode.Core.Backend;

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
    private readonly int _maxMatches, _context, _offset;
    private readonly List<Group> _groups = [];
    private int _matches, _bodyChars, _skippedGroups, _skippedLargeFiles;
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

    public GrepSearchPage(string pattern, bool caseSensitive, int maxMatches, int context, int offset, Cursor? cursor)
    {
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
        var output = new StringBuilder();
        if (_groups.Count == 0 && _skippedGroups == 0) output.Append("未找到匹配项。");
        else if (_offset - _skippedGroups >= _groups.Count)
            output.Append($"[offset {_offset} 超出结果范围；共 {_skippedGroups + _groups.Count} 个命中文件]");
        else
        {
            foreach (var group in _groups.OrderByDescending(g => g.Matches).ThenBy(g => g.File, StringComparer.Ordinal).Skip(_offset - _skippedGroups))
                output.Append("## ").Append(group.File).Append(" (").Append(group.Matches).AppendLine(" 处命中)").Append(group.Body);
        }
        if (_skippedLargeFiles > 0)
            output.Append($"\n[另有 {_skippedLargeFiles} 个超过 {FileLimit / (1024 * 1024)}MB 的文件未参与检索（合计 {_skippedBytes / (1024 * 1024)}MB）]");
        if (_full && !SkipWindow && _lastHit is { } last)
        {
            if (_skippedLargeFiles > 0) output.AppendLine();
            output.AppendLine("[本页已达命中或输出上限；保持原查询，用 cursor 继续。下一页可能无命中。]");
            output.Append("next_cursor: ").Append(JsonSerializer.Serialize(last.Format()));
        }
        return output.ToString().TrimEnd();
    }
}
