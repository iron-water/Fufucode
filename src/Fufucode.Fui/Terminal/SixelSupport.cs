using System.Globalization;

namespace Fufucode.Fui;

// DEC primary device attribute 4 advertises SIXEL; xterm CSI 16 t returns the pixel size of a cell.
internal sealed class SixelSupport
{
    private readonly string? _envOverride;
    private bool _forced;
    private bool _probe;
    private bool _enabled;
    private bool _replySeen;
    private bool _supportedByReply;
    private ImageCells _cell = ImageCells.Default;

    internal SixelSupport(string? mode)
    {
        _envOverride = string.IsNullOrWhiteSpace(mode) ? null : mode.Trim().ToLowerInvariant();
        ApplyEffectiveMode(_envOverride ?? "auto");
    }

    internal bool Probe => _probe;
    internal ImageCells? Cell => _enabled ? _cell : null;

    internal void ApplyMode(string? settingsMode)
    {
        if (_envOverride is not null) return;
        var norm = string.IsNullOrWhiteSpace(settingsMode) ? "auto" : settingsMode.Trim().ToLowerInvariant();
        ApplyEffectiveMode(norm);
    }

    private void ApplyEffectiveMode(string mode)
    {
        _forced = string.Equals(mode, "sixel", StringComparison.OrdinalIgnoreCase);
        _probe = !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase);
        _enabled = _probe && (_forced || _supportedByReply);
    }

    internal string State
    {
        get
        {
            if (Cell is null) return !_probe
                ? (_envOverride == "off" ? "关闭（FUI_GRAPHICS=off）" : "关闭（设置 graphicsMode=off）")
                : _replySeen ? "不支持（DA1 未声明 4）" : "未知（尚未收到 DA1 应答）";
            if (!_forced || _supportedByReply) return "已确认（DA1 声明 4）";
            return _replySeen ? "已强制启用（DA1 未声明 4）" : "已强制启用（DA1 未确认）";
        }
    }
    internal const string Colors = "\x1b]10;?\x1b\\\x1b]11;?\x1b\\";
    internal const string Query = "\x1b[c\x1b[16t" + Colors;

    internal bool Reply(char command, string parameters)
    {
        if (command == 'c' && parameters.StartsWith('?'))
        {
            _replySeen = true;
            if (Probe && parameters[1..].Split(';').Contains("4"))
            {
                _supportedByReply = true;
                _enabled = true;
            }
            return true;
        }
        if (command != 't') return false;
        var fields = parameters.Split(';');
        if (fields is ["6", var h, var w] && int.TryParse(h, out var height) && int.TryParse(w, out var width) &&
            width is >= 2 and <= 96 && height is >= 4 and <= 144) _cell = _cell with { Width = width, Height = height };
        return true;
    }

    internal void ColorReply(string payload)
    {
        if (!Probe || payload.Length < 8 || payload[..3] is not ("10;" or "11;") ||
            !payload.AsSpan(3).StartsWith("rgb:", StringComparison.OrdinalIgnoreCase)) return;
        var channels = payload[7..].Split('/');
        if (channels.Length != 3) return;
        var rgb = 0;
        foreach (var channel in channels)
        {
            if (channel.Length is < 1 or > 4 || !int.TryParse(channel, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var value)) return;
            var max = (1 << (4 * channel.Length)) - 1;
            rgb = (rgb << 8) | ((value * 255 + max / 2) / max);
        }
        _cell = payload[1] == '0' ? _cell with { Foreground = rgb } : _cell with { Background = rgb };
    }
}
