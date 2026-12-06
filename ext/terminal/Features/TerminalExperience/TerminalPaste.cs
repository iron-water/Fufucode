using System.Text;

namespace Fufucode.Extensions.Terminal.Features.TerminalExperience;

internal static class TerminalPaste
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var result = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
            if (character is '\t' or '\n' || !char.IsControl(character)) result.Append(character);
        return result.ToString();
    }

    public static string Encode(string text, bool bracketed) => bracketed
        ? "\u001b[200~" + text + "\u001b[201~"
        : text.Replace('\n', '\r');
}
