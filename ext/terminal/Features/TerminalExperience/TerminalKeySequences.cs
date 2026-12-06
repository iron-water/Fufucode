using Avalonia.Input;

namespace Fufucode.Extensions.Terminal.Features.TerminalExperience;

internal static class TerminalKeySequences
{
    public static string? Encode(Key key, KeyModifiers modifiers, bool applicationCursorKeys)
    {
        var control = modifiers.HasFlag(KeyModifiers.Control);
        var alt = modifiers.HasFlag(KeyModifiers.Alt);
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        if (modifiers.HasFlag(KeyModifiers.Meta)) return null;
        // AltGr generates text through TextInput, not Ctrl+Alt control characters.
        if (control && alt && key is >= Key.A and <= Key.Z) return null;
        var parameter = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (control ? 4 : 0);
        var suffix = key switch
        {
            Key.Up => "A", Key.Down => "B", Key.Right => "C", Key.Left => "D",
            Key.Home => "H", Key.End => "F", _ => null
        };
        if (suffix is not null)
            return parameter == 1 ? (applicationCursorKeys ? "\u001bO" : "\u001b[") + suffix : $"\u001b[1;{parameter}{suffix}";
        if (key is >= Key.F1 and <= Key.F4)
        {
            var letter = (char)('P' + key - Key.F1);
            return parameter == 1 ? $"\u001bO{letter}" : $"\u001b[1;{parameter}{letter}";
        }
        var tilde = key switch
        {
            Key.Insert => 2, Key.Delete => 3, Key.PageUp => 5, Key.PageDown => 6,
            Key.F5 => 15, Key.F6 => 17, Key.F7 => 18, Key.F8 => 19,
            Key.F9 => 20, Key.F10 => 21, Key.F11 => 23, Key.F12 => 24, _ => 0
        };
        if (tilde != 0) return parameter == 1 ? $"\u001b[{tilde}~" : $"\u001b[{tilde};{parameter}~";
        string? text = key switch
        {
            Key.Enter => "\r", Key.Back => control ? "\b" : "\u007f",
            Key.Tab => shift ? "\u001b[Z" : "\t", Key.Escape => "\u001b",
            Key.Space when control => "\0",
            Key.OemOpenBrackets when control => "\u001b",
            Key.OemBackslash when control => "\u001c",
            Key.OemCloseBrackets when control => "\u001d",
            _ => null
        };
        if (text is null && control && key is >= Key.A and <= Key.Z)
            text = ((char)(key - Key.A + 1)).ToString();
        if (text is null && alt && key is >= Key.A and <= Key.Z)
            text = ((char)((shift ? 'A' : 'a') + key - Key.A)).ToString();
        return text is null ? null : (alt ? "\u001b" : "") + text;
    }
}
