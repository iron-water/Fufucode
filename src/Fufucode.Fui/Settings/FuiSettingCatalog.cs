using System.Globalization;

namespace Fufucode.Fui;

internal enum FuiSettingKind
{
    Choice,
    Toggle,
    MultiSelect,
    Number,
    Text,
    KeyBinding
}

internal sealed record FuiSettingOption(string Value, string Label);

internal sealed record FuiSettingDefinition(
    string Key,
    string Group,
    string Label,
    FuiSettingKind Kind,
    IReadOnlyList<FuiSettingOption> Options,
    bool RestartRequired,
    Func<FuiSettings, string> Read,
    Func<FuiSettings, string, FuiSettings>? Apply = null,
    string? KeyAction = null,
    string? InputHint = null);

internal sealed record FuiStatusSegment(string Id, string Label);

internal static class FuiStatusSegmentCatalog
{
    internal static readonly FuiStatusSegment[] All =
    [
        new("model", "模型"),
        new("project", "项目"),
        new("runtime", "运行时"),
        new("queue", "队列"),
        new("subagents", "子代理"),
        new("usage", "用量")
    ];

    internal static readonly IReadOnlyList<string> DefaultEnabled = Array.AsReadOnly(All.Select(item => item.Id).ToArray());
    internal static FuiStatusSegment? Find(string id) => All.FirstOrDefault(item => item.Id == id);

    internal static FuiSettings Toggle(FuiSettings settings, string id)
    {
        if (Find(id) is null) return settings;
        var enabled = settings.StatusSegments.Contains(id, StringComparer.Ordinal);
        var segments = enabled
            ? settings.StatusSegments.Where(item => item != id).ToArray()
            : settings.StatusSegments.Concat([id]).ToArray();
        return settings with { StatusSegments = segments };
    }
}

internal static class FuiSettingCatalog
{
    internal static readonly string[] ThemeValues = ["auto", "dark", "light", "mono"];
    internal static readonly string[] HyperlinkValues = ["auto", "on", "off"];
    internal static readonly string[] NotificationValues = ["auto", "off", "on"];
    internal static readonly string[] EmojiValues = ["auto", "off"];
    internal static readonly string[] ComposerShapeValues = ["box", "band", "rail", "borderless"];
    internal static readonly string[] ToolDetailValues = ["collapsed", "compact", "detailed"];
    internal static readonly string[] PlanDockValues = ["compact", "expanded", "hide"];
    internal static readonly string[] WheelLinesValues = ["0", "1", "2", "3", "4", "5", "6"];
    internal static readonly string[] SidePanelTabValues = FuiSidePanelCatalog.All.Select(t => t.Id).ToArray();
    internal static readonly string[] EnterSchemeValues = FuiEnterProfiles.Ids;

    internal static readonly IReadOnlyList<FuiSettingDefinition> Definitions = Build();

    internal static readonly string[] Groups =
        ["外观", "阅读", "编辑", "侧栏", "终端", "状态栏", "按键"];

    internal static FuiSettingDefinition? Find(string key) =>
        Definitions.FirstOrDefault(item => item.Key == key);

    internal static FuiSettings Cycle(FuiSettings settings, FuiSettingDefinition definition)
    {
        if (definition.Apply is null ||
            definition.Kind is FuiSettingKind.MultiSelect or FuiSettingKind.KeyBinding or FuiSettingKind.Number or FuiSettingKind.Text ||
            definition.Options.Count == 0)
            return settings;
        var current = definition.Read(settings);
        var index = definition.Options.FindIndex(option => option.Value == current);
        var next = definition.Options[(index + 1 + definition.Options.Count) % definition.Options.Count].Value;
        return definition.Apply(settings, next);
    }

    internal static FuiSettings Set(FuiSettings settings, FuiSettingDefinition definition, string value) =>
        definition.Apply?.Invoke(settings, value) ?? settings;

    internal static string GroupValue(FuiSettings settings, FuiSettingDefinition definition) =>
        definition.Kind switch
        {
            FuiSettingKind.MultiSelect => string.Join(" · ",
                FuiStatusSegmentCatalog.All.Where(item => settings.StatusSegments.Contains(item.Id, StringComparer.Ordinal))
                    .Select(item => item.Label)),
            _ => definition.Options.FirstOrDefault(option => option.Value == definition.Read(settings)) is { } option
                ? $"{option.Label} ({option.Value})"
                : definition.Read(settings)
        };

    internal static string Description(FuiSettingDefinition definition)
    {
        var restart = definition.RestartRequired ? " · 需新进程" : "";
        return $"{definition.Group}{restart} · {FuiSettingCatalog.Detail(definition.Key)}";
    }

    internal static string Detail(string key) => key switch
    {
        "theme" => "跟随终端、深色、浅色或单色。当前帧立即重绘。",
        "show-thinking" => "显示或隐藏正文中的思考块。",
        "expand-tools" => "工具卡片默认折叠；可切换紧凑预览或详细正文。Ctrl+O 详细，Alt+H 紧凑。",
        "plan-dock" => "输入框上方待办/计划底栏显示方式：紧凑、展开或隐藏。",
        "timeline-page-size" => "侧栏会话刻度每页显示条数（6–40，默认 16；支持直接输入修改）。",
        "hyperlinks" => "自动按终端/复用器能力处理，或强制开启/关闭 OSC 8 链接。",
        "desktop-notifications" => "回合完成或失败后的终端协议通知。环境变量可强制关闭。",
        "status-segments" => "选择底部状态栏显示的分段；搜索时会显示全部候选。",
        "compact-cards" => "使用卡片角色边框；关闭后改用紧凑行。",
        "copy-on-select" => "默认关闭：选中对话文字仅高亮，按 Ctrl+C / Ctrl+Shift+C / 右键复制；开启后松手自动复制。",
        "mouse-wheel" => "滚轮滚动对话与侧栏；关闭后仍保留鼠标点击。",
        "wheel-lines" => "每次滚轮事件移动行数（0–20，支持直接输入；0 为 OMP 速度曲线自动加速 1→6 行，Alt+滚轮 ×5）。",
        "large-paste-lines" => "触发大粘贴处理菜单的最小行数（20–2000，默认 100；支持直接输入）。",
        "max-draft-rows" => "输入框自动增高的最大可见行数（2–16，默认 6；支持直接输入）。",
        "auto-title" => "首轮回复完成后自动为未命名会话生成标题并写入数据库与终端页签。",
        "title-model" => "自动命名使用的模型 ID；留空或 default 表示跟随当前会话主模型（支持直接输入或从列表选择）。",
        "emoji-autocomplete" => "输入已知短码时显示本地 Emoji 候选；关闭后保留原始冒号文本。",
        "vim-mode" => "启用 Insert/Normal 模式；Normal 只支持文档列出的基础动作。",
        "composer-shape" => "输入区外框：OMP 风格圆角框、状态带、强调轨或极简无框。",
        "enter-scheme" => "选择 Enter 发送或 Enter 换行方案；Alt+Enter 与 Ctrl+J 始终换行。",
        "show-welcome" => "空会话时显示 FUI/FUMO 欢迎标识与可点击快捷提示。",
        "left-panel-open" => "左侧栏默认打开状态（快捷键 Ctrl+Alt+L）。",
        "left-panel-tab" => "左侧栏默认显示的页签（信息/计划/变更/上下文/工具/大纲/链接/代理）。",
        "left-panel-ratio" => "左侧栏宽度比例（0.15–0.55 或输入如 28%；支持直接输入或拖动分割线）。",
        "left-panel-timeline" => "左侧栏内贴近对话区的会话刻度条开关。",
        "right-panel-open" => "右侧栏默认打开状态（快捷键 Ctrl+Alt+R）。",
        "right-panel-tab" => "右侧栏默认显示的页签。",
        "right-panel-ratio" => "右侧栏宽度比例（0.15–0.55 或输入如 30%；支持直接输入或拖动分割线）。",
        "right-panel-timeline" => "右侧栏内贴近对话区的会话刻度条开关。",
        "keys" => "全部可自定义安全快捷键；支持 Ctrl+Alt / Ctrl+Shift / Alt / F4–F12。",
        _ => key.StartsWith("key.", StringComparison.Ordinal)
            ? "安全动作按键；支持直接按键录制或 /config set 修改，冲突与保留键会被拒绝。"
            : ""
    };

    internal static IReadOnlyList<FuiSettingOption> OptionsFor(FuiSettingDefinition definition)
    {
        if (definition.Kind != FuiSettingKind.MultiSelect) return definition.Options;
        return FuiStatusSegmentCatalog.All.Select(item => new FuiSettingOption(item.Id, item.Label)).ToArray();
    }

    internal static string Help(FuiSettings settings)
    {
        var lines = new List<string>();
        foreach (var group in Groups)
        {
            var definitions = Definitions.Where(item => item.Group == group).ToArray();
            if (definitions.Length == 0) continue;
            lines.Add(group);
            lines.AddRange(definitions.Select(item => $"  {item.Label} = {GroupValue(settings, item)}"));
        }
        return string.Join('\n', lines);
    }

    private static IReadOnlyList<FuiSettingDefinition> Build()
    {
        var list = new List<FuiSettingDefinition>
        {
            new("theme", "外观", "主题", FuiSettingKind.Choice,
                Options(ThemeValues, ("auto", "自动"), ("dark", "深色"), ("light", "浅色"), ("mono", "单色")),
                false, settings => settings.Theme, (settings, value) => settings with { Theme = value }),
            new("show-thinking", "阅读", "显示思考", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "显示"), ("false", "隐藏")),
                false, settings => settings.ShowThinking ? "true" : "false",
                (settings, value) => settings with { ShowThinking = value == "true" }),
            new("expand-tools", "阅读", "工具卡片", FuiSettingKind.Choice,
                Options(ToolDetailValues, ("collapsed", "折叠"), ("compact", "紧凑展开"), ("detailed", "详细展开")),
                false, settings => settings.ToolDetail,
                (settings, value) => settings with { ToolDetail = value }),
            new("compact-cards", "阅读", "紧凑卡片", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "卡片"), ("false", "紧凑行")),
                false, settings => settings.CompactCards ? "true" : "false",
                (settings, value) => settings with { CompactCards = ParseBool(value, "compact-cards") }),
            new("plan-dock", "阅读", "待办底栏", FuiSettingKind.Choice,
                Options(PlanDockValues, ("compact", "紧凑"), ("expanded", "展开"), ("hide", "隐藏")),
                false, settings => settings.PlanDockMode,
                (settings, value) => settings with { PlanDockMode = value }),
            new("timeline-page-size", "阅读", "刻度每页条数", FuiSettingKind.Number,
                [], false,
                settings => settings.TimelinePageSize.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings with { TimelinePageSize = ParseIntRange(value, 6, 40, "刻度每页条数") },
                InputHint: "输入整数 6–40（默认 16）"),
            new("copy-on-select", "编辑", "选中自动复制", FuiSettingKind.Toggle,
                Options(["false", "true"], ("false", "关闭（手动复制）"), ("true", "开启（松手复制）")),
                false, settings => settings.CopyOnSelect ? "true" : "false",
                (settings, value) => settings with { CopyOnSelect = ParseBool(value, "copy-on-select") }),
            new("large-paste-lines", "编辑", "大粘贴弹窗阈值", FuiSettingKind.Number,
                [], false,
                settings => settings.LargePasteLines.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings with { LargePasteLines = ParseIntRange(value, 20, 2000, "大粘贴弹窗阈值") },
                InputHint: "输入整数 20–2000（默认 100 行）"),
            new("max-draft-rows", "编辑", "输入框最大行数", FuiSettingKind.Number,
                [], false,
                settings => settings.MaxDraftRows.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings with { MaxDraftRows = ParseIntRange(value, 2, 16, "输入框最大行数") },
                InputHint: "输入整数 2–16（默认 6 行）"),
            new("left-panel-open", "侧栏", "左侧栏默认打开", FuiSettingKind.Toggle,
                Options(["false", "true"], ("false", "关闭"), ("true", "打开")),
                false, settings => settings.SidePanelOpen ? "true" : "false",
                (settings, value) => settings with { SidePanelOpen = ParseBool(value, "left-panel-open") }),
            new("left-panel-tab", "侧栏", "左侧栏默认页签", FuiSettingKind.Choice,
                FuiSidePanelCatalog.All.Select(t => new FuiSettingOption(t.Id, t.Title)).ToArray(),
                false, settings => settings.SidePanelId,
                (settings, value) => settings with { SidePanelId = FuiSidePanelCatalog.NormalizeId(value) }),
            new("left-panel-ratio", "侧栏", "左侧栏宽度比例", FuiSettingKind.Number,
                [], false,
                settings => Math.Round(settings.SidePanelRatio, 3).ToString("0.###", CultureInfo.InvariantCulture),
                (settings, value) => settings with { SidePanelRatio = ParseRatio(value, "左侧栏宽度比例") },
                InputHint: "输入小数 0.15–0.55 或百分比 15%–55%（默认 0.28）"),
            new("left-panel-timeline", "侧栏", "左侧栏会话刻度", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "展开"), ("false", "收起")),
                false, settings => settings.SidePanelTimeline ? "true" : "false",
                (settings, value) => settings with { SidePanelTimeline = ParseBool(value, "left-panel-timeline") }),
            new("right-panel-open", "侧栏", "右侧栏默认打开", FuiSettingKind.Toggle,
                Options(["false", "true"], ("false", "关闭"), ("true", "打开")),
                false, settings => settings.RightPanelOpen ? "true" : "false",
                (settings, value) => settings with { RightPanelOpen = ParseBool(value, "right-panel-open") }),
            new("right-panel-tab", "侧栏", "右侧栏默认页签", FuiSettingKind.Choice,
                FuiSidePanelCatalog.All.Select(t => new FuiSettingOption(t.Id, t.Title)).ToArray(),
                false, settings => settings.RightPanelId,
                (settings, value) => settings with { RightPanelId = FuiSidePanelCatalog.NormalizeId(value) }),
            new("right-panel-ratio", "侧栏", "右侧栏宽度比例", FuiSettingKind.Number,
                [], false,
                settings => Math.Round(settings.RightPanelRatio, 3).ToString("0.###", CultureInfo.InvariantCulture),
                (settings, value) => settings with { RightPanelRatio = ParseRatio(value, "右侧栏宽度比例") },
                InputHint: "输入小数 0.15–0.55 或百分比 15%–55%（默认 0.28）"),
            new("right-panel-timeline", "侧栏", "右侧栏会话刻度", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "展开"), ("false", "收起")),
                false, settings => settings.RightPanelTimeline ? "true" : "false",
                (settings, value) => settings with { RightPanelTimeline = ParseBool(value, "right-panel-timeline") }),
            new("hyperlinks", "终端", "超链接", FuiSettingKind.Choice,
                Options(HyperlinkValues, ("auto", "自动"), ("on", "开启"), ("off", "关闭")),
                false, settings => settings.Hyperlinks, (settings, value) => settings with { Hyperlinks = value }),
            new("desktop-notifications", "终端", "桌面通知", FuiSettingKind.Choice,
                Options(NotificationValues, ("auto", "自动"), ("off", "关闭"), ("on", "开启")),
                false, settings => settings.DesktopNotifications,
                (settings, value) => settings with { DesktopNotifications = value }),
            new("mouse-wheel", "终端", "鼠标滚轮", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "开启"), ("false", "关闭")),
                false, settings => settings.MouseWheel ? "true" : "false",
                (settings, value) => settings with { MouseWheel = ParseBool(value, "mouse-wheel") }),
            new("wheel-lines", "终端", "滚轮行数", FuiSettingKind.Number,
                Options(WheelLinesValues, ("0", "自动加速"), ("1", "1 行"), ("2", "2 行"),
                    ("3", "3 行"), ("4", "4 行"), ("5", "5 行"), ("6", "6 行")),
                false, settings => settings.WheelLines.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings with { WheelLines = ParseIntRange(value, 0, 20, "滚轮行数") },
                InputHint: "输入整数 0–20（0 = OMP 自动加速）"),
            new("auto-title", "终端", "自动命名会话", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "开启"), ("false", "关闭")),
                false, settings => settings.AutoTitle ? "true" : "false",
                (settings, value) => settings with { AutoTitle = ParseBool(value, "auto-title") }),
            new("title-model", "终端", "会话命名模型", FuiSettingKind.Text,
                [], false,
                settings => string.IsNullOrWhiteSpace(settings.TitleModel) ? "跟随主对话模型" : settings.TitleModel,
                (settings, value) => settings with
                {
                    TitleModel = value.Trim() is "" or "default" or "跟随主对话模型" ? "" : value.Trim()
                },
                InputHint: "输入模型 ID，或留空/输入 default 跟随主对话模型"),
            new("emoji-autocomplete", "编辑", "Emoji 短码", FuiSettingKind.Choice,
                Options(EmojiValues, ("auto", "自动"), ("off", "关闭")),
                false, settings => settings.EmojiAutocomplete,
                (settings, value) => settings with { EmojiAutocomplete = value }),
            new("vim-mode", "编辑", "Vim 模式", FuiSettingKind.Toggle,
                Options(["false", "true"], ("false", "关闭"), ("true", "开启")),
                false, settings => settings.VimMode ? "true" : "false",
                (settings, value) => settings with { VimMode = value == "true" }),
            new("composer-shape", "外观", "输入框样式", FuiSettingKind.Choice,
                Options(ComposerShapeValues, ("box", "圆角框"), ("band", "状态带"), ("rail", "强调轨"), ("borderless", "无框")),
                false, settings => settings.ComposerShape, (settings, value) => settings with { ComposerShape = value }),
            new("enter-scheme", "按键", "Enter 方案", FuiSettingKind.Choice,
                Options(EnterSchemeValues, ("newline", "Enter 换行 (Ctrl+Enter 提交/插队)"), ("send", "Enter 发送")),
                false, settings => settings.EnterScheme, (settings, value) => settings with { EnterScheme = value }),
            new("show-welcome", "外观", "欢迎标识", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "显示"), ("false", "隐藏")),
                false, settings => settings.ShowWelcome ? "true" : "false",
                (settings, value) => settings with { ShowWelcome = value == "true" }),
            new("status-segments", "状态栏", "状态分段", FuiSettingKind.MultiSelect,
                FuiStatusSegmentCatalog.All.Select(item => new FuiSettingOption(item.Id, item.Label)).ToArray(),
                false, settings => string.Join(',', settings.StatusSegments),
                (settings, value) => FuiStatusSegmentCatalog.Toggle(settings, value))
        };

        foreach (var action in FuiKeyBindingCatalog.All)
        {
            list.Add(new("key." + action.Id, "按键", action.Label, FuiSettingKind.KeyBinding,
                [], false, settings => FuiKeyBindingCatalog.TryResolve(settings.Keybindings, action.Id,
                    out var chord, out _) ? chord.Format() : "无效", KeyAction: action.Id));
        }
        return list;
    }

    private static FuiSettingOption[] Options(IReadOnlyList<string> values,
        params (string Value, string Label)[] labels) =>
        values.Select(value => new FuiSettingOption(value,
            labels.FirstOrDefault(item => item.Value == value).Label ?? value)).ToArray();

    private static bool ParseBool(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "on" or "yes" or "开启" or "是" or "打开" => true,
        "false" or "0" or "off" or "no" or "关闭" or "否" => false,
        _ => throw new ArgumentException($"{key} 只能设为 true / false（当前输入：{raw}）。")
    };

    private static int ParseIntRange(string raw, int min, int max, string label)
    {
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException($"{label} 必须是整数（范围 {min}–{max}）。");
        if (value < min || value > max)
            throw new ArgumentException($"{label} 超出范围：请输入 {min}–{max} 之间的整数。");
        return value;
    }

    private static double ParseRatio(string raw, string label)
    {
        var trimmed = raw.Trim();
        var isPercent = trimmed.EndsWith('%');
        if (isPercent) trimmed = trimmed[..^1].Trim();
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new ArgumentException($"{label} 格式无效：请输入 0.15–0.55 或 15%–55%。");
        if (isPercent || value > 1.0) value /= 100.0;
        if (value < FuiSidePanelCatalog.MinRatio || value > FuiSidePanelCatalog.MaxRatio)
            throw new ArgumentException($"{label} 超出范围：请输入 {FuiSidePanelCatalog.MinRatio:0.##}–{FuiSidePanelCatalog.MaxRatio:0.##}（15%–55%）。");
        return Math.Round(value, 3);
    }
}

internal static class FuiStatusLine
{
    internal sealed record Snapshot(string Project, string Model, string Runtime, int Queue,
        int RunningSubagents, int TotalSubagents, string? Usage, string? ThinkingLevel = null,
        string? ExecutionMode = null, long? ContextWindow = null);

    internal static string Segments(FuiSettings settings, Snapshot snapshot)
    {
        var values = new List<string>(4);
        foreach (var id in FuiStatusSegmentCatalog.All.Select(item => item.Id)
                     .Where(id => settings.StatusSegments.Contains(id, StringComparer.Ordinal)))
        {
            var value = id switch
            {
                "model" => "⬢ " + Clip(snapshot.Model),
                "project" => "▸ " + Clip(snapshot.Project),
                "runtime" => snapshot.Runtime,
                "queue" => "⇥ " + snapshot.Queue,
                "subagents" => snapshot.TotalSubagents == 0
                    ? "◇ 0"
                    : $"◇ {snapshot.RunningSubagents}/{snapshot.TotalSubagents}",
                "usage" => string.IsNullOrWhiteSpace(snapshot.Usage) ? "∑ ?" : "∑ " + snapshot.Usage,
                _ => ""
            };
            if (value.Length != 0) values.Add(value);
        }
        if (!string.IsNullOrWhiteSpace(snapshot.ThinkingLevel))
            values.Insert(Math.Min(1, values.Count), "◒ " + FuiThinkingLevels.Format(snapshot.ThinkingLevel));
        if (!string.IsNullOrWhiteSpace(snapshot.ExecutionMode))
            values.Insert(Math.Min(2, values.Count), "▣ " + FuiPermissionModes.Label(snapshot.ExecutionMode));
        if (snapshot.ContextWindow is > 0)
            values.Add("◫ " + FuiProviderSetup.CompactTokens(snapshot.ContextWindow.Value));
        return string.Join(" · ", values);
    }

    private static string Clip(string value) => TerminalText.Clip(value, 28, tail: true);
}

internal static class ListExtensions
{
    internal static int FindIndex<T>(this IReadOnlyList<T> items, Func<T, bool> predicate)
    {
        for (var i = 0; i < items.Count; i++)
            if (predicate(items[i])) return i;
        return -1;
    }
}
