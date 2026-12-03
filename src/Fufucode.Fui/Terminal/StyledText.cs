using System.Text;

namespace Fufucode.Fui;

internal sealed class StyledSpanList : IReadOnlyList<StyledSpan>, IEquatable<StyledSpanList>
{
    private readonly StyledSpan[] _items;

    private StyledSpanList(StyledSpan[] items)
    {
        _items = items;
        if (items.Length == 0) Text = "";
        else if (items.Length == 1) Text = items[0].Text;
        else
        {
            var total = 0;
            for (var i = 0; i < items.Length; i++) total += items[i].Text.Length;
            Text = string.Create(total, items, static (dest, arr) =>
            {
                var pos = 0;
                for (var i = 0; i < arr.Length; i++)
                {
                    var s = arr[i].Text;
                    s.AsSpan().CopyTo(dest[pos..]);
                    pos += s.Length;
                }
            });
        }
    }

    internal static StyledSpanList From(IReadOnlyList<StyledSpan> spans) => new([.. spans]);
    public int Count => _items.Length;
    internal string Text { get; }
    public StyledSpan this[int index] => _items[index];
    public IEnumerator<StyledSpan> GetEnumerator() => ((IEnumerable<StyledSpan>)_items).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public bool Equals(StyledSpanList? other) =>
        ReferenceEquals(this, other) || (other is not null && _items.AsSpan().SequenceEqual(other._items));

    public override bool Equals(object? obj) => obj is StyledSpanList other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var span in _items) hash.Add(span);
        return hash.ToHashCode();
    }
}

internal readonly record struct StyledLine(string Text, StyledSpanList Spans);

// Wraps semantic spans without embedding SGR/OSC bytes in the text. The terminal painter is the only
// layer that turns this metadata into control sequences.
internal static class StyledText
{
    internal static List<StyledLine> Wrap(IReadOnlyList<StyledSpan> spans, int width) =>
        WrapCore(spans, width, null, null);

    internal static List<StyledLine> WrapWithPrefix(
        IReadOnlyList<StyledSpan> spans,
        int width,
        IReadOnlyList<StyledSpan>? firstPrefix,
        IReadOnlyList<StyledSpan>? continuationPrefix)
    {
        width = Math.Max(1, width);
        var firstWidth = MeasureWidth(firstPrefix);
        var contWidth = MeasureWidth(continuationPrefix);
        if ((firstPrefix is not { Count: > 0 } && continuationPrefix is not { Count: > 0 }) ||
            firstWidth >= width || contWidth >= width)
        {
            if (firstPrefix is not { Count: > 0 }) return WrapCore(spans, width, null, null);
            var combined = new List<StyledSpan>(firstPrefix.Count + spans.Count);
            combined.AddRange(firstPrefix);
            combined.AddRange(spans);
            return WrapCore(combined, width, null, null);
        }
        return WrapCore(spans, width, firstPrefix, continuationPrefix);
    }

    private static List<StyledLine> WrapCore(
        IReadOnlyList<StyledSpan> spans,
        int width,
        IReadOnlyList<StyledSpan>? firstPrefix,
        IReadOnlyList<StyledSpan>? continuationPrefix)
    {
        width = Math.Max(1, width);
        var firstPrefixWidth = MeasureWidth(firstPrefix);
        var contPrefixWidth = MeasureWidth(continuationPrefix);
        var lines = new List<StyledLine>();
        var text = new StringBuilder();
        var styled = new List<StyledSpan>();
        var segment = new StringBuilder();
        var segmentInk = Ink.Plain;
        string? segmentLink = null;
        int? segmentFgRgb = null;
        int? segmentBgRgb = null;
        var cells = 0;

        int CurrentLimit() => Math.Max(1, width - (lines.Count == 0 ? firstPrefixWidth : contPrefixWidth));

        void Add(ReadOnlySpan<char> value, Ink ink, string? link, int? fgRgb, int? bgRgb)
        {
            if (value.IsEmpty) return;
            text.Append(value);
            if (segment.Length != 0 &&
                (segmentInk != ink || segmentLink != link || segmentFgRgb != fgRgb || segmentBgRgb != bgRgb))
                EndSegment();
            segmentInk = ink;
            segmentLink = link;
            segmentFgRgb = fgRgb;
            segmentBgRgb = bgRgb;
            segment.Append(value);
        }

        void EndSegment()
        {
            if (segment.Length == 0) return;
            styled.Add(new(segment.ToString(), segmentInk, segmentLink, segmentFgRgb, segmentBgRgb));
            segment.Clear();
        }

        void Flush()
        {
            EndSegment();
            var prefix = lines.Count == 0 ? firstPrefix : continuationPrefix;
            if (prefix is { Count: > 0 })
            {
                var prefixed = new List<StyledSpan>(prefix.Count + styled.Count);
                var sb = new StringBuilder();
                foreach (var p in prefix)
                {
                    if (string.IsNullOrEmpty(p.Text)) continue;
                    AppendCoalesced(prefixed, p);
                    sb.Append(p.Text);
                }
                foreach (var s in styled) AppendCoalesced(prefixed, s);
                sb.Append(text);
                lines.Add(new(sb.ToString(), StyledSpanList.From(prefixed)));
            }
            else
            {
                var content = text.ToString();
                lines.Add(new(content, StyledSpanList.From(styled)));
            }
            text.Clear();
            styled.Clear();
            cells = 0;
        }

        foreach (var span in spans)
        {
            if (string.IsNullOrEmpty(span.Text)) continue;
            var src = span.Text.AsSpan();
            var start = 0;
            while (start < src.Length)
            {
                var limit = CurrentLimit();
                // Batch consecutive glyphs that fit on the current line to avoid per-char StringBuilder overhead.
                var runStart = start;
                var runCells = 0;
                while (start < src.Length)
                {
                    if (src[start] == '\n') break;
                    var length = TerminalText.NextGlyph(src[start..], out var glyphWidth);
                    if (cells + runCells != 0 && cells + runCells + glyphWidth > limit)
                        break;
                    if (glyphWidth > limit)
                    {
                        if (start > runStart)
                        {
                            Add(src[runStart..start], span.Ink, span.Link, span.FgRgb, span.BgRgb);
                            cells += runCells;
                            runCells = 0;
                        }
                        Add("…", span.Ink, span.Link, span.FgRgb, span.BgRgb);
                        cells = 1;
                        start += length;
                        runStart = start;
                        continue;
                    }
                    runCells += glyphWidth;
                    start += length;
                }
                if (start > runStart)
                {
                    Add(src[runStart..start], span.Ink, span.Link, span.FgRgb, span.BgRgb);
                    cells += runCells;
                }
                if (start < src.Length && src[start] == '\n')
                {
                    Flush();
                    start++;
                }
                else if (start < src.Length)
                {
                    Flush();
                }
            }
        }
        if (text.Length != 0 || lines.Count == 0) Flush();
        return lines;
    }

    internal static int MeasureWidth(IReadOnlyList<StyledSpan>? spans)
    {
        if (spans is not { Count: > 0 }) return 0;
        var total = 0;
        for (var i = 0; i < spans.Count; i++) total += TerminalText.Width(spans[i].Text);
        return total;
    }

    private static void AppendCoalesced(List<StyledSpan> dest, StyledSpan span)
    {
        if (span.Text.Length == 0) return;
        if (dest.Count != 0)
        {
            var last = dest[^1];
            if (last.Ink == span.Ink && last.Link == span.Link &&
                last.FgRgb == span.FgRgb && last.BgRgb == span.BgRgb)
            {
                dest[^1] = last with { Text = last.Text + span.Text };
                return;
            }
        }
        dest.Add(span);
    }
}
