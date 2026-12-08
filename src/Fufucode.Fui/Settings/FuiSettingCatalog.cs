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
    internal static readonly string[] BorderColorValues = FuiBorderColors.PresetIds;
    internal static readonly string[] HyperlinkValues = ["auto", "on", "off"];
    internal static readonly string[] NotificationValues = ["auto", "off", "on"];
    internal static readonly string[] EmojiValues = ["auto", "off"];
    internal static readonly string[] ComposerShapeValues = ["box", "band", "rail", "borderless"];
    internal static readonly string[] ToolDetailValues = ["collapsed", "compact", "detailed"];
    internal static readonly string[] PlanDockValues = ["compact", "expanded", "hide"];
    internal static readonly string[] WheelLinesValues = ["0", "1", "2", "3", "4", "5", "6"];
    internal static readonly string[] SidePanelTabValues = FuiSidePanelCatalog.All.Select(t => t.Id).ToArray();
    internal static readonly string[] EnterSchemeValues = FuiEnterProfiles.Ids;
    internal static readonly string[] MathSyntaxValues = ["latex", "typst"];
    internal static readonly string[] InlineMathModeValues = ["auto", "sixel", "unicode"];
    internal static readonly string[] MathColorModeValues = ["explicit", "semantic", "mono"];
    internal static readonly string[] TikzRendererValues = ["builtin", "auto", "tex", "typst"];
    internal static readonly string[] GraphicsModeValues = ["auto", "sixel", "off"];
    internal static readonly string[] AutoTitleModeValues = ["first", "every", "semi", "off"];
    internal static readonly string[] AutoTitleIntervalValues = ["1", "2", "3", "5", "8", "10"];
    internal static readonly string[] ExitWhileRunningValues = ["ask", "background", "stop"];
    internal static readonly string[] SoundPresetValues = FuiAudioPlayer.PresetIds;

    internal sealed record FuiSettingCategory(
        string Id,
        string Icon,
        string Title,
        string Description,
        IReadOnlyList<string> SettingKeys);

    internal static readonly IReadOnlyList<FuiSettingDefinition> Definitions = Build();

    internal static readonly string[] Groups =
        ["外观", "阅读", "排版与公式", "编辑", "侧栏", "通知与提示音", "终端", "状态栏", "按键"];

    private static readonly IReadOnlyList<FuiSettingCategory> BuiltInCategories =
    [
        new("appearance", "🎨", "外观与主题",
            "主题明暗、TrueColor 框线调色板、输入框样式与欢迎标识",
            ["theme", "border-color", "composer-shape", "show-welcome"]),
        new("rendering", "✦", "渲染与能力",
            "一键解锁全部渲染能力、Sixel 图形协议、公式/TikZ/Typst、Markdown 排版、超链接与图表扩展开关",
            ["graphics-mode", "tikz-renderer", "inline-math-mode", "math-color-mode", "math-syntax",
             "math-scale", "math-brightness", "markdown-typographer", "markdown-numbered-headings",
             "markdown-code-line-numbers", "hyperlinks"]),
        new("reading", "📖", "阅读与侧栏",
            "思考块、工具卡片展开、紧凑卡片、待办底栏与左右双侧栏默认布局",
            ["show-thinking", "expand-tools", "compact-cards", "plan-dock", "timeline-page-size",
             "left-panel-open", "left-panel-tab", "left-panel-ratio", "left-panel-timeline",
             "right-panel-open", "right-panel-tab", "right-panel-ratio", "right-panel-timeline"]),
        new("editing", "✎", "编辑与输入",
            "Enter 发送/换行方案、Vim 模式、选中自动复制、Emoji 短码、大粘贴与输入框高度",
            ["enter-scheme", "vim-mode", "copy-on-select", "emoji-autocomplete", "large-paste-lines", "max-draft-rows"]),
        new("notifications", "♪", "通知与提示音",
            "桌面通知开关、完成/问答审批/报错崩溃/后台任务的独立提示音与一键试听选色",
            ["desktop-notifications", "notification-sound", "sound-complete", "sound-attention", "sound-error", "sound-background"]),
        new("terminal", "▣", "终端与状态栏",
            "状态栏分段、鼠标滚轮速度、会话命名模式、重命名回合间隔、命名模型与退出策略",
            ["status-segments", "mouse-wheel", "wheel-lines", "exit-while-running", "auto-title", "auto-title-interval", "title-model"]),
        new("keys", "⌨", "快捷键",
            "全部可自定义安全快捷键（支持直接按键录制与冲突校验）",
            FuiKeyBindingCatalog.All.Select(a => "key." + a.Id).ToArray())
    ];

    /// <summary>
    /// Forward-compatible category resolver: returns all built-in categories and automatically discovers
    /// any newly added settings/groups so future FUI features surface cleanly without manual hub wiring.
    /// </summary>
    internal static IReadOnlyList<FuiSettingCategory> ResolveCategories()
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<FuiSettingCategory>(BuiltInCategories.Count + 2);
        foreach (var cat in BuiltInCategories)
        {
            var keys = cat.SettingKeys.Where(k => Find(k) is not null).ToArray();
            if (keys.Length == 0) continue;
            foreach (var k in keys) claimed.Add(k);
            result.Add(cat with { SettingKeys = keys });
        }
        foreach (var orphanGroup in Definitions.Where(d => !claimed.Contains(d.Key)).GroupBy(d => d.Group))
        {
            result.Add(new(
                "group:" + orphanGroup.Key,
                "◆",
                orphanGroup.Key,
                $"{orphanGroup.Key} 相关配置项",
                orphanGroup.Select(d => d.Key).ToArray()));
        }
        return result;
    }

    internal static FuiSettingCategory? FindCategory(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
        var norm = idOrAlias.Trim().ToLowerInvariant();
        var aliasTarget = norm switch
        {
            "appearance" or "外观" or "外观与主题" => "appearance",
            "rendering" or "render" or "渲染" or "渲染与能力" or "排版" or "排版与公式" => "rendering",
            "reading" or "阅读" or "阅读与侧栏" or "侧栏" or "panel" or "sidebar" => "reading",
            "editing" or "edit" or "编辑" or "编辑与输入" or "输入" => "editing",
            "notifications" or "notify" or "sound" or "audio" or "通知" or "提示音" or "通知与提示音" or "声音" => "notifications",
            "terminal" or "终端" or "终端与状态栏" or "状态栏" => "terminal",
            "keys" or "key" or "keymap" or "快捷键" or "按键" => "keys",
            _ => norm
        };
        return ResolveCategories().FirstOrDefault(c =>
            string.Equals(c.Id, aliasTarget, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Title, idOrAlias.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsRenderMaxEnabled(FuiSettings s) =>
        s.Theme != "mono" &&
        s.GraphicsMode != "off" &&
        s.TikzRenderer is "auto" or "tex" &&
        s.InlineMathMode == "sixel" &&
        s.MathColorMode == "semantic" &&
        s.MarkdownTypographer &&
        s.MarkdownNumberedHeadings &&
        s.MarkdownCodeLineNumbers &&
        s.Hyperlinks == "on";

    internal static FuiSettings ApplyRenderPreset(FuiSettings s, string preset) => preset.Trim().ToLowerInvariant() switch
    {
        "max" or "full" or "all" => s with
        {
            Theme = s.Theme == "mono" ? "auto" : s.Theme,
            GraphicsMode = s.GraphicsMode == "off" ? "auto" : s.GraphicsMode,
            TikzRenderer = "auto",
            InlineMathMode = "sixel",
            MathColorMode = "semantic",
            MarkdownTypographer = true,
            MarkdownNumberedHeadings = true,
            MarkdownCodeLineNumbers = true,
            Hyperlinks = "on"
        },
        "balanced" or "default" => s with
        {
            GraphicsMode = "auto",
            TikzRenderer = "auto",
            InlineMathMode = "auto",
            MathColorMode = "explicit",
            MarkdownTypographer = false,
            MarkdownNumberedHeadings = false,
            MarkdownCodeLineNumbers = true,
            Hyperlinks = "auto"
        },
        "minimal" or "text" or "lite" => s with
        {
            GraphicsMode = "off",
            TikzRenderer = "builtin",
            InlineMathMode = "unicode",
            MathColorMode = "mono",
            MarkdownTypographer = false,
            MarkdownNumberedHeadings = false,
            MarkdownCodeLineNumbers = false,
            Hyperlinks = "off"
        },
        _ => throw new ArgumentException($"未知渲染预设：{preset}。可选：max、balanced、minimal。")
    };

    internal static string CategoryPreview(FuiSettingCategory category, FuiSettings s) => category.Id switch
    {
        "appearance" => $"{s.Theme} · {FuiBorderColors.FormatLabel(s.BorderColor)} · {s.ComposerShape}",
        "rendering" => (IsRenderMaxEnabled(s) ? "全能力已解锁" : $"图形 {s.GraphicsMode} · 公式 {s.InlineMathMode}/{s.MathColorMode}") +
            $" · TikZ {s.TikzRenderer}",
        "reading" => $"思考 {(s.ShowThinking ? "开" : "关")} · 工具 {s.ToolDetail} · 侧栏 {(s.SidePanelOpen || s.RightPanelOpen ? "默认开" : "默认关")}",
        "editing" => $"{(s.EnterScheme == FuiEnterProfiles.IdleSendId ? "Enter发送" : "Enter换行")} · Vim {(s.VimMode ? "开" : "关")} · {s.MaxDraftRows}行",
        "notifications" => $"声音 {(s.NotificationSound ? "开" : "关")} · 完成 {FuiAudioPlayer.LabelFor(s.SoundOnComplete)} · 确认 {FuiAudioPlayer.LabelFor(s.SoundOnAttention)}",
        "terminal" => $"滚轮 {(s.MouseWheel ? (s.WheelLines == 0 ? "自动" : $"{s.WheelLines}行") : "关")} · 命名 {AutoTitleModeLabel(s.AutoTitleMode, s.AutoTitleInterval)}",
        "keys" => $"{category.SettingKeys.Count} 项快捷键",
        _ => $"{category.SettingKeys.Count} 项配置"
    };

    private static readonly IReadOnlyDictionary<string, string> KeyAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["borderColor"] = "border-color",
            ["border"] = "border-color",
            ["line-color"] = "border-color",
            ["lineColor"] = "border-color",
            ["frame-color"] = "border-color",
            ["frameColor"] = "border-color",
            ["mathSyntax"] = "math-syntax",
            ["inlineMathMode"] = "inline-math-mode",
            ["mathColorMode"] = "math-color-mode",
            ["mathScale"] = "math-scale",
            ["math-size"] = "math-scale",
            ["mathSize"] = "math-scale",
            ["mathBrightness"] = "math-brightness",
            ["tikzRenderer"] = "tikz-renderer",
            ["graphicsMode"] = "graphics-mode",
            ["graphics"] = "graphics-mode",
            ["sixel"] = "graphics-mode",
            ["markdownTypographer"] = "markdown-typographer",
            ["markdownNumberedHeadings"] = "markdown-numbered-headings",
            ["markdownCodeLineNumbers"] = "markdown-code-line-numbers",
            ["notificationSound"] = "notification-sound",
            ["sound"] = "notification-sound",
            ["soundOnComplete"] = "sound-complete",
            ["soundOnAttention"] = "sound-attention",
            ["soundOnError"] = "sound-error",
            ["soundOnBackground"] = "sound-background",
            ["autoTitleMode"] = "auto-title",
            ["auto-title-mode"] = "auto-title",
            ["autoTitleInterval"] = "auto-title-interval",
            ["title-interval"] = "auto-title-interval",
            ["titleInterval"] = "auto-title-interval",
            ["exitWhileRunning"] = "exit-while-running",
            ["exit-policy"] = "exit-while-running"
        };

    internal static string AutoTitleModeLabel(string mode, int interval = 1) => mode switch
    {
        "every" => interval <= 1 ? "全自动（每轮）" : $"全自动（每{interval}轮）",
        "semi" => "半自动",
        "off" => "全人工",
        _ => "混合（首轮AI）"
    };

    internal static FuiSettingDefinition? Find(string key)
    {
        if (KeyAliases.TryGetValue(key, out var canonical)) key = canonical;
        return Definitions.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
    }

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
            _ when definition.Key == "border-color" => FuiBorderColors.FormatLabel(settings.BorderColor),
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
        "border-color" => "结构线/边框配色（文字保持青/黄配色）。默认深蓝，支持交互式 TrueColor 调色板、RGB 滑条与任意 #RRGGBB；实时预览生效。",
        "show-thinking" => "显示或隐藏正文中的思考块。",
        "expand-tools" => "工具卡片默认折叠；可切换紧凑预览或详细正文。Ctrl+O 详细，Alt+H 紧凑。",
        "plan-dock" => "输入框上方待办/计划底栏显示方式：紧凑、展开或隐藏。",
        "timeline-page-size" => "侧栏会话刻度每页显示条数（6–40，默认 16；支持直接输入修改）。",
        "hyperlinks" => "自动按终端/复用器能力处理，或强制开启/关闭 OSC 8 链接。",
        "desktop-notifications" => "回合完成、需要人工确认或报错后的终端协议桌面通知。环境变量可强制关闭。",
        "notification-sound" => "总提示音开关（默认开启）：使用本机 Windows 音频合成播放独立音色，零外部依赖；可按事件分别选择音色或关闭。",
        "sound-complete" => "模型完成本轮回复时播放的提示音；按 Enter 打开音色试听列表，或按 ←→ 切换并立即试听。",
        "sound-attention" => "模型调用问答工具（ask_user）或请求审批/人工确认时播放的独立提示音；按 Enter 或 ←→ 即可试听并切换。",
        "sound-error" => "回合中途报错或 FUI 发生未捕获崩溃时播放的告警提示音；按 Enter 或 ←→ 即可试听并切换。",
        "sound-background" => "后台命令或子代理任务完成时播放的轻提示音；按 Enter 或 ←→ 即可试听并切换。",
        "status-segments" => "选择底部状态栏显示的分段；搜索时会显示全部候选。",
        "compact-cards" => "使用卡片角色边框；关闭后改用紧凑行。",
        "copy-on-select" => "默认关闭：选中对话文字仅高亮，按 Ctrl+C / Ctrl+Shift+C / 右键复制；开启后松手自动复制。",
        "mouse-wheel" => "滚轮滚动对话与侧栏；关闭后仍保留鼠标点击。",
        "wheel-lines" => "每次滚轮事件移动行数（0–20，支持直接输入；0 为 OMP 速度曲线自动加速 1→6 行，Alt+滚轮 ×5）。",
        "large-paste-lines" => "触发大粘贴处理菜单的最小行数（20–2000，默认 100；支持直接输入）。",
        "max-draft-rows" => "输入框自动增高的最大可见行数（2–16，默认 6；支持直接输入）。",
        "auto-title" => "会话命名模式：first（混合，默认：首轮后 AI 自动起名，之后交由人工修改）、every（全自动：首轮起名后每 X 回合由 AI 总结刷新，尊重人工改名锁定）、semi（半自动：不自动起名，输入 /rename 由 AI 总结重命名）或 off（全人工：/rename 直接手动改名，仍可用 /rename auto）。",
        "auto-title-interval" => "全自动（every）模式下，每完成多少个回合后触发 AI 总结刷新会话标题（1–20，默认 1；首轮未命名时仍立即命名）。",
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
        "math-syntax" => "默认公式语法：latex（默认，含化学 \\ce）或 typst（使用 Typst 数学引擎解析 $...$ 与 $$...$$；也可用 /math-syntax 切换）。",
        "inline-math-mode" => "行内公式渲染策略：auto（简单单行用清晰 Unicode，分式/矩阵/积分升级高清图形）、sixel（优先图形）或 unicode（纯字符）。",
        "math-color-mode" => "公式配色：explicit（仅按 \\color/\\textcolor 着色）、semantic（运算符/函数/数字自动语义着色）或 mono（纯单色）。",
        "math-scale" => "数学公式与 TikZ/Typst 图形字号缩放倍率（0.4–2.5 或 40%–250%，默认 1.0；也可用 /math-size 快速调节）。",
        "math-brightness" => "公式笔画清晰度与亮度增益（0.8–1.6，默认 1.15）。",
        "tikz-renderer" => "TikZ 绘图后端：builtin（默认 T1 纯 C# 引擎）、auto（T1 失败回退本机 TeX）、tex（T2 本机 TeX）或 typst（T3 Typst）。",
        "graphics-mode" => "终端像素图形协议：auto（按 DA1 探测 Sixel，否则自动降级 TrueColor 半块字符）、sixel（强制启用 Sixel）或 off（仅半块字符）；修改后立即生效。",
        "markdown-typographer" => "开启后将正文直引号、--、---、... 等美化为印刷标点（代码与公式内保持原样）。",
        "markdown-numbered-headings" => "开启后自动为 Markdown 各级标题添加 1. / 1.1 层级编号。",
        "markdown-code-line-numbers" => "在围栏代码块左侧显示行号栏与 {1,3-5} 高亮标记。",
        "keys" => "全部可自定义安全快捷键；支持 Ctrl+Alt / Ctrl+Shift / Alt / F4–F12。",
        _ => key.StartsWith("key.", StringComparison.Ordinal)
            ? "安全动作按键；支持直接按键录制或 /settings set 修改，冲突与保留键会被拒绝。"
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
            new("border-color", "外观", "框线配色", FuiSettingKind.Choice,
                FuiBorderColors.Presets.Select(p => new FuiSettingOption(p.Id, p.Label)).ToArray(),
                false, settings => settings.BorderColor,
                (settings, value) => settings with { BorderColor = ParseBorderColor(value) },
                InputHint: "输入预设（windows/gray/cyan/yellow/blue/green/purple/rose）或 #RRGGBB"),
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
            new("math-syntax", "排版与公式", "公式语法", FuiSettingKind.Choice,
                Options(MathSyntaxValues, ("latex", "LaTeX"), ("typst", "Typst")),
                false, settings => settings.MathSyntax,
                (settings, value) => settings with { MathSyntax = NormalizeOption(value, MathSyntaxValues, "公式语法") }),
            new("inline-math-mode", "排版与公式", "行内公式渲染", FuiSettingKind.Choice,
                Options(InlineMathModeValues, ("auto", "智能自动"), ("sixel", "高清图形"), ("unicode", "纯字符")),
                false, settings => settings.InlineMathMode,
                (settings, value) => settings with { InlineMathMode = NormalizeOption(value, InlineMathModeValues, "行内公式渲染") }),
            new("math-color-mode", "排版与公式", "公式配色模式", FuiSettingKind.Choice,
                Options(MathColorModeValues, ("explicit", "显式颜色"), ("semantic", "语义着色"), ("mono", "单色")),
                false, settings => settings.MathColorMode,
                (settings, value) => settings with { MathColorMode = NormalizeOption(value, MathColorModeValues, "公式配色模式") }),
            new("math-scale", "排版与公式", "公式缩放倍率", FuiSettingKind.Number,
                [], false,
                settings => Math.Round(settings.MathScale, 2).ToString("0.##", CultureInfo.InvariantCulture),
                (settings, value) => settings with { MathScale = ParseMathScale(value) },
                InputHint: "输入 0.4–2.5、40%–250% 或 xs/sm/md/lg/xl（默认 1.0）"),
            new("math-brightness", "排版与公式", "公式笔划亮度", FuiSettingKind.Number,
                [], false,
                settings => Math.Round(settings.MathBrightness, 2).ToString("0.##", CultureInfo.InvariantCulture),
                (settings, value) => settings with { MathBrightness = ParseFloatRange(value, 0.8, 1.6, "公式笔划亮度") },
                InputHint: "输入小数 0.8–1.6（默认 1.15）"),
            new("tikz-renderer", "排版与公式", "TikZ 绘图引擎", FuiSettingKind.Choice,
                Options(TikzRendererValues, ("builtin", "内置 T1"), ("auto", "智能回退"), ("tex", "本机 TeX T2"), ("typst", "Typst T3")),
                false, settings => settings.TikzRenderer,
                (settings, value) => settings with { TikzRenderer = NormalizeOption(value, TikzRendererValues, "TikZ 绘图引擎") }),
            new("graphics-mode", "排版与公式", "终端图形协议", FuiSettingKind.Choice,
                Options(GraphicsModeValues, ("auto", "自动探测"), ("sixel", "强制 Sixel"), ("off", "半块字符")),
                false, settings => settings.GraphicsMode,
                (settings, value) => settings with { GraphicsMode = NormalizeOption(value, GraphicsModeValues, "终端图形协议") }),
            new("markdown-typographer", "排版与公式", "排版标点美化", FuiSettingKind.Toggle,
                Options(["false", "true"], ("false", "关闭"), ("true", "开启")),
                false, settings => settings.MarkdownTypographer ? "true" : "false",
                (settings, value) => settings with { MarkdownTypographer = ParseBool(value, "markdown-typographer") }),
            new("markdown-numbered-headings", "排版与公式", "标题自动编号", FuiSettingKind.Toggle,
                Options(["false", "true"], ("false", "关闭"), ("true", "开启")),
                false, settings => settings.MarkdownNumberedHeadings ? "true" : "false",
                (settings, value) => settings with { MarkdownNumberedHeadings = ParseBool(value, "markdown-numbered-headings") }),
            new("markdown-code-line-numbers", "排版与公式", "代码块行号", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "显示"), ("false", "隐藏")),
                false, settings => settings.MarkdownCodeLineNumbers ? "true" : "false",
                (settings, value) => settings with { MarkdownCodeLineNumbers = ParseBool(value, "markdown-code-line-numbers") }),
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
            new("desktop-notifications", "通知与提示音", "桌面通知", FuiSettingKind.Choice,
                Options(NotificationValues, ("auto", "自动"), ("off", "关闭"), ("on", "开启")),
                false, settings => settings.DesktopNotifications,
                (settings, value) => settings with { DesktopNotifications = value }),
            new("notification-sound", "通知与提示音", "通知提示音", FuiSettingKind.Toggle,
                Options(["true", "false"], ("true", "开启"), ("false", "关闭")),
                false, settings => settings.NotificationSound ? "true" : "false",
                (settings, value) => settings with { NotificationSound = ParseBool(value, "notification-sound") }),
            new("sound-complete", "通知与提示音", "完成提示音", FuiSettingKind.Choice,
                SoundOptions(),
                false, settings => settings.SoundOnComplete,
                (settings, value) => settings with { SoundOnComplete = ParseSoundPreset(value, "完成提示音") }),
            new("sound-attention", "通知与提示音", "问答与审批提示音", FuiSettingKind.Choice,
                SoundOptions(),
                false, settings => settings.SoundOnAttention,
                (settings, value) => settings with { SoundOnAttention = ParseSoundPreset(value, "问答与审批提示音") }),
            new("sound-error", "通知与提示音", "报错与崩溃提示音", FuiSettingKind.Choice,
                SoundOptions(),
                false, settings => settings.SoundOnError,
                (settings, value) => settings with { SoundOnError = ParseSoundPreset(value, "报错与崩溃提示音") }),
            new("sound-background", "通知与提示音", "后台任务提示音", FuiSettingKind.Choice,
                SoundOptions(),
                false, settings => settings.SoundOnBackground,
                (settings, value) => settings with { SoundOnBackground = ParseSoundPreset(value, "后台任务提示音") }),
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
            new("exit-while-running", "终端", "退出时运行中任务", FuiSettingKind.Choice,
                Options(ExitWhileRunningValues, ("ask", "首次询问"), ("background", "后台继续"), ("stop", "停止任务")),
                false, settings => settings.ExitWhileRunning,
                (settings, value) => settings with { ExitWhileRunning = ParseExitWhileRunning(value) }),
            new("auto-title", "终端", "会话命名模式", FuiSettingKind.Choice,
                Options(AutoTitleModeValues,
                    ("first", "混合（首轮AI）"),
                    ("every", "全自动（每X轮）"),
                    ("semi", "半自动（/rename）"),
                    ("off", "全人工")),
                false, settings => settings.AutoTitleMode,
                (settings, value) => settings with { AutoTitleMode = ParseAutoTitleMode(value) }),
            new("auto-title-interval", "终端", "全自动重命名间隔", FuiSettingKind.Number,
                Options(AutoTitleIntervalValues,
                    ("1", "每 1 轮"), ("2", "每 2 轮"), ("3", "每 3 轮"),
                    ("5", "每 5 轮"), ("8", "每 8 轮"), ("10", "每 10 轮")),
                false, settings => settings.AutoTitleInterval.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings with { AutoTitleInterval = ParseIntRange(value, 1, 20, "全自动重命名间隔") },
                InputHint: "输入整数 1–20（全自动模式下每 X 回合刷新标题）"),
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

    private static FuiSettingOption[] SoundOptions() =>
        FuiAudioPlayer.Presets.Select(p => new FuiSettingOption(p.Id, p.Label)).ToArray();

    private static string ParseSoundPreset(string raw, string label)
    {
        if (FuiAudioPlayer.TryNormalizeId(raw, out var normalized))
            return normalized;
        throw new ArgumentException($"{label} 无效音色：{raw}（可选：{string.Join(" / ", FuiAudioPlayer.PresetIds)}）。");
    }

    private static string ParseExitWhileRunning(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "ask" or "prompt" or "询问" or "首次询问" => "ask",
        "background" or "bg" or "keep" or "后台" or "后台继续" => "background",
        "stop" or "cancel" or "停止" or "停止任务" => "stop",
        _ => throw new ArgumentException($"退出策略无效：{raw}（可选：ask / background / stop）。")
    };

    private static string ParseAutoTitleMode(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "first" or "hybrid" or "mix" or "mixed" or "default" or "true" or "1" or "on" or "yes" or "开启" or "混合" or "首轮" or "首轮自动" => "first",
        "every" or "auto" or "full" or "always" or "each" or "turn" or "全自动" or "每轮" or "每轮更新" => "every",
        "semi" or "semi-auto" or "half" or "半自动" => "semi",
        "false" or "0" or "off" or "no" or "manual" or "关闭" or "人工" or "全人工" => "off",
        _ => throw new ArgumentException($"会话命名模式无效：{raw}（可选：first / every / semi / off）。")
    };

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

    internal static double ParseMathScale(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("公式缩放倍率不能为空（请输入 0.4–2.5、40%–250% 或 xs/sm/md/lg/xl）。");

        switch (trimmed.ToLowerInvariant())
        {
            case "xs" or "tiny" or "极小": return 0.6;
            case "sm" or "small" or "compact" or "小" or "紧凑": return 0.8;
            case "md" or "normal" or "default" or "reset" or "标准" or "默认": return 1.0;
            case "lg" or "large" or "大": return 1.25;
            case "xl" or "huge" or "超大": return 1.5;
        }

        if (trimmed.EndsWith('%'))
        {
            var pctText = trimmed[..^1].Trim();
            if (!double.TryParse(pctText, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) || !double.IsFinite(pct))
                throw new ArgumentException($"公式缩放倍率百分比格式无效：{raw}（范围 40%–250%）。");
            var mult = pct / 100.0;
            if (mult < 0.4 - 1e-6 || mult > 2.5 + 1e-6)
                throw new ArgumentException($"公式缩放倍率超出范围：请输入 40%–250%（当前：{raw}）。");
            return Math.Round(Math.Clamp(mult, 0.4, 2.5), 2);
        }

        var numText = trimmed.TrimEnd('×', 'x', 'X').Trim();
        if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || !double.IsFinite(val))
            throw new ArgumentException($"公式缩放倍率格式无效：{raw}（请输入 0.4–2.5、40%–250% 或 xs/sm/md/lg/xl）。");
        if (val < 0.4 - 1e-6 || val > 2.5 + 1e-6)
            throw new ArgumentException($"公式缩放倍率超出范围：请输入 0.4–2.5（当前：{raw}）。");
        return Math.Round(Math.Clamp(val, 0.4, 2.5), 2);
    }

    private static double ParseFloatRange(string raw, double min, double max, string label)
    {
        var trimmed = raw.Trim().TrimEnd('×', 'x', 'X');
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new ArgumentException($"{label} 必须是数字（范围 {min:0.##}–{max:0.##}）。");
        if (value < min - 1e-6 || value > max + 1e-6)
            throw new ArgumentException($"{label} 超出范围：请输入 {min:0.##}–{max:0.##} 之间的数字。");
        return Math.Round(Math.Clamp(value, min, max), 2);
    }

    private static string ParseBorderColor(string raw)
    {
        if (FuiBorderColors.TryNormalize(raw, out var normalized))
            return normalized;
        throw new ArgumentException($"框线配色无效：{raw}（可选：{string.Join(" / ", FuiBorderColors.PresetIds)} 或 #RRGGBB）。");
    }

    private static string NormalizeOption(string raw, IReadOnlyList<string> allowed, string label)
    {
        var norm = raw.Trim().ToLowerInvariant();
        if (allowed.Contains(norm, StringComparer.Ordinal)) return norm;
        throw new ArgumentException($"{label} 无效值：{raw}（可选：{string.Join(" / ", allowed)}）。");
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
            values.Insert(Math.Min(1, values.Count), "◒ 思考:" + FuiThinkingLevels.ChineseLabel(snapshot.ThinkingLevel));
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
