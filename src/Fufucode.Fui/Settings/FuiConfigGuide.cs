using System.Globalization;
using System.Text;

namespace Fufucode.Fui;

/// <summary>
/// FUI 人类可读配置参考生成器：用于 <c>/settings show|export|set|reload|reset</c> 查看、导出带中文注释的
/// <c>settings.example.jsonc</c> 模板与配置项总览。
/// </summary>
internal static class FuiConfigGuide
{
    internal static string BuildAnnotatedTemplate(FuiSettings current)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("// FUI 配置文件参考模板（实际生效文件：fui/settings.json）");
        sb.AppendLine("// 支持 // 单行注释、/* */ 块注释与尾逗号；手动编辑保存后在 FUI 内执行 /settings reload 即可热重载。");
        sb.AppendLine("{");
        sb.AppendLine($"  \"version\": {FuiSettings.CurrentVersion},");
        sb.AppendLine();
        sb.AppendLine("  // === 外观 ===");
        sb.AppendLine($"  \"theme\": \"{current.Theme}\", // auto | dark | light | mono");
        sb.AppendLine($"  \"borderColor\": \"{current.BorderColor}\", // 结构线/边框主题色：blue(默认深蓝) | windows(跟随 Windows) | gray | cyan | yellow | green | purple | rose | #RRGGBB");
        sb.AppendLine($"  \"composerShape\": \"{current.ComposerShape}\", // box(圆角框) | band(状态带) | rail(强调轨) | borderless(无框)");
        sb.AppendLine($"  \"showWelcome\": {Bool(current.ShowWelcome)}, // 空会话显示欢迎界面与快捷入口");
        sb.AppendLine();
        sb.AppendLine("  // === 阅读与工具卡片 ===");
        sb.AppendLine($"  \"compactCards\": {Bool(current.CompactCards)}, // true=角色边框卡片, false=极简紧凑行");
        sb.AppendLine($"  \"showThinking\": {Bool(current.ShowThinking)}, // 正文是否显示思考内容");
        sb.AppendLine($"  \"toolDetail\": \"{current.ToolDetail}\", // collapsed(折叠分组) | compact(紧凑预览) | detailed(圆角详细盒框)");
        sb.AppendLine($"  \"planDockMode\": \"{current.PlanDockMode}\", // compact(紧凑) | expanded(展开) | hide(隐藏)");
        sb.AppendLine($"  \"timelinePageSize\": {current.TimelinePageSize}, // 侧栏会话刻度每页条数：6..40（默认 16）");
        sb.AppendLine();
        sb.AppendLine("  // === Markdown 排版、公式与绘图 ===");
        sb.AppendLine($"  \"mathSyntax\": \"{current.MathSyntax}\", // latex(默认，含 mhchem 化学) | typst(Typst 数学语法；也可通过 /math-syntax 切换)");
        sb.AppendLine($"  \"inlineMathMode\": \"{current.InlineMathMode}\", // auto(单行清晰 Unicode + 复杂公式高清图形) | sixel | unicode");
        sb.AppendLine($"  \"mathColorMode\": \"{current.MathColorMode}\", // explicit(按显式颜色命令) | semantic(运算符/函数语义着色) | mono(单色)");
        sb.AppendLine($"  \"mathScale\": {Math.Round(current.MathScale, 2).ToString("0.##", CultureInfo.InvariantCulture)}, // 公式字号缩放倍率：0.4..2.5（默认 1.0，可通过 /math-size 或 /settings 调节）");
        sb.AppendLine($"  \"mathBrightness\": {Math.Round(current.MathBrightness, 2).ToString("0.##", CultureInfo.InvariantCulture)}, // 公式笔画亮度增益：0.8..1.6（默认 1.15）");
        sb.AppendLine($"  \"tikzRenderer\": \"{current.TikzRenderer}\", // builtin(默认 T1 纯 C#) | auto(T1->T2) | tex(T2 本机 TeX) | typst(T3 Typst)");
        sb.AppendLine($"  \"graphicsMode\": \"{current.GraphicsMode}\", // auto(自动探测 Sixel，否则半块字符) | sixel(强制 Sixel) | off(仅半块字符)");
        sb.AppendLine($"  \"markdownTypographer\": {Bool(current.MarkdownTypographer)}, // 标点印刷美化（引号、破折号、省略号）");
        sb.AppendLine($"  \"markdownNumberedHeadings\": {Bool(current.MarkdownNumberedHeadings)}, // 自动为标题添加 1. / 1.1 编号");
        sb.AppendLine($"  \"markdownCodeLineNumbers\": {Bool(current.MarkdownCodeLineNumbers)}, // 围栏代码块显示行号栏与行高亮");
        sb.AppendLine();
        sb.AppendLine("  // === 编辑与剪贴板 ===");
        sb.AppendLine($"  \"copyOnSelect\": {Bool(current.CopyOnSelect)}, // false(默认)=选中仅高亮，按 Ctrl+C / Ctrl+Shift+C / 右键复制；true=松手自动复制");
        sb.AppendLine($"  \"enterScheme\": \"{current.EnterScheme}\", // newline(Enter换行, Ctrl+Enter提交/插队, Shift+Enter排队) | send(Enter发送)");
        sb.AppendLine($"  \"vimMode\": {Bool(current.VimMode)}, // 输入框 Insert/Normal 模式");
        sb.AppendLine($"  \"emojiAutocomplete\": \"{current.EmojiAutocomplete}\", // auto | off");
        sb.AppendLine($"  \"largePasteLines\": {current.LargePasteLines}, // 触发大粘贴处理菜单的行数阈值：20..2000（默认 100）");
        sb.AppendLine($"  \"maxDraftRows\": {current.MaxDraftRows}, // 输入框自动增高最大行数：2..16（默认 6）");
        sb.AppendLine();
        sb.AppendLine("  // === 左右双侧栏 ===");
        sb.AppendLine($"  \"sidePanelOpen\": {Bool(current.SidePanelOpen)}, // 左侧栏默认开关（默认快捷键 Ctrl+Alt+L）");
        sb.AppendLine($"  \"sidePanelId\": \"{current.SidePanelId}\", // info | plan | agents | jobs | context | changes");
        sb.AppendLine($"  \"sidePanelRatio\": {Math.Round(current.SidePanelRatio, 3).ToString("0.###", CultureInfo.InvariantCulture)}, // 左侧栏宽度比例：0.16..0.55");
        sb.AppendLine($"  \"sidePanelTimeline\": {Bool(current.SidePanelTimeline)}, // 左侧栏内贴边会话刻度条");
        sb.AppendLine($"  \"rightPanelOpen\": {Bool(current.RightPanelOpen)}, // 右侧栏默认开关（默认快捷键 Ctrl+Alt+R）");
        sb.AppendLine($"  \"rightPanelId\": \"{current.RightPanelId}\", // info | plan | agents | jobs | context | changes");
        sb.AppendLine($"  \"rightPanelRatio\": {Math.Round(current.RightPanelRatio, 3).ToString("0.###", CultureInfo.InvariantCulture)}, // 右侧栏宽度比例：0.16..0.55");
        sb.AppendLine($"  \"rightPanelTimeline\": {Bool(current.RightPanelTimeline)}, // 右侧栏内贴边会话刻度条");
        sb.AppendLine();
        sb.AppendLine("  // === 终端与会话 ===");
        sb.AppendLine($"  \"mouseWheel\": {Bool(current.MouseWheel)}, // 鼠标滚轮滚动对话与侧栏");
        sb.AppendLine($"  \"wheelLines\": {current.WheelLines}, // 0=OMP 速度曲线自动加速(1..6行), 1..20=固定行数（Alt+滚轮始终 ×5）");
        sb.AppendLine($"  \"hyperlinks\": \"{current.Hyperlinks}\", // auto | on | off（OSC 8 超链接）");
        sb.AppendLine($"  \"desktopNotifications\": \"{current.DesktopNotifications}\", // auto | off | on（回合完成通知）");
        sb.AppendLine($"  \"autoTitleMode\": \"{current.AutoTitleMode}\", // first(混合·默认) | every(全自动) | semi(半自动) | off(全人工)");
        sb.AppendLine($"  \"autoTitleInterval\": {current.AutoTitleInterval}, // 全自动模式下每 X 回合重命名一次（1..20）");
        sb.AppendLine($"  \"titleModel\": \"{Escape(current.TitleModel)}\", // 留空则跟随当前主对话模型");
        sb.AppendLine();
        sb.AppendLine("  // === 状态栏分段（可增删重排） ===");
        sb.Append("  \"statusSegments\": [");
        sb.Append(string.Join(", ", current.StatusSegments.Select(s => $"\"{s}\"")));
        sb.AppendLine("], // 可选: model, project, runtime, queue, subagents, usage");
        sb.AppendLine();
        sb.AppendLine("  // === 自定义安全快捷键（支持 ctrl+ / alt+ / shift+ / ctrl+alt+ / ctrl+shift+ / f4..f12） ===");
        sb.AppendLine("  \"keybindings\": {");
        for (var i = 0; i < FuiKeyBindingCatalog.All.Length; i++)
        {
            var action = FuiKeyBindingCatalog.All[i];
            var chord = FuiKeyBindingCatalog.TryResolve(current.Keybindings, action.Id, out var c, out _)
                ? c.Format()
                : action.DefaultChord;
            var comma = i < FuiKeyBindingCatalog.All.Length - 1 ? "," : "";
            sb.AppendLine($"    \"{action.Id}\": \"{chord}\"{comma} // {action.Label}");
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    internal static string BuildOverviewSummary(string configPath, FuiSettings settings,
        string? appSettingsPath = null, Fufucode.Core.FumoSettings? fumoSettings = null)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine($"配置文件：{configPath}");
        if (!string.IsNullOrWhiteSpace(appSettingsPath))
            sb.AppendLine($"全局配置：{appSettingsPath}（FUMO 内核项与桌面端/CLI 共享）");
        sb.AppendLine("快捷用法：/settings set <键> <值> · /settings reload · /settings export · /settings reset confirm");
        sb.AppendLine();
        foreach (var group in FuiSettingCatalog.Groups)
        {
            var defs = FuiSettingCatalog.Definitions.Where(d => d.Group == group).ToArray();
            if (defs.Length == 0) continue;
            sb.AppendLine($"[{group}]");
            foreach (var d in defs)
                sb.AppendLine($"  {d.Key,-22} = {FuiSettingCatalog.GroupValue(settings, d)}  ({d.Label})");
        }
        if (fumoSettings is not null)
        {
            sb.AppendLine($"[{FuiFumoSettingsCatalog.CategoryTitle} · settings.json]");
            foreach (var d in FuiFumoSettingsCatalog.Definitions)
                sb.AppendLine($"  {d.Key,-22} = {d.FormatValue(fumoSettings)}  ({d.Label})");
        }
        return sb.ToString().TrimEnd();
    }

    private static string Bool(bool value) => value ? "true" : "false";
    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
