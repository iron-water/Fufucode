using System;
using System.Collections.Generic;

namespace Fufucode.Extensions.Terminal.Infrastructure;

public enum TerminalColorKind { Default, Indexed, Rgb }

/// <summary>Keep palette references until paint time so existing output follows theme changes.</summary>
public readonly record struct TerminalColor(TerminalColorKind Kind, int Value = 0)
{
    public static TerminalColor Default => default;
    public static TerminalColor Indexed(int index) => new(TerminalColorKind.Indexed, Math.Clamp(index, 0, 255));
    public static TerminalColor Rgb(int value) => new(TerminalColorKind.Rgb, value & 0xFFFFFF);
    public static implicit operator TerminalColor(int rgb) => Rgb(rgb);
}

public sealed class TerminalColorScheme
{
    private TerminalColorScheme(int foreground, int background, int cursor, int selection, int search, int[] ansi)
    {
        Foreground = foreground;
        Background = background;
        Cursor = cursor;
        Selection = selection;
        Search = search;
        Ansi = Array.AsReadOnly(ansi);
    }

    public int Foreground { get; }
    public int Background { get; }
    public int Cursor { get; }
    public int Selection { get; }
    public int Search { get; }
    public IReadOnlyList<int> Ansi { get; }

    public static TerminalColorScheme Dark { get; } = new(0xDEE3EC, 0x14171D, 0xDEE3EC, 0x61AFEF, 0xE5C07B,
        [0x20242C, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xD8DEE9,
         0x6F7785, 0xFF8590, 0xB4E88D, 0xFFDA91, 0x85C9FF, 0xE7A0FF, 0x80DFE8, 0xFFFFFF]);

    // One Half Light's terminal palette; explicit RGB emitted by applications is never recolored.
    public static TerminalColorScheme Light { get; } = new(0x383A42, 0xFAFAFA, 0x4F525D, 0x0184BC, 0xC18301,
        [0x383A42, 0xE45649, 0x50A14F, 0xC18301, 0x0184BC, 0xA626A4, 0x0997B3, 0xFAFAFA,
         0x4F525D, 0xE45649, 0x50A14F, 0xC18301, 0x0184BC, 0xA626A4, 0x0997B3, 0xFFFFFF]);

    public int Resolve(TerminalColor color, bool background = false, IReadOnlyDictionary<int, int>? overrides = null)
    {
        if (color.Kind == TerminalColorKind.Default) return background ? Background : Foreground;
        if (color.Kind == TerminalColorKind.Rgb) return color.Value;
        var index = Math.Clamp(color.Value, 0, 255);
        if (overrides?.TryGetValue(index, out var value) == true) return value;
        if (index < 16) return Ansi[index];
        if (index >= 232)
        {
            var grey = 8 + (index - 232) * 10;
            return (grey << 16) | (grey << 8) | grey;
        }
        var cube = index - 16;
        static int Channel(int coordinate) => coordinate == 0 ? 0 : coordinate * 40 + 55;
        return (Channel(cube / 36) << 16) | (Channel((cube / 6) % 6) << 8) | Channel(cube % 6);
    }
}
