using System.Text;

namespace Fufucode.Fui;

internal static class FuiTerminalTitle
{
    internal const string PushTitleSequence = "\x1b[22;0t";
    internal const string PopTitleSequence = "\x1b[23;0t";

    internal static string? NormalizeSessionTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = TerminalText.Clean(raw, 0, out _, expandTabs: false);
        string? line = null;
        foreach (var candidate in clean.Split('\n'))
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length == 0) continue;
            line = trimmed;
            break;
        }
        if (line is null) return null;

        // Strip common LLM wrappers: markdown headings, surrounding quotes, or "标题：" prefixes.
        line = line.TrimStart('#', '-', '*', ' ', '\t');
        foreach (var prefix in new[] { "标题：", "标题:", "Title:", "TITLE:" })
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                line = line[prefix.Length..].Trim();
                break;
            }
        }
        while (true)
        {
            var next = line
                .TrimEnd('。', '.', '！', '!', '？', '?', '；', ';', '：', ':')
                .Trim('"', '\'', '`', '“', '”', '‘', '’', '《', '》', '【', '】', ' ');
            if (string.Equals(next, line, StringComparison.Ordinal)) break;
            line = next;
        }
        line = TerminalText.SingleLine(line).Trim();
        if (line.Length == 0) return null;
        return TerminalText.Clip(line, 48);
    }

    internal static string FormatWindowTitle(TuiView view)
    {
        var glyph = view.Approval is not null ? "!"
            : view.Busy ? "◐"
            : "✦";
        var project = Path.GetFileName(TerminalText.SingleLine(view.Project).TrimEnd('/', '\\'));
        if (string.IsNullOrWhiteSpace(project)) project = "FUI";
        var sessionTitle = NormalizeSessionTitle(view.SessionTitle);
        var raw = sessionTitle is { Length: > 0 }
            ? $"{glyph} {sessionTitle} · {project}"
            : $"{glyph} FUI · {project}";
        return TerminalText.Clip(SanitizeOscPayload(raw), 72);
    }

    internal static string Osc0Sequence(string title) =>
        "\x1b]0;" + SanitizeOscPayload(title) + "\a";

    internal static string SanitizeOscPayload(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var clean = TerminalText.SingleLine(value);
        var sb = new StringBuilder(clean.Length);
        foreach (var ch in clean)
        {
            if (ch < 0x20 || ch == 0x7f || (ch >= 0x80 && ch <= 0x9f)) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
