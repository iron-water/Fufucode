namespace Fufucode.Fui;

internal static class FuiHelpOverlay
{
    internal static (string Key, string Label)[] PrimaryShortcuts(FuiSettings settings)
    {
        var isNewline = string.Equals(settings.EnterScheme, FuiEnterProfiles.IdleNewlineId, StringComparison.Ordinal);
        string Bind(string action, string fallback) =>
            FuiKeyBindingCatalog.TryResolve(settings.Keybindings, action, out var chord, out _)
                ? chord.FormatDisplay() : fallback;
        return
        [
            (isNewline ? "Ctrl+Enter" : "Enter", "发送消息"),
            (isNewline ? "Enter" : "Shift+Enter", "输入框换行"),
            (isNewline ? "Ctrl+Enter(运行中)" : "Enter(运行中)", "实时插队"),
            (isNewline ? "Shift+Enter(运行中)" : "Ctrl+Enter(运行中)", "加入待发队列"),
            ("Alt+↑", "取回排队消息"),
            ("Shift+Tab", "切换三档权限"),
            ($"{Bind(FuiKeyBindingCatalog.ToggleLeftPanel, "Ctrl+Alt+L")} / R", "开关左/右侧栏"),
            (Bind(FuiKeyBindingCatalog.Commands, "Ctrl+P"), "命令面板"),
            ($"{Bind(FuiKeyBindingCatalog.CompactTools, "Alt+H")} / {Bind(FuiKeyBindingCatalog.ToggleTools, "Ctrl+O")}", "工具紧凑 / 详细"),
            ($"{Bind(FuiKeyBindingCatalog.CopySelection, "Ctrl+Shift+C")} / 右键", "复制选中正文")
        ];
    }

    internal static readonly (string Key, string Label)[] EditingShortcuts =
    [
        ("Ctrl+Z / Alt+Z", "撤销 / 重做"),
        ("Ctrl+U / K / W", "删至行首 / 尾 / 词"),
        ("Ctrl+Y / Alt+Y", "粘贴 / 轮换删除"),
        ("Ctrl+A / C / V / X", "全选 / 复制 / 贴 / 剪"),
        ("Alt+V", "粘贴剪贴板图片"),
        ("Ctrl+R / Ctrl+F", "跨会话历史 / 搜索"),
        ("PgUp / PgDn", "按页滚动对话"),
        ("Ctrl+End / End", "立即回到最新"),
        ("! / !! cmd", "Shell(入/不入上下文)"),
        ("-> / => 文本", "强制排队发送")
    ];

    internal static IReadOnlyList<FuiChoice> BuildCommandChoices() =>
        FuiCommands.All
            .Where(c => c.Id is not ("quit" or "commands"))
            .Select(c => new FuiChoice(
                c.Id,
                "/" + c.Id + (c.Argument.Length == 0 ? "" : " " + c.Argument),
                $"{c.Label} · {c.Group}"))
            .ToArray();

    internal static int DesiredRows(FuiOverlay overlay)
    {
        var count = Math.Max(overlay.Items.Count, PrimaryShortcuts(FuiSettings.Default).Length);
        return Math.Clamp(count + 3, 6, 15);
    }

    internal static bool IsThreeColumn(int columns, int bodyRows) =>
        columns >= 84 && bodyRows >= 4;

    internal static (int LeftCol, int RightCol) CommandHitRange(int columns, int bodyRows)
    {
        if (!IsThreeColumn(columns, bodyRows))
            return (0, columns);
        const int col1 = 26;
        const int col2 = 26;
        var col3Start = 2 + col1 + 3 + col2 + 3;
        return (col3Start, Math.Max(col3Start, columns - 2));
    }

    internal static (int Start, int Visible) Window(FuiOverlay overlay, int panelRows, int columns)
    {
        var bodyRows = Math.Max(0, panelRows - 3);
        var count = overlay.Items.Count;
        if (count == 0 || bodyRows <= 0) return (0, 0);
        var selected = Math.Clamp(overlay.Selected, 0, count - 1);
        var visible = Math.Min(count, bodyRows);
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        return (start, visible);
    }

    internal static int Paint(FuiOverlay overlay, Span<ScreenRow> rows, int columns, FuiSettings settings)
    {
        if (rows.Length == 0) return 0;
        if (rows.Length < 4 || columns < 20)
            return PaintNarrow(overlay, rows, columns);

        var bodyRows = rows.Length - 3;
        if (!IsThreeColumn(columns, bodyRows))
            return PaintNarrow(overlay, rows, columns);

        const int col1 = 26;
        const int col2 = 26;
        var col3 = Math.Max(14, columns - col1 - col2 - 10);
        var primary = PrimaryShortcuts(settings);
        var (start, visible) = Window(overlay, rows.Length, columns);
        var selected = Math.Clamp(overlay.Selected, 0, Math.Max(0, overlay.Items.Count - 1));

        const string helpTitle = " 快捷键与命令 (? / Esc 关闭 · ↑↓ 选择 · Enter 填入) ";
        var clippedTitle = TerminalText.Clip(helpTitle, Math.Max(0, columns - 3));
        var topFill = Math.Max(0, columns - 3 - TerminalText.Width(clippedTitle));
        var topSpans = StyledSpanList.From([
            new("╭─", Ink.CodeFence),
            new(clippedTitle, Ink.PanelTitle),
            new(new string('─', topFill) + "╮", Ink.CodeFence)
        ]);
        rows[0] = new(TerminalText.Clip(topSpans.Text, columns), Ink.PanelTitle, Spans: topSpans);

        for (var i = 0; i < bodyRows; i++)
        {
            var left = i == 0
                ? "高频快捷键"
                : i - 1 < primary.Length
                    ? FormatPair(primary[i - 1].Key, primary[i - 1].Label, col1)
                    : "";
            var mid = i == 0
                ? "编辑与导航"
                : i - 1 < EditingShortcuts.Length
                    ? FormatPair(EditingShortcuts[i - 1].Key, EditingShortcuts[i - 1].Label, col2)
                    : "";

            var cmdIndex = start + i;
            var hasCmd = i < visible && cmdIndex < overlay.Items.Count;
            var active = hasCmd && cmdIndex == selected;
            var cmdChoice = hasCmd ? overlay.Items[cmdIndex] : null;
            string right;
            if (cmdChoice is null)
            {
                right = "";
            }
            else
            {
                var summary = cmdChoice.Detail?.Split(" · ")[0] ?? "";
                var avail = Math.Max(1, col3 - 2);
                var full = $"{cmdChoice.Label}  {summary}";
                var textCol3 = TerminalText.Width(full) <= avail
                    ? full
                    : $"/{cmdChoice.Value}  {summary}" +
                      (cmdChoice.Label.Length > cmdChoice.Value.Length + 2
                          ? "  " + cmdChoice.Label[(cmdChoice.Value.Length + 2)..]
                          : "");
                right = (active ? "▸ " : "  ") + TerminalText.Clip(textCol3, avail);
            }

            var spans = new List<StyledSpan>
            {
                new("│ ", Ink.CodeFence),
                new(Pad(left, col1), i == 0 ? Ink.Header : Ink.Plain),
                new(" │ ", Ink.CodeFence),
                new(Pad(mid, col2), i == 0 ? Ink.Header : Ink.Plain),
                new(" │ ", Ink.CodeFence),
                new(Pad(right, col3), active ? Ink.Selection : Ink.Info),
                new(" │", Ink.CodeFence)
            };
            var text = string.Concat(spans.Select(s => s.Text));
            rows[i + 1] = new(TerminalText.Clip(text, columns), active ? Ink.Selection : Ink.Plain,
                Spans: StyledSpanList.From(spans));
        }

        var footerText = overlay.Items.Count > 0
            ? $"命令 {selected + 1}/{overlay.Items.Count} · {overlay.Items[selected].Detail} · 任意打字即退出帮助"
            : "Esc / ? 关闭 · 任意打字即退出帮助";
        var paddedFooter = Pad(footerText, Math.Max(1, columns - 4));
        var footSpans = StyledSpanList.From([
            new("│ ", Ink.CodeFence),
            new(paddedFooter, Ink.Quiet),
            new(" │", Ink.CodeFence)
        ]);
        rows[^2] = new(TerminalText.Clip(footSpans.Text, columns), Ink.Quiet, Spans: footSpans);
        rows[^1] = new(TerminalText.Clip("╰" + new string('─', Math.Max(0, columns - 2)) + "╯", columns), Ink.CodeFence);
        return visible;
    }

    private static int PaintNarrow(FuiOverlay overlay, Span<ScreenRow> rows, int columns)
    {
        var count = overlay.Items.Count;
        var selected = Math.Clamp(overlay.Selected, 0, Math.Max(0, count - 1));
        rows[0] = new(TerminalText.Clip("快捷键与命令 (? / Esc 关闭 · Enter 填入)", columns), Ink.PanelTitle);
        if (rows.Length == 1) return 0;
        var bodyRows = Math.Max(1, rows.Length - 2);
        var visible = Math.Min(count, bodyRows);
        var start = Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible));
        for (var i = 0; i < visible && i + 1 < rows.Length; i++)
        {
            var idx = start + i;
            var active = idx == selected;
            var item = overlay.Items[idx];
            rows[i + 1] = new(TerminalText.Clip((active ? "▸ " : "  ") + $"{item.Label}  {item.Detail}", columns),
                active ? Ink.Selection : Ink.Plain);
        }
        if (rows.Length >= 3)
            rows[^1] = new(TerminalText.Clip("Ctrl+L 侧栏 · Shift+Tab 权限 · Alt+↑ 取回 · ? 关闭", columns), Ink.Quiet);
        return visible;
    }

    private static string FormatPair(string key, string label, int width)
    {
        var kw = Math.Min(14, Math.Max(6, width / 2));
        var left = Pad(key, kw);
        var right = TerminalText.Clip(label, Math.Max(1, width - kw - 1));
        return left + " " + right;
    }

    private static string Pad(string text, int width)
    {
        var clipped = TerminalText.Clip(TerminalText.SingleLine(text), width);
        var pad = Math.Max(0, width - TerminalText.Width(clipped));
        return pad == 0 ? clipped : clipped + new string(' ', pad);
    }
}
