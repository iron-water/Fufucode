using System.Text;

namespace Fufucode.Fui;

internal sealed record FuiSidePanelDescriptor(string Id, string Icon, string Title, string FullscreenCommand,
    params string[] Aliases);

internal sealed record FuiSidePanelTab(string Id, string Icon, string Title, string? Badge = null);

internal sealed record FuiSidePanelView(
    string ActiveId,
    bool Focused,
    bool Zoomed,
    double Ratio,
    int Scroll,
    IReadOnlyList<FuiSidePanelTab> Tabs,
    IReadOnlyList<ScreenRow> Lines,
    string FooterHint);

internal static class FuiSidePanelCatalog
{
    internal const int MinTotalColumns = 88;
    internal const int MinPanelColumns = 26;
    internal const int MinChatColumns = 56;
    internal const int DividerColumns = 1;
    internal const double DefaultRatio = 0.30;
    internal const double ZoomRatio = 0.48;
    internal const double MinRatio = 0.20;
    internal const double MaxRatio = 0.55;

    internal static readonly FuiSidePanelDescriptor[] All =
    [
        new("info", "ⓘ", "信息", "info"),
        new("plan", "≡", "计划", "plan", "todo"),
        new("agents", "◆", "代理", "agents"),
        new("jobs", "▸", "作业", "jobs"),
        new("context", "◈", "上下文", "context"),
        new("changes", "⌗", "变更", "changes", "workspace")
    ];

    internal static FuiSidePanelDescriptor? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.Trim();
        foreach (var item in All)
        {
            if (item.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) return item;
            foreach (var alias in item.Aliases)
                if (alias.Equals(key, StringComparison.OrdinalIgnoreCase)) return item;
        }
        return null;
    }

    internal static string NormalizeId(string? id) => Find(id)?.Id ?? All[0].Id;

    internal static int ComputeWidth(int totalColumns, double ratio, bool zoomed)
    {
        if (totalColumns < MinTotalColumns) return 0;
        var maxPanel = Math.Max(MinPanelColumns, totalColumns - MinChatColumns - DividerColumns);
        if (maxPanel < MinPanelColumns) return 0;
        var effectiveRatio = zoomed ? ZoomRatio : Math.Clamp(ratio, MinRatio, MaxRatio);
        var desired = (int)Math.Round(totalColumns * effectiveRatio);
        return Math.Clamp(desired, MinPanelColumns, maxPanel);
    }

    internal static ScreenRow[] Paint(FuiSidePanelView panel, int width, int height,
        out MouseZone[] tabZones, out int maxScroll)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));
        tabZones = [];
        maxScroll = 0;

        var accent = panel.Focused ? Ink.Header : Ink.CodeFence;
        rows[0] = PaintTabBar(panel, width, out tabZones);
        if (height == 1) return rows;

        rows[1] = new(new string('─', width), accent);
        if (height == 2) return rows;

        var footerRows = height >= 5 ? 2 : height == 4 ? 1 : 0;
        var bodyRows = Math.Max(0, height - 2 - footerRows);
        var wrapped = WrapContent(panel.Lines, Math.Max(1, width - 2));
        maxScroll = Math.Max(0, wrapped.Count - bodyRows);
        var scroll = Math.Clamp(panel.Scroll, 0, maxScroll);
        for (var i = 0; i < bodyRows; i++)
        {
            var idx = scroll + i;
            if (idx < wrapped.Count)
            {
                var line = wrapped[idx];
                rows[2 + i] = new(" " + TerminalText.Clip(line.Text, Math.Max(1, width - 2)), line.Ink);
            }
            else
            {
                rows[2 + i] = new("");
            }
        }

        if (footerRows == 2)
        {
            rows[height - 2] = new(new string('─', width), accent);
            rows[height - 1] = new(" " + TerminalText.Clip(TerminalText.SingleLine(panel.FooterHint), Math.Max(1, width - 2)),
                panel.Focused ? Ink.Status : Ink.Quiet);
        }
        else if (footerRows == 1)
        {
            rows[height - 1] = new(" " + TerminalText.Clip(TerminalText.SingleLine(panel.FooterHint), Math.Max(1, width - 2)),
                Ink.Quiet);
        }
        return rows;
    }

    private static ScreenRow PaintTabBar(FuiSidePanelView panel, int width, out MouseZone[] zones)
    {
        var list = new List<MouseZone>();
        var spans = new List<StyledSpan>();
        var col = 0;

        void Add(string text, Ink ink, string? action = null)
        {
            if (col >= width || text.Length == 0) return;
            var clipped = TerminalText.Clip(text, width - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) list.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        Add("◀", Ink.Quiet, "prev");
        Add(" ", Ink.Quiet);
        var active = panel.Tabs.FirstOrDefault(t => t.Id.Equals(panel.ActiveId, StringComparison.OrdinalIgnoreCase))
                     ?? (panel.Tabs.Count > 0 ? panel.Tabs[0] : new("info", "ⓘ", "信息"));
        var activeLabel = active.Badge is { Length: > 0 } b
            ? $"{active.Icon} {active.Title}({b})"
            : $"{active.Icon} {active.Title}";
        var reserveRight = 2; // " ▶"
        var othersBudget = Math.Max(0, width - col - reserveRight - TerminalText.Width(activeLabel) - 1);
        Add(TerminalText.Clip(activeLabel, Math.Max(1, width - col - reserveRight)),
            panel.Focused ? Ink.Selection : Ink.PanelTitle, active.Id);

        if (othersBudget >= 2)
        {
            foreach (var tab in panel.Tabs)
            {
                if (tab.Id.Equals(active.Id, StringComparison.OrdinalIgnoreCase)) continue;
                var compact = tab.Badge is { Length: > 0 } tb ? $" {tab.Icon}{tb}" : $" {tab.Icon}";
                var cw = TerminalText.Width(compact);
                if (col + cw + reserveRight > width) break;
                Add(" ", Ink.Quiet);
                var iconPart = compact[1..];
                Add(iconPart, tab.Badge is { Length: > 0 } ? Ink.User : Ink.Quiet, tab.Id);
            }
        }

        if (width - col >= 2)
        {
            var pad = width - col - 1;
            if (pad > 0) Add(new string(' ', pad), Ink.Quiet);
            Add("▶", Ink.Quiet, "next");
        }

        zones = list.ToArray();
        var full = string.Concat(spans.Select(s => s.Text));
        return new(TerminalText.Clip(full, width), panel.Focused ? Ink.PanelTitle : Ink.Header,
            Spans: StyledSpanList.From(spans));
    }

    private static List<ScreenRow> WrapContent(IReadOnlyList<ScreenRow> lines, int width)
    {
        var result = new List<ScreenRow>(lines.Count);
        var slices = new List<TerminalText.Slice>();
        foreach (var line in lines)
        {
            var clean = TerminalText.Clean(line.Text);
            if (clean.Length == 0)
            {
                result.Add(new("", line.Ink));
                continue;
            }
            slices.Clear();
            TerminalText.Wrap(clean, width, 0, slices);
            foreach (var slice in slices)
                result.Add(new(slice.Text, line.Ink));
        }
        return result;
    }

    internal static ScreenRow[] ComposeLeftSidebar(ScreenRow[] sidebarRows, ScreenRow[] chatRows,
        int sidebarWidth, int totalColumns, bool sidebarFocused)
    {
        var height = Math.Min(sidebarRows.Length, chatRows.Length);
        var composed = new ScreenRow[height];
        var dividerInk = sidebarFocused ? Ink.Header : Ink.CodeFence;
        var chatOffset = sidebarWidth + DividerColumns;
        var chatMax = Math.Max(0, totalColumns - chatOffset);

        for (var r = 0; r < height; r++)
        {
            var left = sidebarRows[r];
            var right = chatRows[r];
            var spans = new List<StyledSpan>();
            AppendRowSpans(spans, left, sidebarWidth);
            spans.Add(new("│", dividerInk));
            AppendRowSpans(spans, right, chatMax, padToWidth: false);

            var text = string.Concat(spans.Select(s => s.Text));
            composed[r] = new(
                TerminalText.Clip(text, totalColumns),
                right.Ink,
                right.Images,
                right.ImageIndent + chatOffset,
                StyledSpanList.From(spans));
        }
        return composed;
    }

    private static void AppendRowSpans(List<StyledSpan> target, ScreenRow row, int width, bool padToWidth = true)
    {
        if (width <= 0) return;
        var used = 0;
        if (row.Spans is { Count: > 0 } spans && string.Equals(spans.Text, row.Text, StringComparison.Ordinal))
        {
            foreach (var span in spans)
            {
                if (used >= width) break;
                var part = TerminalText.Clip(span.Text, width - used);
                if (part.Length == 0) continue;
                target.Add(span with { Text = part });
                used += TerminalText.Width(part);
            }
        }
        else if (row.Text.Length > 0)
        {
            var part = TerminalText.Clip(row.Text, width);
            if (part.Length > 0)
            {
                target.Add(new(part, row.Ink));
                used += TerminalText.Width(part);
            }
        }
        if (padToWidth && used < width)
            target.Add(new(new string(' ', width - used), Ink.Plain));
    }
}
