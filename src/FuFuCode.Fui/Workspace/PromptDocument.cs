using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FuFuCode.App.Abstractions;

namespace FuFuCode.Fui;

internal enum PromptSegmentKind
{
    Text,
    Paste,
    AttachmentRef
}

internal sealed record PromptSegment(
    PromptSegmentKind Kind,
    string Text,
    int? RefId = null,
    ComposerAtomKind AtomKind = ComposerAtomKind.Paste,
    string? ContentHash = null,
    string? FormatBadge = null,
    int LineCount = 0,
    string? AttachmentPath = null,
    string? Selector = null,
    bool Isolate = false);

/// <summary>
/// Structured AST compiled directly from <see cref="Composer"/>'s draft and typed atoms.
/// Preserves explicit boundaries between user-authored instructions, untrusted pasted payloads,
/// and attached files/images/documents instead of flattening everything blindly before submission.
/// </summary>
internal sealed partial record PromptDocument(
    string RawDraft,
    IReadOnlyList<PromptSegment> Segments,
    bool HasNonPasteUserText)
{
    internal const string PasteTagName = "pasted_content";

    [GeneratedRegex(@"</?pasted_content\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForgedPasteTagRegex();

    internal static PromptDocument FromDraft(string draftText, IReadOnlyDictionary<string, ComposerAtom>? atoms, int largePasteLines = Composer.LargePasteMenuLines)
    {
        if (string.IsNullOrEmpty(draftText))
            return new("", [], false);
        if (atoms is not { Count: > 0 })
            return new(draftText, [new(PromptSegmentKind.Text, draftText)], !string.IsNullOrWhiteSpace(draftText));

        var spans = Composer.FindAtomSpans(draftText, atoms);
        if (spans.Count == 0)
            return new(draftText, [new(PromptSegmentKind.Text, draftText)], !string.IsNullOrWhiteSpace(draftText));

        var rawSegments = new List<PromptSegment>(spans.Count * 2 + 1);
        var hasUserWords = false;
        var cursor = 0;
        var prevEmptyAttachmentEnd = -1;
        foreach (var (start, end, atom) in spans)
        {
            if (start < cursor) continue;
            if (start > cursor)
            {
                var run = draftText[cursor..start];
                rawSegments.Add(new(PromptSegmentKind.Text, run));
                if (!string.IsNullOrWhiteSpace(run)) hasUserWords = true;
            }
            if (atom.Kind == ComposerAtomKind.Paste)
            {
                rawSegments.Add(new(
                    PromptSegmentKind.Paste,
                    atom.Expansion,
                    RefId: atom.Id,
                    AtomKind: atom.Kind,
                    ContentHash: atom.ContentHash,
                    FormatBadge: atom.FormatBadge,
                    LineCount: atom.LineCount,
                    Isolate: atom.WrapAsPastedContent));
                cursor = end;
                prevEmptyAttachmentEnd = -1;
            }
            else
            {
                rawSegments.Add(new(
                    PromptSegmentKind.AttachmentRef,
                    atom.Expansion,
                    RefId: atom.Id,
                    AtomKind: atom.Kind,
                    ContentHash: atom.ContentHash,
                    FormatBadge: atom.FormatBadge,
                    AttachmentPath: atom.AttachmentPath,
                    Selector: atom.Selector));
                cursor = end;
                // InsertAttachmentAtom appends a single separator space after inline chips like "[📷 #1] ".
                // When an empty-expansion attachment (e.g. pasted image) is stripped at submit time, swallow
                // that auto-inserted space so user text never starts with a stray leading space or double space.
                if (atom.Expansion.Length == 0)
                {
                    if (cursor < draftText.Length && draftText[cursor] == ' ' &&
                        (start == 0 || start == prevEmptyAttachmentEnd ||
                         draftText[start - 1] is ' ' or '\t' or '\n' or '\r'))
                    {
                        cursor++;
                    }
                    prevEmptyAttachmentEnd = cursor;
                }
                else
                {
                    prevEmptyAttachmentEnd = -1;
                }
            }
        }
        if (cursor < draftText.Length)
        {
            var tail = draftText[cursor..];
            rawSegments.Add(new(PromptSegmentKind.Text, tail));
            if (!string.IsNullOrWhiteSpace(tail)) hasUserWords = true;
        }

        // Isolate untrusted pasted text inside <pasted_content id="4hex"> when:
        //  1) explicitly opted into isolation, OR
        //  2) paste is large (>= largePasteLines), OR
        //  3) user wrote surrounding instruction words alongside the folded paste chip.
        // Short standalone folded pastes keep plain text (matching OMP's "short pastes send as plain text").
        var finalized = new List<PromptSegment>(rawSegments.Count);
        foreach (var seg in rawSegments)
        {
            if (seg.Kind == PromptSegmentKind.Paste && !seg.Isolate &&
                (hasUserWords || seg.LineCount >= largePasteLines))
            {
                finalized.Add(seg with { Isolate = true });
            }
            else
            {
                finalized.Add(seg);
            }
        }
        return new(draftText, finalized, hasUserWords);
    }

    internal bool HasIsolatedPastes => Segments.Any(s => s.Kind == PromptSegmentKind.Paste && s.Isolate);

    /// <summary>Expands plain verbatim text (used for history search & raw command fallback).</summary>
    internal string ToVerbatimText()
    {
        if (Segments.Count == 0) return "";
        var sb = new StringBuilder(RawDraft.Length);
        foreach (var seg in Segments) sb.Append(seg.Text);
        return sb.ToString();
    }

    /// <summary>
    /// Compiles the model-facing user text with <c>&lt;pasted_content id="xxxx"&gt;</c> boundary isolation
    /// and forged-tag neutralization on isolated pastes (Claude Code <c>pasted_content</c> pattern).
    /// </summary>
    internal string ToModelText()
    {
        if (Segments.Count == 0) return "";
        var sb = new StringBuilder(RawDraft.Length + 64);
        foreach (var seg in Segments)
        {
            if (seg.Kind == PromptSegmentKind.Paste && seg.Isolate)
            {
                var id4 = ComputeTagId(seg.ContentHash, seg.Text, seg.RefId ?? 1);
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                sb.Append(WrapPastedContent(seg.Text, id4, seg.FormatBadge));
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            }
            else
            {
                sb.Append(seg.Text);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Emits explicit <see cref="ChatInputPart"/> items for the text/paste segments before attachment parts
    /// are appended by <see cref="ProjectFiles.PrepareAsync"/>.
    /// </summary>
    internal List<ChatInputPart> ToInputParts()
    {
        var parts = new List<ChatInputPart>(Segments.Count);
        foreach (var seg in Segments)
        {
            switch (seg.Kind)
            {
                case PromptSegmentKind.Text when seg.Text.Length > 0:
                    parts.Add(new(ChatInputPartKind.Text, seg.Text));
                    break;
                case PromptSegmentKind.Paste:
                    parts.Add(new(
                        ChatInputPartKind.PastedContent,
                        seg.Text,
                        Label: seg.FormatBadge is { Length: > 0 } b && b != "文本" ? $"{seg.LineCount}行 · {b}" : $"{seg.LineCount}行",
                        ContentHash: seg.ContentHash,
                        RefId: seg.RefId));
                    break;
                case PromptSegmentKind.AttachmentRef when seg.Text.Length > 0:
                    parts.Add(new(
                        ChatInputPartKind.Text,
                        seg.Text,
                        Path: seg.AttachmentPath,
                        Selector: seg.Selector,
                        RefId: seg.RefId));
                    break;
            }
        }
        return parts;
    }

    internal static string WrapPastedContent(string content, string id4Hex, string? formatBadge = null)
    {
        var safe = NeutralizePasteTags(content);
        var fmtAttr = !string.IsNullOrWhiteSpace(formatBadge) && formatBadge != "文本"
            ? $" format=\"{formatBadge}\""
            : "";
        var trailingNewline = safe.EndsWith('\n') ? "" : "\n";
        return $"<{PasteTagName} id=\"{id4Hex}\"{fmtAttr}>\n{safe}{trailingNewline}</{PasteTagName} id=\"{id4Hex}>";
    }

    /// <summary>Neutralizes any embedded <c>&lt;pasted_content</c> / <c>&lt;/pasted_content</c> tags so untrusted text cannot escape its boundary.</summary>
    internal static string NeutralizePasteTags(string content)
    {
        if (string.IsNullOrEmpty(content) || !content.Contains("pasted_content", StringComparison.OrdinalIgnoreCase))
            return content;
        return ForgedPasteTagRegex().Replace(content, m =>
            m.Value.StartsWith("</", StringComparison.Ordinal) ? "&lt;/pasted_content" : "&lt;pasted_content");
    }

    private static string ComputeTagId(string? contentHash, string content, int refId)
    {
        if (contentHash is { Length: >= 4 } h &&
            char.IsAsciiHexDigit(h[0]) && char.IsAsciiHexDigit(h[1]) &&
            char.IsAsciiHexDigit(h[2]) && char.IsAsciiHexDigit(h[3]))
            return h[..4].ToLowerInvariant();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{refId}:{content}"));
        return Convert.ToHexString(digest.AsSpan(0, 2)).ToLowerInvariant();
    }
}
