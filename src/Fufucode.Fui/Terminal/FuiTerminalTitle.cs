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

    private static readonly string[] WorkingGlyphs = ["◐", "◓", "◑", "◒"];
    private static readonly string[] ThinkingGlyphs = ["◆", "◈", "◇", "⊹", "◇", "◈"];
    private static readonly string[] ApprovalGlyphs = ["!", "‼"];
    private static readonly string[] AskUserGlyphs = ["?", "◈"];
    private static readonly string[] BackgroundGlyphs = ["◌", "◎"];

    internal static string FormatWindowTitle(TuiView view) => FormatWindowTitle(view, 0);

    internal static string FormatWindowTitle(TuiView view, long tickMs)
    {
        var glyph = SelectStatusGlyph(view, tickMs);
        var project = TerminalText.ProjectLabel(view.Project, "FUI");
        var sessionTitle = NormalizeSessionTitle(view.SessionTitle);
        var raw = sessionTitle is { Length: > 0 }
            ? $"{glyph} {sessionTitle} · {project}"
            : $"{glyph} FUI · {project}";
        return TerminalText.Clip(SanitizeOscPayload(raw), 72);
    }

    internal static string SelectStatusGlyph(TuiView view, long tickMs)
    {
        var step = tickMs <= 0 ? 0 : (int)(tickMs / 320);
        if (view.Approval is not null)
            return ApprovalGlyphs[step % ApprovalGlyphs.Length];
        if (view.Dialog is { Id: { Length: > 0 } dialogId } &&
            (dialogId.StartsWith("ask_user:", StringComparison.Ordinal) ||
             dialogId.Contains(':', StringComparison.Ordinal)))
            return AskUserGlyphs[step % AskUserGlyphs.Length];
        if (view.Busy)
        {
            if (!string.IsNullOrWhiteSpace(view.LiveThinkingLine))
                return ThinkingGlyphs[step % ThinkingGlyphs.Length];
            return WorkingGlyphs[step % WorkingGlyphs.Length];
        }
        if (view.ShellDock is not null || view.BackgroundCommands is { Count: > 0 })
            return BackgroundGlyphs[step % BackgroundGlyphs.Length];
        if (!string.IsNullOrWhiteSpace(view.Status))
        {
            if (view.Status.Contains("失败", StringComparison.Ordinal) ||
                view.Status.Contains("错误", StringComparison.Ordinal))
                return "×";
            if (view.Status.Contains("中断", StringComparison.Ordinal))
                return "■";
        }
        return "✦";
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
