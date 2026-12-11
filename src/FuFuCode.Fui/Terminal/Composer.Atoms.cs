using System.Text;
using FuFuCode.Core.Reading;

namespace FuFuCode.Fui;

internal enum ComposerAtomKind
{
    Paste,
    Image,
    File,
    Document,
    Directory,
    Archive,
    Diff,
    Binary,
    Url
}

internal sealed record ComposerAtom(
    int Id,
    ComposerAtomKind Kind,
    string Token,
    string Expansion,
    int LineCount,
    string? AttachmentPath = null,
    string? DetailLabel = null,
    string? ContentHash = null,
    string? FormatBadge = null,
    string? Selector = null,
    bool WrapAsPastedContent = false,
    bool IsUnavailable = false);

internal sealed record ComposerDraftState(
    string Text,
    int Cursor,
    IReadOnlyDictionary<string, ComposerAtom>? Atoms);

internal sealed partial class Composer
{
    internal const int PasteCollapseLines = 10;
    internal const int PasteCollapseChars = 1000;
    internal const int LargePasteMenuLines = 100;

    private Dictionary<string, ComposerAtom> _atoms = new(StringComparer.Ordinal);
    private readonly List<ComposerDraftState> _historyEntries = [];
    private int _nextAtomId;

    internal IReadOnlyDictionary<string, ComposerAtom> Atoms => _atoms;
    internal bool HasAtoms => _atoms.Count != 0;
    internal int NextAtomIdFloor => _nextAtomId;

    /// <summary>
    /// Advances the session-global monotonic reference counter floor (modeled on OMP's session-refs
    /// tracker) so chip numbers (<c>#1</c>, <c>#2</c>, …) remain unique across turns in a session.
    /// </summary>
    internal void SyncSessionRefFloor(int maxSeenId)
    {
        if (maxSeenId > _nextAtomId) _nextAtomId = maxSeenId;
    }

    internal static int ScanMaxSessionRefId(IEnumerable<TuiLine> history)
    {
        var max = 0;
        foreach (var line in history)
        {
            if (string.IsNullOrEmpty(line.Text)) continue;
            var text = line.Text;
            for (var i = 0; i < text.Length - 1; i++)
            {
                if (text[i] == '#' && char.IsAsciiDigit(text[i + 1]) &&
                    (i == 0 || text[i - 1] == ' ' || text[i - 1] == '['))
                {
                    var end = i + 1;
                    while (end < text.Length && char.IsAsciiDigit(text[end]) && end - i <= 7) end++;
                    if (int.TryParse(text.AsSpan(i + 1, end - i - 1), out var n) && n > max && n < 100_000)
                        max = n;
                    i = end - 1;
                }
                else if (text[i] == '$' && i + 6 < text.Length && text[i + 1] == '$' &&
                         (text.AsSpan(i + 2).StartsWith("IMG", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("ATT", StringComparison.Ordinal)))
                {
                    var start = i + 5;
                    var end = start;
                    while (end < text.Length && char.IsAsciiDigit(text[end]) && end - start <= 6) end++;
                    if (end > start && end + 1 < text.Length && text[end] == '$' && text[end + 1] == '$' &&
                        int.TryParse(text.AsSpan(start, end - start), out var n) && n > max && n < 100_000)
                        max = n;
                }
            }
        }
        return max;
    }

    internal void LoadInitialHistory(IEnumerable<string> items)
    {
        foreach (var raw in items)
        {
            var clean = TerminalText.Clean(raw, 0, out _, expandTabs: false);
            if (string.IsNullOrWhiteSpace(clean)) continue;
            if (_history.Count != 0 && _history[^1] == clean) continue;
            if (_history.Count == 100)
            {
                _history.RemoveAt(0);
                if (_historyEntries.Count > 0) _historyEntries.RemoveAt(0);
            }
            _history.Add(clean);
            _historyEntries.Add(new(clean, clean.Length, null));
        }
        _historyIndex = _history.Count;
    }

    internal void LoadInitialStructuredHistory(IEnumerable<(string ExpandedText, ComposerDraftState? Draft)> items)
    {
        foreach (var (raw, draft) in items)
        {
            var clean = TerminalText.Clean(raw, 0, out _, expandTabs: false);
            if (string.IsNullOrWhiteSpace(clean)) continue;
            if (_history.Count != 0 && _history[^1] == clean) continue;
            if (_history.Count == 100)
            {
                _history.RemoveAt(0);
                if (_historyEntries.Count > 0) _historyEntries.RemoveAt(0);
            }
            _history.Add(clean);
            _historyEntries.Add(draft is not null
                ? new(draft.Text, Math.Clamp(draft.Cursor, 0, draft.Text.Length), CloneAtoms(draft.Atoms))
                : new(clean, clean.Length, null));
            if (draft?.Atoms is { Count: > 0 } loadedAtoms)
            {
                foreach (var atom in loadedAtoms.Values)
                    if (atom.Id > _nextAtomId) _nextAtomId = atom.Id;
            }
        }
        _historyIndex = _history.Count;
    }

    internal PromptDocument BuildPromptDocument(int largePasteLines = LargePasteMenuLines) =>
        PromptDocument.FromDraft(Text, _atoms, largePasteLines);

    internal ComposerDraftState ExportDraft() =>
        new(Text, Cursor, CloneAtoms(_atoms));

    internal void ImportDraft(ComposerDraftState draft)
    {
        Set(draft.Text, draft.Cursor, CloneAtoms(draft.Atoms));
        Cursor = SnapAtomCursor(Ceiling(Cursor));
        _selectionAnchor = Cursor;
        _historyIndex = _history.Count;
        _unfinished = ("", 0);
        _unfinishedAtoms = null;
        _undo.Clear();
        _redo.Clear();
        BreakEditGroup();
    }

    internal ComposerDraftState? FindHistoryDraft(string expandedText)
    {
        for (var i = _history.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(_history[i], expandedText, StringComparison.Ordinal)) continue;
            if (i < _historyEntries.Count)
                return new(_historyEntries[i].Text, _historyEntries[i].Cursor, CloneAtoms(_historyEntries[i].Atoms));
            return new(_history[i], _history[i].Length, null);
        }
        return null;
    }

    internal void InsertPastedText(string text, out ComposerAtom? foldedAtom,
        PasteCacheStore? pasteCache = null, string? formatBadge = null)
    {
        foldedAtom = null;
        if (text.Length == 0) return;
        var normalized = NormalizeNewlines(text);
        var lines = CountLines(normalized);
        if (lines > PasteCollapseLines || normalized.Length > PasteCollapseChars)
        {
            BeginCommand();
            var id = ++_nextAtomId;
            var badge = string.IsNullOrWhiteSpace(formatBadge) ? SmartPasteRouter.DetectPasteFormat(normalized) : formatBadge;
            var badgeSuffix = badge is not ("文本" or "URL") ? $" · {badge}" : "";
            var token = lines > PasteCollapseLines
                ? $"[📄 #{id} · {lines}行{badgeSuffix}]"
                : $"[📄 #{id} · {normalized.Length}字{badgeSuffix}]";
            var contentHash = pasteCache is not null
                ? pasteCache.Store(normalized)
                : PasteCacheStore.ComputeHash(normalized);
            foldedAtom = new(id, ComposerAtomKind.Paste, token, normalized, lines,
                DetailLabel: $"{lines} 行 · {normalized.Length} 字",
                ContentHash: contentHash,
                FormatBadge: badge);
            _atoms[token] = foldedAtom;
            InsertValue(token);
            return;
        }
        BeginTyped(literal: true);
        InsertValue(normalized);
    }

    internal ComposerAtom InsertAttachmentAtom(ComposerAtomKind kind, string fileName, string attachmentPath,
        string expansion, string? detailLabel = null, string? selector = null, string? formatBadge = null,
        string? contentHash = null, bool appendTrailingSpace = true)
    {
        BeginCommand();
        var id = ++_nextAtomId;
        var cleanName = TerminalText.SingleLine(fileName);
        if (cleanName.Length == 0) cleanName = kind == ComposerAtomKind.Directory ? "目录" : "文件";
        var shortName = TerminalText.Clip(cleanName, 16, tail: true);
        var selSuffix = string.IsNullOrWhiteSpace(selector) ? "" : TerminalText.Clip(selector, 12);
        var token = kind switch
        {
            ComposerAtomKind.Image => $"[📷 #{id}]",
            ComposerAtomKind.Document => $"[📑 #{id} · {shortName}{selSuffix}]",
            ComposerAtomKind.Directory => $"[📁 #{id} · {shortName.TrimEnd('/', '\\')}/]",
            ComposerAtomKind.Archive => $"[📦 #{id} · {shortName}]",
            ComposerAtomKind.Binary => $"[⚙ #{id} · {shortName}]",
            ComposerAtomKind.Diff => $"[± #{id} · {shortName}]",
            ComposerAtomKind.Url => $"[🔗 #{id} · {shortName}]",
            _ => $"[📄 #{id} · {shortName}{selSuffix}]"
        };
        var atom = new ComposerAtom(id, kind, token, expansion, 1, attachmentPath, detailLabel,
            ContentHash: contentHash, FormatBadge: formatBadge, Selector: selector);
        _atoms[token] = atom;
        var insertText = token;
        if (appendTrailingSpace)
        {
            if (Cursor < _buffer.Length && !char.IsWhiteSpace(_buffer[Cursor]))
                insertText += " ";
            else if (Cursor == _buffer.Length)
                insertText += " ";
        }
        InsertValue(insertText);
        return atom;
    }

    internal bool InsertLiteralText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        BeginCommand();
        InsertValue(NormalizeNewlines(text));
        return true;
    }

    internal static ComposerAtomKind AtomKindFor(FileAttachment file) => file.Kind switch
    {
        FileAttachmentKind.Image => ComposerAtomKind.Image,
        FileAttachmentKind.Document => ComposerAtomKind.Document,
        FileAttachmentKind.Directory => ComposerAtomKind.Directory,
        FileAttachmentKind.Archive => ComposerAtomKind.Archive,
        FileAttachmentKind.Binary => ComposerAtomKind.Binary,
        _ => file.MimeType is not null ? ComposerAtomKind.Image : ComposerAtomKind.File
    };

    internal bool RemoveAtomToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var index = Text.IndexOf(token, StringComparison.Ordinal);
        if (index < 0)
        {
            _atoms.Remove(token);
            return false;
        }
        var end = index + token.Length;
        if (end < _buffer.Length && _buffer[end] == ' ' &&
            (index == 0 || char.IsWhiteSpace(_buffer[index - 1])))
            end++;
        var oldCursor = Cursor;
        var removedLen = end - index;
        BeginCommand();
        _atoms.Remove(token);
        RemoveCore(index, end);
        Changed();
        var nextCursor = oldCursor >= end ? oldCursor - removedLen : oldCursor > index ? index : oldCursor;
        Cursor = SnapAtomCursor(Ceiling(Math.Clamp(nextCursor, 0, _buffer.Length)));
        _selectionAnchor = Cursor;
        return true;
    }

    internal bool SetAtomExpansion(string token, string expansion)
    {
        if (!_atoms.TryGetValue(token, out var existing)) return false;
        _atoms[token] = existing with { Expansion = expansion };
        return true;
    }

    internal bool ExpandAtomInDraft(string token)
    {
        if (!_atoms.TryGetValue(token, out var existing)) return false;
        var current = Text;
        var index = current.IndexOf(token, StringComparison.Ordinal);
        if (index < 0)
        {
            _atoms.Remove(token);
            return false;
        }
        BeginCommand();
        _atoms.Remove(token);
        RemoveCore(index, index + token.Length);
        Cursor = index;
        _selectionAnchor = index;
        InsertValue(existing.Expansion);
        return true;
    }

    internal string ExpandText() => ExpandText(Text, _atoms);

    internal static string ExpandText(string text, IReadOnlyDictionary<string, ComposerAtom>? atoms)
    {
        if (atoms is not { Count: > 0 } || text.Length == 0) return text;
        var spans = FindAtomSpans(text, atoms);
        if (spans.Count == 0) return text;
        var sb = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (var (start, end, atom) in spans)
        {
            if (start < cursor) continue;
            sb.Append(text, cursor, start - cursor);
            sb.Append(atom.Expansion);
            cursor = end;
        }
        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private Dictionary<string, ComposerAtom>? _unfinishedAtoms;

    private static Dictionary<string, ComposerAtom> CloneAtoms(IReadOnlyDictionary<string, ComposerAtom>? source) =>
        source is { Count: > 0 }
            ? new Dictionary<string, ComposerAtom>(source, StringComparer.Ordinal)
            : new Dictionary<string, ComposerAtom>(StringComparer.Ordinal);

    private void PruneOrphanedAtoms()
    {
        if (_atoms.Count == 0) return;
        var current = Text;
        List<string>? dead = null;
        foreach (var key in _atoms.Keys)
        {
            if (!current.Contains(key, StringComparison.Ordinal))
                (dead ??= []).Add(key);
        }
        if (dead is null) return;
        foreach (var key in dead) _atoms.Remove(key);
    }

    private bool TryFindAtomContaining(int position, bool includeStart, bool includeEnd,
        out int start, out int end)
    {
        start = end = -1;
        if (_atoms.Count == 0) return false;
        foreach (var (s, e, _) in FindAtomSpans(Text, _atoms))
        {
            var inside = (includeStart ? position >= s : position > s) &&
                         (includeEnd ? position <= e : position < e);
            if (!inside) continue;
            start = s;
            end = e;
            return true;
        }
        return false;
    }

    private int SnapAtomCursor(int position)
    {
        if (!TryFindAtomContaining(position, includeStart: false, includeEnd: false, out var start, out var end))
            return position;
        return position - start <= end - position ? start : end;
    }

    private (int Start, int End) ExpandDeleteRangeForAtoms(int start, int end)
    {
        if (_atoms.Count == 0 || end <= start) return (start, end);
        foreach (var (s, e, _) in FindAtomSpans(Text, _atoms))
        {
            if (e <= start || s >= end) continue;
            start = Math.Min(start, s);
            end = Math.Max(end, e);
        }
        return (start, end);
    }

    internal static List<(int Start, int End, ComposerAtom Atom)> FindAtomSpans(
        string text, IReadOnlyDictionary<string, ComposerAtom> atoms)
    {
        var spans = new List<(int Start, int End, ComposerAtom Atom)>();
        foreach (var (token, atom) in atoms)
        {
            var searchFrom = 0;
            while (searchFrom < text.Length)
            {
                var idx = text.IndexOf(token, searchFrom, StringComparison.Ordinal);
                if (idx < 0) break;
                spans.Add((idx, idx + token.Length, atom));
                searchFrom = idx + token.Length;
            }
        }
        if (spans.Count > 1) spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        return spans;
    }

    private static string NormalizeNewlines(string text)
    {
        if (!text.Contains('\r')) return text;
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var lines = 1;
        foreach (var ch in text)
            if (ch == '\n') lines++;
        return lines;
    }
}
