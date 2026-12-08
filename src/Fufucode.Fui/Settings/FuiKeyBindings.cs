using System.Globalization;
using System.Text;

namespace Fufucode.Fui;

internal sealed record FuiKeyAction(string Id, string Label, string DefaultChord, string Description);

internal readonly record struct FuiKeyChord(ConsoleKey Key, ConsoleModifiers Modifiers)
{
    internal bool Matches(ConsoleKeyInfo key) =>
        key.Key == Key && Normalize(key.Modifiers) == Modifiers;

    internal string Format()
    {
        var parts = new List<string>(3);
        if (Modifiers.HasFlag(ConsoleModifiers.Control)) parts.Add("ctrl");
        if (Modifiers.HasFlag(ConsoleModifiers.Shift)) parts.Add("shift");
        if (Modifiers.HasFlag(ConsoleModifiers.Alt)) parts.Add("alt");
        parts.Add(KeyName(Key));
        return string.Join('+', parts);
    }

    internal string FormatDisplay() => string.Join("+", Format().Split('+')
        .Select(part => part switch
        {
            "ctrl" => "Ctrl",
            "shift" => "Shift",
            "alt" => "Alt",
            _ => part.ToUpperInvariant()
        }));

    internal static ConsoleModifiers Normalize(ConsoleModifiers modifiers) =>
        modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Shift | ConsoleModifiers.Alt);

    internal static bool TryParse(string? text, out FuiKeyChord chord, out string? error)
    {
        chord = default;
        error = null;
        var value = text?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
        {
            error = "按键不能为空。";
            return false;
        }

        var pieces = value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pieces.Length == 0 || pieces.Length > 4)
        {
            error = "按键格式应为 ctrl+p、ctrl+alt+l、ctrl+shift+c 或 f8。";
            return false;
        }

        var modifiers = ConsoleModifiers.None;
        for (var i = 0; i < pieces.Length - 1; i++)
        {
            switch (pieces[i])
            {
                case "ctrl" or "control":
                    if (modifiers.HasFlag(ConsoleModifiers.Control))
                    {
                        error = "按键包含重复的 Ctrl。";
                        return false;
                    }
                    modifiers |= ConsoleModifiers.Control;
                    break;
                case "shift":
                    if (modifiers.HasFlag(ConsoleModifiers.Shift))
                    {
                        error = "按键包含重复的 Shift。";
                        return false;
                    }
                    modifiers |= ConsoleModifiers.Shift;
                    break;
                case "alt":
                    if (modifiers.HasFlag(ConsoleModifiers.Alt))
                    {
                        error = "按键包含重复的 Alt。";
                        return false;
                    }
                    modifiers |= ConsoleModifiers.Alt;
                    break;
                default:
                    error = $"未知修饰键：{pieces[i]}。";
                    return false;
            }
        }

        var baseName = pieces[^1];
        ConsoleKey key;
        if (baseName.Length == 1 && baseName[0] is >= 'a' and <= 'z')
        {
            key = ConsoleKey.A + (baseName[0] - 'a');
            if (!modifiers.HasFlag(ConsoleModifiers.Control) && !modifiers.HasFlag(ConsoleModifiers.Alt))
            {
                error = "安全动作必须使用 Ctrl+字母、Alt+字母、Ctrl+Alt+字母或功能键。";
                return false;
            }
        }
        else if (baseName.Length is 2 or 3 && baseName[0] == 'f' &&
                 int.TryParse(baseName.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            if (number is < 4 or > 12)
            {
                error = "安全动作只能绑定 F4–F12。";
                return false;
            }
            key = (ConsoleKey)((int)ConsoleKey.F1 + number - 1);
        }
        else
        {
            error = "安全动作只支持字母或 F4–F12。";
            return false;
        }

        chord = new(key, modifiers);
        return true;
    }

    internal static FuiKeyChord FromKey(ConsoleKeyInfo key) =>
        new(key.Key, Normalize(key.Modifiers));

    internal static bool TryFromKey(ConsoleKeyInfo key, out FuiKeyChord chord, out string? error)
    {
        chord = FromKey(key);
        error = null;
        if (!chord.IsSafeShape(out error)) return false;
        return true;
    }

    internal bool IsSafeShape(out string? error)
    {
        error = null;
        if (Key is >= ConsoleKey.A and <= ConsoleKey.Z)
        {
            if (!Modifiers.HasFlag(ConsoleModifiers.Control) && !Modifiers.HasFlag(ConsoleModifiers.Alt))
            {
                error = "安全动作必须使用 Ctrl+字母、Alt+字母、Ctrl+Alt+字母或功能键。";
                return false;
            }
            return true;
        }
        if (Key is >= ConsoleKey.F4 and <= ConsoleKey.F12) return true;
        error = "安全动作只支持字母或 F4–F12。";
        return false;
    }

    private static string KeyName(ConsoleKey key) =>
        key is >= ConsoleKey.F1 and <= ConsoleKey.F24
            ? "f" + ((int)key - (int)ConsoleKey.F1 + 1).ToString(CultureInfo.InvariantCulture)
            : key is >= ConsoleKey.A and <= ConsoleKey.Z
                ? ((char)('a' + key - ConsoleKey.A)).ToString()
                : throw new ArgumentOutOfRangeException(nameof(key));
}

internal static class FuiKeyBindingCatalog
{
    internal const string Commands = "commands";
    internal const string SearchTranscript = "search";
    internal const string ToggleTools = "tools";
    internal const string CompactTools = "tools-compact";
    internal const string ToggleThinking = "thoughts";
    internal const string ToggleLeftPanel = "panel-left";
    internal const string ToggleRightPanel = "panel-right";
    internal const string ToggleTimelinePreview = "panel-timeline";
    internal const string SwitchModel = "model";
    internal const string CycleThinking = "thinking-cycle";
    internal const string ResumeSession = "resume";
    internal const string NewSession = "new-session";
    internal const string MoveSession = "move-session";
    internal const string OpenSettings = "settings";
    internal const string CopySelection = "copy-selection";
    internal const string CyclePlanDock = "plan-dock";
    internal const string ToggleMarkdownPreview = "markdown-preview";

    internal static readonly FuiKeyAction[] All =
    [
        new(Commands, "打开命令面板", "ctrl+p", "随时打开可搜索的命令面板。"),
        new(SearchTranscript, "搜索对话正文", "ctrl+f", "按正文或角色搜索当前会话。"),
        new(ToggleTools, "工具详细视图", "ctrl+o", "在详细展开与折叠之间切换。"),
        new(CompactTools, "工具紧凑视图", "alt+h", "在紧凑预览与折叠之间切换；从详细切到紧凑。"),
        new(ToggleThinking, "切换思考显示", "ctrl+t", "显示或隐藏思考块。"),
        new(ToggleLeftPanel, "开关左侧栏", "ctrl+alt+l", "打开或关闭左侧栏（兼容 Alt+L 与 Ctrl+L 聚焦）。"),
        new(ToggleRightPanel, "开关右侧栏", "ctrl+alt+r", "打开或关闭右侧栏（兼容 Alt+R）。"),
        new(ToggleTimelinePreview, "会话刻度预览", "ctrl+alt+t", "进入或退出侧栏的 1:1 会话刻度预览。"),
        new(SwitchModel, "切换模型与档位", "ctrl+alt+m", "打开模型与推理强度选择器（/model）。"),
        new(CycleThinking, "切换思考等级", "alt+t", "打开当前模型的推理/思考等级选择器（/thinking）。"),
        new(ResumeSession, "恢复历史会话", "ctrl+alt+o", "打开跨项目会话恢复选择器（/resume）。"),
        new(NewSession, "新建会话", "ctrl+alt+n", "在当前项目新建空白会话（/new）。"),
        new(MoveSession, "移动会话到项目", "ctrl+alt+g", "打开 /move 选择器，移入其他项目或新文件夹。"),
        new(OpenSettings, "打开设置中心", "ctrl+alt+s", "打开 /settings 配置面板。"),
        new(CopySelection, "复制选中正文", "ctrl+shift+c", "复制当前选中的对话或输入文本（不触发 Ctrl+C 停止/清空）。"),
        new(CyclePlanDock, "切换待办底栏", "ctrl+alt+p", "循环切换输入框上方 TODO 栏（紧凑/展开/隐藏）。"),
        new(ToggleMarkdownPreview, "输入框 Markdown 预览", "alt+m", "切换输入框 Markdown 渲染预览，再按一次返回原始编辑格式。")
    ];

    private static readonly Dictionary<string, FuiKeyAction> ById =
        All.ToDictionary(action => action.Id, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, string> DefaultBindings { get; } =
        new Dictionary<string, string>(All.ToDictionary(action => action.Id, action => action.DefaultChord),
            StringComparer.Ordinal);

    internal static FuiKeyAction? Find(string id) => ById.GetValueOrDefault(id);

    internal static bool TryResolve(IReadOnlyDictionary<string, string> bindings, string action,
        out FuiKeyChord chord, out string? error)
    {
        chord = default;
        error = null;
        if (!ById.TryGetValue(action, out var definition))
        {
            error = $"未知按键动作：{action}。";
            return false;
        }
        var value = bindings.TryGetValue(action, out var configured) ? configured : definition.DefaultChord;
        return FuiKeyChord.TryParse(value, out chord, out error);
    }

    internal static bool TryNormalizeBindings(IReadOnlyDictionary<string, string> source,
        out IReadOnlyDictionary<string, string> normalized, out string? error)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var action in All)
        {
            var value = source.TryGetValue(action.Id, out var configured) ? configured : action.DefaultChord;
            if (!FuiKeyChord.TryParse(value, out var chord, out error))
            {
                normalized = new Dictionary<string, string>();
                error = $"{action.Label}：{error}";
                return false;
            }
            if (IsReserved(chord))
            {
                normalized = new Dictionary<string, string>();
                error = $"{action.Label} 不能使用保留键 {chord.Format()}。";
                return false;
            }
            result[action.Id] = chord.Format();
        }

        foreach (var pair in result)
        {
            var duplicate = result.FirstOrDefault(other =>
                other.Key != pair.Key && string.Equals(other.Value, pair.Value, StringComparison.Ordinal));
            if (duplicate.Key is not null)
            {
                normalized = new Dictionary<string, string>();
                error = $"{ById[pair.Key].Label} 与 {ById[duplicate.Key].Label} 冲突：{pair.Value}。";
                return false;
            }
        }

        normalized = result;
        error = null;
        return true;
    }

    internal static bool TrySet(FuiSettings settings, string action, FuiKeyChord chord, out FuiSettings next,
        out string? error)
    {
        next = settings;
        if (!ById.TryGetValue(action, out var definition))
        {
            error = $"未知按键动作：{action}。";
            return false;
        }
        if (!chord.IsSafeShape(out error)) return false;
        if (IsReserved(chord))
        {
            error = $"{chord.Format()} 是输入、审批或会话控制保留键。";
            return false;
        }
        var text = chord.Format();
        foreach (var other in All)
        {
            if (other.Id == action) continue;
            if (TryResolve(settings.Keybindings, other.Id, out var current, out _) && current == chord)
            {
                error = $"与“{other.Label}”冲突：{text}。";
                return false;
            }
        }

        var bindings = new Dictionary<string, string>(settings.Keybindings, StringComparer.Ordinal)
        {
            [action] = text
        };
        next = settings with { Keybindings = bindings };
        error = null;
        return true;
    }

    internal static bool Matches(FuiSettings settings, ConsoleKeyInfo key, string action) =>
        TryResolve(settings.Keybindings, action, out var chord, out _) && chord.Matches(key);

    internal static string Format(FuiSettings settings, string action) =>
        TryResolve(settings.Keybindings, action, out var chord, out _)
            ? chord.FormatDisplay()
            : Find(action)?.DefaultChord ?? "";

    internal static string Help(FuiSettings settings)
    {
        var text = new StringBuilder();
        foreach (var action in All)
        {
            var key = TryResolve(settings.Keybindings, action.Id, out var chord, out _)
                ? chord.Format() : "无效";
            text.Append(key).Append(' ').Append(action.Label).Append('\n');
        }
        return text.ToString().TrimEnd();
    }

    private static bool IsReserved(FuiKeyChord chord)
    {
        var key = chord.Key;
        var modifiers = chord.Modifiers;
        if (key is ConsoleKey.Escape or ConsoleKey.Enter or ConsoleKey.Tab or ConsoleKey.PageUp or
            ConsoleKey.PageDown or ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.LeftArrow or
            ConsoleKey.RightArrow or ConsoleKey.F1 or ConsoleKey.F2 or ConsoleKey.F3) return true;
        if (modifiers == ConsoleModifiers.Control &&
            key is ConsoleKey.A or ConsoleKey.C or ConsoleKey.D or ConsoleKey.E or ConsoleKey.J or ConsoleKey.K or
                ConsoleKey.R or ConsoleKey.U or ConsoleKey.W or ConsoleKey.Y or ConsoleKey.Z) return true;
        if (modifiers == ConsoleModifiers.Alt && key is ConsoleKey.Y or ConsoleKey.Z) return true;
        return false;
    }
}
