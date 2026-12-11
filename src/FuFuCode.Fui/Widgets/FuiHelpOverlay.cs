namespace FuFuCode.Fui;

internal static class FuiHelpOverlay
{
    internal readonly record struct HelpRow(string Key, string Label, bool IsHeader = false, bool IsSpacer = false);

    internal const string ModalTitle = "快捷键帮助";

    internal static HelpRow[] LeftColumnRows(FuiSettings settings)
    {
        var isNewline = string.Equals(settings.EnterScheme, FuiEnterProfiles.IdleNewlineId, StringComparison.Ordinal);
        string Bind(string action, string fallback) =>
            FuiKeyBindingCatalog.TryResolve(settings.Keybindings, action, out var chord, out _)
                ? chord.FormatDisplay() : fallback;
        return
        [
            new("发送与对话控制", "", IsHeader: true),
            new(isNewline ? "Ctrl+Enter" : "Enter", "发送消息"),
            new(isNewline ? "Enter" : "Shift+Enter", "输入框换行"),
            new(isNewline ? "Ctrl+Enter (运行中)" : "Enter (运行中)", "实时插队"),
            new(isNewline ? "Shift+Enter (运行中)" : "Ctrl+Enter (运行中)", "加入待发队列"),
            new("Alt+↑", "取回待发队列消息"),
            new("Shift+Tab", "切换三档执行权限"),
            new("Esc / Ctrl+C", "中断回合 / 清空或退出"),
            new("F2 / F3 / F4", "审批：允许 / 拒绝 / 本会话"),
            new("", "", IsSpacer: true),
            new("面板、视图与预览", "", IsHeader: true),
            new(Bind(FuiKeyBindingCatalog.ToggleMarkdownPreview, "Alt+M"), "输入框 Markdown 预览/返回"),
            new(Bind(FuiKeyBindingCatalog.Commands, "Ctrl+P"), "打开命令面板"),
            new($"{Bind(FuiKeyBindingCatalog.ToggleLeftPanel, "Ctrl+Alt+L")} / R", "开关左/右侧栏 (Ctrl+L 聚焦)"),
            new(Bind(FuiKeyBindingCatalog.ToggleTimelinePreview, "Ctrl+Alt+T"), "侧栏会话刻度 1:1 预览"),
            new($"{Bind(FuiKeyBindingCatalog.CompactTools, "Alt+H")} / {Bind(FuiKeyBindingCatalog.ToggleTools, "Ctrl+O")}", "工具紧凑 / 详细展开"),
            new($"{Bind(FuiKeyBindingCatalog.ToggleThinking, "Ctrl+T")} / {Bind(FuiKeyBindingCatalog.CyclePlanDock, "Ctrl+Alt+P")}", "思考显隐 / 待办底栏"),
            new(Bind(FuiKeyBindingCatalog.OpenSettings, "Ctrl+Alt+S"), "打开设置中心"),
            new("F1 / ?", "打开或关闭本快捷键帮助")
        ];
    }

    internal static HelpRow[] RightColumnRows(FuiSettings settings)
    {
        string Bind(string action, string fallback) =>
            FuiKeyBindingCatalog.TryResolve(settings.Keybindings, action, out var chord, out _)
                ? chord.FormatDisplay() : fallback;
        return
        [
            new("输入编辑与剪贴板", "", IsHeader: true),
            new("Ctrl+Z / Alt+Z", "撤销 / 重做"),
            new("Ctrl+U / K / W", "删至行首 / 行尾 / 前一词"),
            new("Ctrl+Y / Alt+Y", "粘贴 / 轮换删除环"),
            new("Ctrl+A / C / V / X", "全选 / 复制 / 粘贴 / 剪切"),
            new("Alt+V", "直接粘贴剪贴板图片"),
            new($"{Bind(FuiKeyBindingCatalog.CopySelection, "Ctrl+Shift+C")} / 右键", "复制选中的对话正文"),
            new("Ctrl+Space", "本地词补全"),
            new("Shift+方向键", "输入框扩选文字"),
            new("", "", IsSpacer: true),
            new("导航、会话与快捷前缀", "", IsHeader: true),
            new("PgUp / PgDn", "按页滚动对话记录"),
            new("Ctrl+End / End", "立即跳回底部最新"),
            new("Ctrl+R / Ctrl+F", "跨会话历史 / 搜索当前对话"),
            new($"{Bind(FuiKeyBindingCatalog.SwitchModel, "Ctrl+Alt+M")} / {Bind(FuiKeyBindingCatalog.CycleThinking, "Alt+T")}", "切换模型 / 思考等级"),
            new($"{Bind(FuiKeyBindingCatalog.ResumeSession, "Ctrl+Alt+O")} / N / G", "恢复 / 新建 / 移动会话"),
            new("! / !! cmd", "运行 Shell（入/不入上下文）"),
            new("-> / => 文本", "强制加入待发队列"),
            new("/ · @ · :emoji:", "斜杠命令 / @文件 / Emoji")
        ];
    }

    internal static int DesiredRows(FuiOverlay overlay)
    {
        var rowCount = Math.Max(LeftColumnRows(FuiSettings.Default).Length, RightColumnRows(FuiSettings.Default).Length);
        return Math.Clamp(rowCount + 3, 8, 22);
    }

    internal static bool IsTwoColumn(int columns, int bodyRows) =>
        columns >= 76 && bodyRows >= 4;

    internal static (int LeftCol, int RightCol) CommandHitRange(int columns, int bodyRows) => (0, 0);

    internal static (int Start, int Visible) Window(FuiOverlay overlay, int panelRows, int columns)
    {
        var bodyRows = Math.Max(0, panelRows - 3);
        var total = TotalRowCount(FuiSettings.Default, columns, bodyRows);
        if (total == 0 || bodyRows <= 0) return (0, 0);
        var visible = Math.Min(total, bodyRows);
        var maxScroll = Math.Max(0, total - visible);
        var start = Math.Clamp(overlay.DetailScroll, 0, maxScroll);
        return (start, visible);
    }

    internal static int TotalRowCount(FuiSettings settings, int columns, int bodyRows)
    {
        var left = LeftColumnRows(settings);
        var right = RightColumnRows(settings);
        if (IsTwoColumn(columns, bodyRows))
            return Math.Max(left.Length, right.Length);
        return left.Length + 1 + right.Length;
    }

    internal static PickerPaintResult PaintDetailed(FuiOverlay overlay, Span<ScreenRow> rows, int startRow,
        int columns, FuiSettings settings)
    {
        if (rows.Length == 0) return new(0, []);
        if (rows.Length < 4 || columns < 20)
            return PaintMinimal(overlay, rows, columns, settings);

        var bodyRows = rows.Length - 3;
        var twoCol = IsTwoColumn(columns, bodyRows);
        var leftRows = LeftColumnRows(settings);
        var rightRows = RightColumnRows(settings);

        if (twoCol)
            return PaintTwoColumn(overlay, rows, startRow, columns, bodyRows, leftRows, rightRows);

        var stacked = new List<HelpRow>(leftRows.Length + rightRows.Length + 1);
        stacked.AddRange(leftRows);
        stacked.Add(new("", "", IsSpacer: true));
        stacked.AddRange(rightRows);
        return PaintSingleColumn(overlay, rows, startRow, columns, bodyRows, stacked);
    }

    internal static int Paint(FuiOverlay overlay, Span<ScreenRow> rows, int columns, FuiSettings settings) =>
        PaintDetailed(overlay, rows, 0, columns, settings).Visible;

    private static PickerPaintResult PaintTwoColumn(FuiOverlay overlay, Span<ScreenRow> rows, int startRow,
        int columns, int bodyRows, HelpRow[] leftRows, HelpRow[] rightRows)
    {
        var total = Math.Max(leftRows.Length, rightRows.Length);
        var visible = Math.Min(total, bodyRows);
        var maxScroll = Math.Max(0, total - bodyRows);
        var scroll = Math.Clamp(overlay.DetailScroll, 0, maxScroll);
        var showScrollbar = maxScroll > 0 && bodyRows >= 2;

        // Inner layout: "│ " + col1 + " │ " + col2 + (" │" or scrollbar + "│")
        var innerTotal = columns - 4;
        var col1 = (innerTotal - 3) / 2;
        var col2 = Math.Max(1, innerTotal - 3 - col1);
        var leftKeyW = ComputeKeyWidth(leftRows, col1);
        var rightKeyW = ComputeKeyWidth(rightRows, col2);

        var titleText = maxScroll > 0
            ? $" {ModalTitle} (? / Esc 关闭 · ↑↓ 滚动 · 输入 / 查看全部命令) "
            : $" {ModalTitle} (? / Esc 关闭 · 输入 / 查看全部命令) ";
        rows[0] = BuildTopBorder(titleText, columns);

        var thumbIdx = showScrollbar
            ? (int)Math.Round((scroll / (double)Math.Max(1, maxScroll)) * (bodyRows - 1))
            : -1;

        for (var i = 0; i < bodyRows; i++)
        {
            var idx = scroll + i;
            var leftRow = idx < leftRows.Length ? leftRows[idx] : default;
            var rightRow = idx < rightRows.Length ? rightRows[idx] : default;
            var spans = new List<StyledSpan>(10) { new("│ ", Ink.CodeFence) };
            AppendHelpCell(spans, leftRow, col1, leftKeyW);
            spans.Add(new(" │ ", Ink.CodeFence));
            AppendHelpCell(spans, rightRow, col2, rightKeyW);
            if (showScrollbar)
            {
                spans.Add(new(i == thumbIdx ? "┃" : "│", i == thumbIdx ? Ink.BorderActive : Ink.ToolBorder));
                spans.Add(new("│", Ink.CodeFence));
            }
            else
            {
                spans.Add(new(" │", Ink.CodeFence));
            }
            var list = StyledSpanList.From(spans);
            rows[i + 1] = new(TerminalText.Clip(list.Text, columns), Ink.Plain, Spans: list);
        }

        var footerText = maxScroll > 0
            ? $"第 {scroll + 1}–{Math.Min(total, scroll + bodyRows)}/{total} 行 · ↑↓/滚轮 滚动 · 输入 / 查看全部斜杠命令与详尽说明 · Esc / ? 关闭"
            : "输入 / 查看全部斜杠命令与详尽说明 · Esc / ? 关闭 · 任意打字退出帮助";
        rows[^2] = BuildFooterRow(footerText, columns);
        rows[^1] = new(TerminalText.Clip("╰" + new string('─', Math.Max(0, columns - 2)) + "╯", columns), Ink.CodeFence);
        return new(visible, [],
            ScrollbarCol: -1,
            DetailMaxScroll: maxScroll,
            DetailPaneStartCol: 1,
            DetailPaneEndCol: Math.Max(1, columns - 1),
            DetailScrollbarCol: showScrollbar ? columns - 2 : -1,
            DetailScrollbarTop: showScrollbar ? startRow + 1 : -1,
            DetailScrollbarBottom: showScrollbar ? startRow + bodyRows : -1);
    }

    private static PickerPaintResult PaintSingleColumn(FuiOverlay overlay, Span<ScreenRow> rows, int startRow,
        int columns, int bodyRows, IReadOnlyList<HelpRow> items)
    {
        var total = items.Count;
        var visible = Math.Min(total, bodyRows);
        var maxScroll = Math.Max(0, total - bodyRows);
        var scroll = Math.Clamp(overlay.DetailScroll, 0, maxScroll);
        var showScrollbar = maxScroll > 0 && bodyRows >= 2;
        var innerW = Math.Max(1, columns - 4);
        var keyW = ComputeKeyWidth(items, innerW);

        rows[0] = BuildTopBorder($" {ModalTitle} (? / Esc 关闭 · ↑↓ 滚动) ", columns);
        var thumbIdx = showScrollbar
            ? (int)Math.Round((scroll / (double)Math.Max(1, maxScroll)) * (bodyRows - 1))
            : -1;

        for (var i = 0; i < bodyRows; i++)
        {
            var idx = scroll + i;
            var entry = idx < total ? items[idx] : default;
            var spans = new List<StyledSpan>(6) { new("│ ", Ink.CodeFence) };
            AppendHelpCell(spans, entry, innerW, keyW);
            if (showScrollbar)
            {
                spans.Add(new(i == thumbIdx ? "┃" : "│", i == thumbIdx ? Ink.BorderActive : Ink.ToolBorder));
                spans.Add(new("│", Ink.CodeFence));
            }
            else
            {
                spans.Add(new(" │", Ink.CodeFence));
            }
            var list = StyledSpanList.From(spans);
            rows[i + 1] = new(TerminalText.Clip(list.Text, columns), Ink.Plain, Spans: list);
        }

        var footerText = maxScroll > 0
            ? $"第 {scroll + 1}–{Math.Min(total, scroll + bodyRows)}/{total} 行 · ↑↓ 滚动 · 输入 / 查看命令说明"
            : "输入 / 查看全部命令说明 · Esc / ? 关闭";
        rows[^2] = BuildFooterRow(footerText, columns);
        rows[^1] = new(TerminalText.Clip("╰" + new string('─', Math.Max(0, columns - 2)) + "╯", columns), Ink.CodeFence);
        return new(visible, [],
            ScrollbarCol: -1,
            DetailMaxScroll: maxScroll,
            DetailPaneStartCol: 1,
            DetailPaneEndCol: Math.Max(1, columns - 1),
            DetailScrollbarCol: showScrollbar ? columns - 2 : -1,
            DetailScrollbarTop: showScrollbar ? startRow + 1 : -1,
            DetailScrollbarBottom: showScrollbar ? startRow + bodyRows : -1);
    }

    private static PickerPaintResult PaintMinimal(FuiOverlay overlay, Span<ScreenRow> rows, int columns, FuiSettings settings)
    {
        rows[0] = new(TerminalText.Clip($"{ModalTitle} (? / Esc 关闭 · 输入 / 看命令)", columns), Ink.PanelTitle);
        if (rows.Length == 1) return new(0, []);
        var left = LeftColumnRows(settings).Where(r => !r.IsHeader && !r.IsSpacer).ToArray();
        var bodyRows = Math.Max(1, rows.Length - 2);
        var maxScroll = Math.Max(0, left.Length - bodyRows);
        var scroll = Math.Clamp(overlay.DetailScroll, 0, maxScroll);
        var visible = Math.Min(left.Length, bodyRows);
        for (var i = 0; i < visible && i + 1 < rows.Length; i++)
        {
            var entry = left[scroll + i];
            rows[i + 1] = new(TerminalText.Clip($"{entry.Key}  {entry.Label}", columns), Ink.Plain);
        }
        if (rows.Length >= 3)
            rows[^1] = new(TerminalText.Clip("输入 / 看命令说明 · Alt+M Markdown 预览 · ? 关闭", columns), Ink.Quiet);
        return new(visible, [], DetailMaxScroll: maxScroll);
    }

    private static int ComputeKeyWidth(IReadOnlyList<HelpRow> items, int colWidth)
    {
        var maxKey = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].IsHeader || items[i].IsSpacer) continue;
            var w = TerminalText.Width(items[i].Key);
            if (w > maxKey) maxKey = w;
        }
        // Give keys enough room so standard chords never clip, while reserving at least half for descriptions.
        var cap = Math.Max(10, Math.Min(22, (colWidth * 46) / 100));
        return Math.Clamp(maxKey, Math.Min(8, colWidth), Math.Min(cap, Math.Max(1, colWidth - 4)));
    }

    private static void AppendHelpCell(List<StyledSpan> spans, HelpRow row, int colWidth, int keyWidth)
    {
        if (row.IsSpacer || (row.Key.Length == 0 && row.Label.Length == 0))
        {
            spans.Add(new(new string(' ', colWidth), Ink.Plain));
            return;
        }
        if (row.IsHeader)
        {
            spans.Add(new(Pad(row.Key, colWidth), Ink.GroupHeader));
            return;
        }
        var keyText = Pad(row.Key, keyWidth);
        var gap = colWidth - keyWidth >= 2 ? "  " : colWidth - keyWidth == 1 ? " " : "";
        var descW = Math.Max(0, colWidth - keyWidth - gap.Length);
        spans.Add(new(keyText, Ink.Info));
        if (gap.Length > 0) spans.Add(new(gap, Ink.Plain));
        if (descW > 0) spans.Add(new(Pad(row.Label, descW), Ink.Plain));
    }

    private static ScreenRow BuildTopBorder(string titleText, int columns)
    {
        var clippedTitle = TerminalText.Clip(titleText, Math.Max(0, columns - 3));
        var topFill = Math.Max(0, columns - 3 - TerminalText.Width(clippedTitle));
        var topSpans = StyledSpanList.From([
            new("╭─", Ink.CodeFence),
            new(clippedTitle, Ink.PanelTitle),
            new(new string('─', topFill) + "╮", Ink.CodeFence)
        ]);
        return new(TerminalText.Clip(topSpans.Text, columns), Ink.PanelTitle, Spans: topSpans);
    }

    private static ScreenRow BuildFooterRow(string footerText, int columns)
    {
        var paddedFooter = Pad(footerText, Math.Max(1, columns - 4));
        var footSpans = StyledSpanList.From([
            new("│ ", Ink.CodeFence),
            new(paddedFooter, Ink.Quiet),
            new(" │", Ink.CodeFence)
        ]);
        return new(TerminalText.Clip(footSpans.Text, columns), Ink.Quiet, Spans: footSpans);
    }

    private static string Pad(string text, int width)
    {
        var clipped = TerminalText.Clip(TerminalText.SingleLine(text), width);
        var pad = Math.Max(0, width - TerminalText.Width(clipped));
        return pad == 0 ? clipped : clipped + new string(' ', pad);
    }
}
