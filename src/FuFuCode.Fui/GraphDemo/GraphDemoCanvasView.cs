using System.Text;
using FuFuCode.App.Abstractions.Graph;

namespace FuFuCode.Fui.GraphDemo;

/// <summary>
/// 畫布繪製：分組框 → 正交連線 → 連線標籤 → 節點 → 框選 → minimap。
/// 節點最後畫，因此連線不可能蓋掉節點字面（路由本身也避開節點內部）。
/// </summary>
internal static class GraphDemoCanvasView
{
    [Flags]
    private enum EdgeDir : byte
    {
        None = 0,
        Right = 1,
        Left = 2,
        Down = 4,
        Up = 8
    }

    private const char SingleHorizontal = '─', SingleVertical = '│';
    private const char DoubleHorizontal = '═', DoubleVertical = '║';

    private sealed record Arrow(char Glyph, bool Upper, bool Related);

    internal static void Draw(CellGrid grid, GraphDemoApp app, TuiTheme theme, CellRect rect)
    {
        if (rect.Cols < 4 || rect.Rows < 2) return;
        grid.Clear(rect);
        var scene = app.Scene;
        var panX = app.PanX;
        var panY = app.PanY;

        int ScreenX(int worldX) => rect.X + worldX - panX;
        int ScreenY(int worldY) => rect.Y + worldY - panY;

        void Put(int x, int y, char glyph, Ink ink)
        {
            if (x < rect.X || x >= rect.Right || y < rect.Y || y >= rect.Bottom) return;
            grid.Put(x, y, glyph, ink);
        }

        void PutText(int x, int y, string text, int maxCols, Ink ink)
        {
            if (y < rect.Y || y >= rect.Bottom || x >= rect.Right || text.Length == 0) return;
            var clampedX = Math.Max(x, rect.X);
            var skip = clampedX - x;
            var room = Math.Min(maxCols, rect.Right - clampedX);
            if (room <= 0) return;
            var source = skip > 0 ? SkipColumns(text, skip) : text;
            if (source.Length > 0) grid.Text(clampedX, y, source, room, ink);
        }

        if (app.OrganizationMode)
        {
            DrawOrganization(grid, app, rect, Put, PutText);
            DrawMinimap(grid, app, theme, rect);
            return;
        }

        // ── 連線：方向位元遮罩 → 轉角/交叉字形 ────────────────────────────
        var masks = new byte[rect.Cols * rect.Rows];
        var uppers = new bool[rect.Cols * rect.Rows];
        var usage = new byte[rect.Cols * rect.Rows];
        var arrows = new Dictionary<int, Arrow>();
        var hiddenEdges = 0;
        var touched = new HashSet<int>();
        foreach (var edge in scene.Edges)
        {
            if (edge.Route.Count < 2) continue;
            var related = app.Selection.Contains(edge.Relation.SourceId) || app.Selection.Contains(edge.Relation.TargetId);
            touched.Clear();
            for (var i = 0; i < edge.Route.Count - 1; i++)
            {
                var from = edge.Route[i];
                var to = edge.Route[i + 1];
                var dx = Math.Sign(to.X - from.X);
                var dy = Math.Sign(to.Y - from.Y);
                if (dx != 0 && dy != 0) continue;
                var x = from.X;
                var y = from.Y;
                while (x != to.X || y != to.Y)
                {
                    x += dx;
                    y += dy;
                    Accumulate(x - dx, y - dy, dx, dy, edge.IsUpperLevel);
                    Accumulate(x, y, -dx, -dy, edge.IsUpperLevel);
                }
            }
            var last = edge.Route[^1];
            var before = edge.Route[^2];
            var glyph = (Math.Sign(last.X - before.X), Math.Sign(last.Y - before.Y)) switch
            {
                (1, 0) => edge.IsUpperLevel ? '▷' : '▶',
                (-1, 0) => edge.IsUpperLevel ? '◁' : '◀',
                (0, 1) => edge.IsUpperLevel ? '▽' : '▼',
                (0, -1) => edge.IsUpperLevel ? '△' : '▲',
                _ => '▶'
            };
            var arrowX = ScreenX(last.X) - rect.X;
            var arrowY = ScreenY(last.Y) - rect.Y;
            if (arrowX >= 0 && arrowY >= 0 && arrowX < rect.Cols && arrowY < rect.Rows)
                arrows[arrowY * rect.Cols + arrowX] = new Arrow(glyph, edge.IsUpperLevel, related);

            void Accumulate(int worldX, int worldY, int dx, int dy, bool upper)
            {
                var screenX = ScreenX(worldX) - rect.X;
                var screenY = ScreenY(worldY) - rect.Y;
                if (screenX < 0 || screenY < 0 || screenX >= rect.Cols || screenY >= rect.Rows) return;
                var index = screenY * rect.Cols + screenX;
                var bit = (dx, dy) switch
                {
                    ( > 0, 0) => EdgeDir.Right,
                    ( < 0, 0) => EdgeDir.Left,
                    (0, > 0) => EdgeDir.Down,
                    (0, < 0) => EdgeDir.Up,
                    _ => EdgeDir.None
                };
                masks[index] |= (byte)bit;
                uppers[index] |= upper;
                touched.Add(index);
            }
            foreach (var index in touched) usage[index] = (byte)Math.Min(255, usage[index] + 1);
        }

        for (var y = 0; y < rect.Rows; y++)
        for (var x = 0; x < rect.Cols; x++)
        {
            var index = y * rect.Cols + x;
            var glyph = GlyphFor((EdgeDir)masks[index], uppers[index]);
            if (glyph == '\0') continue;
            if (arrows.TryGetValue(index, out var arrow))
            {
                grid.Put(rect.X + x, rect.Y + y, arrow.Glyph, ArrowInk(arrow));
                continue;
            }
            grid.Put(rect.X + x, rect.Y + y, glyph, uppers[index] ? Ink.ToolPath : Ink.Quiet);
        }

        // ── 分組（含巢狀）：畫在連線之上，邊界永遠連續 ──────────────────────
        foreach (var group in scene.Groups)
        {
            var box = ClipToRect(ScreenX(group.Bounds.X), ScreenY(group.Bounds.Y), group.Bounds.Cols,
                group.Bounds.Rows, rect);
            if (box.Cols < 2 || box.Rows < 2) continue;
            var id = group.Module.Id;
            var selected = app.Selection.Contains(id);
            var hover = app.HoverId == id;
            var focused = app.FocusMode && app.FocusedId == id;
            // 深層巢狀框降一級 ink：不然三四層框線會盖过节点。
            var deep = app.DepthOf(id) >= 2;
            var resting = deep ? Ink.Quiet : Ink.ToolBorder;
            var ink = selected ? Ink.BorderActive : focused ? Ink.Header : hover ? Ink.Info : resting;
            var titleInk = selected ? Ink.Selection : focused ? Ink.Header : deep ? Ink.Quiet : Ink.GroupHeader;
            var topVisible = DrawFrame(grid, ScreenX(group.Bounds.X), ScreenY(group.Bounds.Y), group.Bounds.Cols,
                group.Bounds.Rows, rect, ink, dashed: false);
            // 只有頂邊真的可見時才寫標題：被畫布上邊裁掉時不能把標題畫在裁切行上。
            if (!topVisible) continue;
            var titleRow = ScreenY(group.Bounds.Y);
            var titleStart = Math.Max(ScreenX(group.Bounds.X) + 2, rect.X);
            var titleEnd = Math.Min(ScreenX(group.Bounds.X) + group.Bounds.Cols - 2, rect.Right);
            var room = titleEnd - titleStart;
            if (room <= 1) continue;
            if (titleStart - 1 >= rect.X) grid.Put(titleStart - 1, titleRow, SingleHorizontal, ink);
            var title = " " + group.Module.Name + " ";
            grid.Text(titleStart, titleRow, TerminalText.Width(title) > room ? TerminalText.Clip(title, room) : title, room,
                titleInk);
        }

        // ── 連線標籤：放在最長一段的中點；放不下就丟棄並計數 ──────────────
        if (app.Lod >= DemoLod.Near)
        {
            foreach (var edge in scene.Edges)
            {
                if (string.IsNullOrEmpty(edge.Label) || edge.Route.Count < 2) continue;
                // 密集近景下 10 格宽的标签几乎没有落点：优先用只含关系类型的短标签。
                var label = TerminalText.Width(edge.Label) > 8
                    ? DemoLabels.RelationKind(edge.Relation.Kind)
                    : edge.Label;
                var width = TerminalText.Width(label);
                if (width + 2 > rect.Cols) { hiddenEdges++; continue; }
                // 錨點取「可見部分的中點」：場景通常比畫布大很多，整條路線的中點往往在屏外。
                if (!TryVisibleMidpoint(edge.Route, out var anchor, out var visibleCells)) continue; // 完全在屏外，不算丟標籤
                if (visibleCells < 3) { hiddenEdges++; continue; }
                var startX = anchor.X - width / 2;
                var row = anchor.Y;
                var placed = false;
                // 在錨點附近找一個真的能放下 width 格的空窗（優先最近、其次同一列）。
                for (var distance = 0; distance <= 8 && !placed; distance++)
                for (var direction = -1; direction <= 1 && !placed; direction += 2)
                for (var rowOffset = 0; rowOffset <= 2 && !placed; rowOffset++)
                {
                    if (distance == 0 && direction < 0) continue;
                    var offsetRow = rowOffset == 0 ? row : rowOffset == 1 ? row - 1 : row + 1;
                    if (offsetRow < 0 || offsetRow >= rect.Rows) continue;
                    var column = startX + distance * direction;
                    if (column < 0 || column + width > rect.Cols) continue;
                    if (!Free(column, offsetRow, width)) continue;
                    for (var i = 0; i < width; i++) usage[offsetRow * rect.Cols + column + i] = 3;
                    PutText(rect.X + column, rect.Y + offsetRow, label, width, Ink.Quiet);
                    placed = true;
                }
                if (!placed) hiddenEdges++;
            }
        }
        app.HiddenEdgeLabels = hiddenEdges;

        bool TryVisibleMidpoint(IReadOnlyList<CellPoint> route, out CellPoint anchor, out int visibleCells)
        {
            // 在路線格上按順序收集落在畫布內的格，取中間那個作為標籤錨點。
            var count = 0;
            CellPoint middle = default;
            for (var i = 0; i < route.Count - 1; i++)
            {
                var from = route[i];
                var to = route[i + 1];
                var dx = Math.Sign(to.X - from.X);
                var dy = Math.Sign(to.Y - from.Y);
                var x = from.X;
                var y = from.Y;
                while (x != to.X || y != to.Y)
                {
                    x += dx;
                    y += dy;
                    var screenX = ScreenX(x) - rect.X;
                    var screenY = ScreenY(y) - rect.Y;
                    if (screenX < 0 || screenY < 0 || screenX >= rect.Cols || screenY >= rect.Rows) continue;
                    count++;
                    if (count % 2 == 1) middle = new CellPoint(screenX, screenY);
                }
            }
            anchor = middle;
            visibleCells = count;
            return count > 0;
        }

        bool Free(int column, int row, int width)
        {
            for (var i = 0; i < width; i++)
            {
                if (column + i < 0 || column + i >= rect.Cols) return false;
                // 標籤可以蓋在自己的線上，但不能壓在交叉點或其他連線上（允許一條鄰線共用走廊）。
                if (usage[row * rect.Cols + column + i] > 2) return false;
                var worldX = column + i + panX;
                var worldY = row + panY;
                foreach (var node in scene.Nodes)
                    if (node.Bounds.Contains(worldX, worldY)) return false;
                // 分组内部允许放标签，但标题行与外框不允许遮挡。
                foreach (var group in scene.Groups)
                {
                    if (worldY == group.Bounds.Y || worldY == group.Bounds.Bottom - 1) return false;
                    if ((worldX == group.Bounds.X || worldX == group.Bounds.Right - 1) &&
                        worldY >= group.Bounds.Y && worldY < group.Bounds.Bottom) return false;
                }
            }
            return true;
        }

        // ── 節點 ────────────────────────────────────────────────────────
        foreach (var node in scene.Nodes)
        {
            var x = ScreenX(node.Bounds.X);
            var y = ScreenY(node.Bounds.Y);
            if (x >= rect.Right || y >= rect.Bottom || x + node.Bounds.Cols <= rect.X ||
                y + node.Bounds.Rows <= rect.Y) continue;
            DrawNode(grid, app, node, x, y, rect, PutText);
        }
        // ── 框選 ────────────────────────────────────────────────────────
        var (active, start, end) = app.Marquee;
        if (active)
        {
            var x0 = Math.Min(start.X, end.X);
            var x1 = Math.Max(start.X, end.X);
            var y0 = Math.Min(start.Y, end.Y);
            var y1 = Math.Max(start.Y, end.Y);
            var box = new CellRect(x0, y0, x1 - x0 + 1, y1 - y0 + 1).Intersect(rect);
            if (!box.IsEmpty) grid.Box(box, Ink.Header, null, Ink.Plain, dashed: true);
        }

        if (scene.Nodes.Count == 0 && scene.Groups.Count == 0)
            PutText(rect.X + 2, rect.Y + 1, "（此范围没有模块；Backspace 返回上层）", rect.Cols - 2, Ink.Quiet);

        DrawMinimap(grid, app, theme, rect);
    }

    /// <summary>
    /// 只畫真正落在畫布内的邊（被裁掉的邊不畫假角），回傳頂邊是否完整可見。
    /// grid.Box 不知道畫布邊界，直接拿裁切後的方框畫框會在裁切處偽造出角。
    /// </summary>
    private static bool DrawFrame(CellGrid grid, int x, int y, int cols, int rows, CellRect rect, Ink ink, bool dashed)
    {
        var left = Math.Max(x, rect.X);
        var right = Math.Min(x + cols - 1, rect.Right - 1);
        var top = Math.Max(y, rect.Y);
        var bottom = Math.Min(y + rows - 1, rect.Bottom - 1);
        if (right <= left || bottom <= top) return false;
        var horizontal = dashed ? '┄' : '─';
        var vertical = dashed ? '┆' : '│';
        var topVisible = y >= rect.Y;
        var bottomVisible = y + rows - 1 < rect.Bottom;
        var leftVisible = x >= rect.X;
        var rightVisible = x + cols - 1 < rect.Right;
        if (topVisible) for (var i = left; i <= right; i++) grid.Put(i, top, horizontal, ink);
        if (bottomVisible) for (var i = left; i <= right; i++) grid.Put(i, bottom, horizontal, ink);
        if (leftVisible) for (var j = top; j <= bottom; j++) grid.Put(left, j, vertical, ink);
        if (rightVisible) for (var j = top; j <= bottom; j++) grid.Put(right, j, vertical, ink);
        if (topVisible && leftVisible) grid.Put(left, top, dashed ? '┌' : '╭', ink);
        if (topVisible && rightVisible) grid.Put(right, top, dashed ? '┐' : '╮', ink);
        if (bottomVisible && leftVisible) grid.Put(left, bottom, dashed ? '└' : '╰', ink);
        if (bottomVisible && rightVisible) grid.Put(right, bottom, dashed ? '┘' : '╯', ink);
        return topVisible && leftVisible;
    }

    private static Ink ArrowInk(Arrow arrow) => arrow.Related ? Ink.Info : arrow.Upper ? Ink.ToolPath : Ink.Quiet;

    /// <summary>把世界→螢幕後的方框裁到畫布區内。grid.Box / grid.Text 不過畫布邊界，所以必須先在這裡裁。</summary>
    private static CellRect ClipToRect(int x, int y, int cols, int rows, CellRect rect)
    {
        var left = Math.Max(x, rect.X);
        var top = Math.Max(y, rect.Y);
        var right = Math.Min(x + cols, rect.Right);
        var bottom = Math.Min(y + rows, rect.Bottom);
        return right <= left || bottom <= top ? CellRect.Empty : new CellRect(left, top, right - left, bottom - top);
    }

    private static void DrawNode(CellGrid grid, GraphDemoApp app, DemoNode node, int x, int y, CellRect rect,
        Action<int, int, string, int, Ink> putText)
    {
        var id = node.Module.Id;
        var selected = app.Selection.Contains(id);
        var hover = app.HoverId == id;
        var focused = app.FocusMode && app.FocusedId == id;
        var activity = app.ActivityOf(id);
        var (stateGlyph, stateInk) = activity is null
            ? ('·', Ink.Quiet)
            : activity.Kind == DemoActivityKind.Attention ? ('◆', Ink.ToolWarn) : ('●', Ink.ToolRunning);
        var accent = selected ? Ink.Selection : focused ? Ink.Header : hover ? Ink.Info : Ink.ToolBorder;
        var box = ClipToRect(x, y, node.Bounds.Cols, node.Bounds.Rows, rect);
        if (box.IsEmpty) return;

        switch (app.Lod)
        {
            case DemoLod.Far:
                putText(x, y, stateGlyph.ToString(), 1, selected ? Ink.Selection : stateInk);
                return;
            case DemoLod.Compact:
            {
                var label = "[" + node.Module.Name + " " + stateGlyph + "]";
                var startX = Math.Max(x, rect.X);
                var skip = startX - x;
                var room = Math.Min(node.Bounds.Cols - skip, rect.Right - startX);
                if (room <= 0) return;
                var text = skip > 0 ? SkipColumns(label, skip) : label;
                if (text.Length > 0) putText(startX, y, text, room, selected ? Ink.Selection : accent);
                return;
            }
            default:
            {
                if (node.Bounds.Cols < 4 || box.Cols < 4)
                {
                    putText(x, y, node.Module.Name, Math.Max(1, box.Cols), accent);
                    return;
                }
                DrawFrame(grid, x, y, node.Bounds.Cols, node.Bounds.Rows, rect, accent, node.IsReference);
                if (node.Bounds.Cols < 6 || node.Bounds.Rows < 3) return;
                // 文字用真實位置 + 畫布裁切，否則被上邊裁掉的節點會把內容往上擠一行。
                var inner = Math.Min(node.Bounds.Cols - 4, rect.Right - (x + 2));
                if (inner <= 1) return;
                var marker = focused ? "▸" : node.IsReference ? "◇" : " ";
                var name = marker + " " + node.Module.Name;
                var nameText = TerminalText.Width(name) > inner ? TerminalText.Clip(name, inner) : name;
                putText(x + 2, y + 1, nameText, inner, selected ? Ink.Selection : Ink.Plain);
                var badge = activity?.Label;
                if (!string.IsNullOrEmpty(badge) && inner > TerminalText.Width(badge) + 2)
                {
                    var badgeWidth = TerminalText.Width(badge);
                    putText(x + node.Bounds.Cols - 2 - badgeWidth, y + 1, badge, badgeWidth,
                        activity!.Kind == DemoActivityKind.Attention ? Ink.ToolWarn : Ink.ToolRunning);
                }
                if (node.Bounds.Rows > 3)
                    putText(x + 2, y + 2, ClipText(DemoLabels.ModuleSummary(node.Module.Summary), inner), inner, Ink.Quiet);
                if (app.Lod != DemoLod.Detail || node.Bounds.Rows <= 4) return;
                var relationCount = app.Scene.Edges.Count(e => e.Relation.SourceId == id || e.Relation.TargetId == id);
                var source = node.Module.SourcePaths.Length > 0 ? node.Module.SourcePaths[0] : "无来源";
                putText(x + 2, y + 3, ClipText("关系 " + relationCount + " · " + source, inner), inner, Ink.Quiet);
                if (node.Bounds.Rows > 5 && activity is not null)
                    putText(x + 2, y + 4, ClipText("活动：" + activity.Label, inner), inner,
                        activity.Kind == DemoActivityKind.Attention ? Ink.ToolWarn : Ink.ToolRunning);
                if (node.Bounds.Rows > 6)
                    putText(x + 2, y + 5, ClipText("更新 " + DemoLabels.Time(node.Module.UpdatedUtc), inner), inner,
                        Ink.Quiet);
                return;
            }
        }
    }

    /// <summary>
    /// 半塊字元（▀▄）縮圖：每個字元格提供 2 個垂直次像素，右下角疊一個視窗框。
    /// 沒有顏色時密度圖只剩雜訊，因此直接隱藏（並在狀態列標明「minimap 已隐藏」）。
    /// </summary>
    private static void DrawMinimap(CellGrid grid, GraphDemoApp app, TuiTheme theme, CellRect rect)
    {
        if (!app.ShowMinimap || !theme.ColorsEnabled || rect.Cols < 40 || rect.Rows < 12) return;
        var scene = app.Scene;
        if (scene.Nodes.Count == 0) return;
        var width = Math.Clamp(rect.Cols / 4, 16, 34);
        var height = Math.Clamp(rect.Rows / 4, 5, 10);
        var box = new CellRect(rect.Right - width - 1, rect.Bottom - height - 1, width, height);
        var mapCols = box.Cols - 2;
        var mapRows = box.Rows - 2;
        if (mapCols < 4 || mapRows < 2) return;
        var world = scene.Bounds;
        var density = new bool[mapCols * mapRows * 2];

        int Column(double worldX) => (int)Math.Floor((worldX - world.X) / Math.Max(1e-6, world.Cols) * mapCols);
        int SubRow(double worldY) => (int)Math.Floor((worldY - world.Y) / Math.Max(1e-6, world.Rows) * (mapRows * 2));
        void Plot(double worldX, double worldY)
        {
            var column = Math.Clamp(Column(worldX), 0, mapCols - 1);
            var subRow = Math.Clamp(SubRow(worldY), 0, mapRows * 2 - 1);
            density[subRow * mapCols + column] = true;
        }
        foreach (var node in scene.Nodes) Plot(node.Bounds.CenterX, node.Bounds.CenterY);
        foreach (var group in scene.Groups) Plot(group.Bounds.X, group.Bounds.Y);

        // 縮圖是浮層：先把地盘清空，不然背後的節點字面會渗上来。
        grid.Clear(box);
        grid.Box(box, Ink.ToolBorder, null);
        for (var row = 0; row < mapRows; row++)
        for (var column = 0; column < mapCols; column++)
        {
            var upper = density[(row * 2) * mapCols + column];
            var lower = density[(row * 2 + 1) * mapCols + column];
            var glyph = (upper, lower) switch
            {
                (true, true) => '█',
                (true, false) => '▀',
                (false, true) => '▄',
                _ => ' '
            };
            if (glyph == ' ') continue;
            grid.Put(box.X + 1 + column, box.Y + 1 + row, glyph, Ink.ToolPath);
        }

        var visible = app.VisibleWorld();
        var left = Math.Clamp(Column(visible.X), 0, mapCols - 1);
        var right = Math.Clamp(Column(visible.Right), 0, mapCols - 1);
        var top = Math.Clamp(SubRow(visible.Y) / 2, 0, mapRows - 1);
        var bottom = Math.Clamp(SubRow(visible.Bottom) / 2, 0, mapRows - 1);
        for (var column = left; column <= right; column++)
        {
            grid.Put(box.X + 1 + column, box.Y + 1 + top, '─', Ink.Header);
            grid.Put(box.X + 1 + column, box.Y + 1 + bottom, '─', Ink.Header);
        }
        for (var row = top; row <= bottom; row++)
        {
            grid.Put(box.X + 1 + left, box.Y + 1 + row, '│', Ink.Header);
            grid.Put(box.X + 1 + right, box.Y + 1 + row, '│', Ink.Header);
        }
    }

    /// <summary>組織視圖：同一套畫布畫 responsibilities，邊分成階層與票據依賴；有訊息流過的邊會閃爍。</summary>
    private static void DrawOrganization(CellGrid grid, GraphDemoApp app, CellRect rect,
        Action<int, int, char, Ink> put, Action<int, int, string, int, Ink> putText)
    {
        var organization = app.Snapshot.Organization;
        if (organization is null || organization.Responsibilities.Length == 0)
        {
            putText(rect.X + 2, rect.Y + 1, "（该快照没有组织信息）", rect.Cols - 2, Ink.Quiet);
            return;
        }
        var panX = app.PanX;
        var panY = app.PanY;
        var positions = new Dictionary<string, CellRect>(StringComparer.Ordinal);
        var nodeWidth = 24;
        var nodeHeight = 3;
        var line = 0;
        foreach (var role in new[] { GraphExecutionRole.ProjectLead, GraphExecutionRole.ScopeLead, GraphExecutionRole.Executor })
        {
            var items = organization.Responsibilities.Where(r => r.Role == role).ToArray();
            for (var i = 0; i < items.Length; i++)
                positions[items[i].Id] = new CellRect(2 + i % 4 * (nodeWidth + 2), 2 + (line + i / 4) * (nodeHeight + 1),
                    nodeWidth, nodeHeight);
            line += (items.Length + 3) / 4 * (nodeHeight + 1) + 1;
        }

        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var responsibility in organization.Responsibilities)
        foreach (var ticketId in responsibility.OwnedTickets)
            owner.TryAdd(ticketId, responsibility.Id);
        var blink = app.UpdateCount % 2 == 0;
        var lead = organization.Responsibilities.FirstOrDefault(r => r.Role == GraphExecutionRole.ProjectLead)?.Id;
        var scopeLead = organization.Responsibilities.FirstOrDefault(r => r.Role == GraphExecutionRole.ScopeLead)?.Id;
        foreach (var responsibility in organization.Responsibilities)
        {
            if (responsibility.Id == lead || lead is null) continue;
            var parent = responsibility.Role == GraphExecutionRole.ScopeLead ? lead : scopeLead ?? lead;
            if (parent is null || !positions.TryGetValue(parent, out var from) ||
                !positions.TryGetValue(responsibility.Id, out var to)) continue;
            var hotspot = organization.Messages.Any(m => m.Content.RecipientId == responsibility.Id ||
                m.EffectiveSenderId == responsibility.Id);
            var ink = hotspot ? blink ? Ink.ToolRunning : Ink.ToolSuccess : Ink.Quiet;
            Edge(from, to, ink);
        }
        foreach (var dependency in organization.Dependencies)
        {
            if (!owner.TryGetValue(dependency.TicketId, out var fromId) ||
                !owner.TryGetValue(dependency.DependsOnTicketId, out var toId) || fromId == toId) continue;
            if (!positions.TryGetValue(fromId, out var from) || !positions.TryGetValue(toId, out var to)) continue;
            Edge(from, to, Ink.ToolWarn);
        }

        foreach (var responsibility in organization.Responsibilities)
        {
            if (!positions.TryGetValue(responsibility.Id, out var bounds)) continue;
            var box = new CellRect(bounds.X - panX + rect.X, bounds.Y - panY + rect.Y, bounds.Cols, bounds.Rows);
            var clipped = box.Intersect(rect);
            if (clipped.Cols < 3 || clipped.Rows < 2) continue;
            var selected = app.Selection.Contains(responsibility.Id);
            var roleName = responsibility.Role switch
            {
                GraphExecutionRole.ProjectLead => "项目负责人",
                GraphExecutionRole.ScopeLead => "范围负责人",
                _ => "执行者"
            };
            var moduleName = responsibility.ModuleIds.Length > 0
                ? app.Snapshot.Modules.FirstOrDefault(m => m.Id == responsibility.ModuleIds[0])?.Name ?? responsibility.ModuleIds[0]
                : "（无模块）";
            grid.Box(clipped, selected ? Ink.Selection : Ink.ToolBorder, null);
            grid.Text(clipped.X + 2, clipped.Y + 1, ClipText(roleName + " · " + moduleName, clipped.Cols - 3),
                clipped.Cols - 3, selected ? Ink.Selection : Ink.Plain);
        }

        void Edge(CellRect from, CellRect to, Ink ink)
        {
            var startX = from.CenterX - panX + rect.X;
            var startY = from.Bottom - panY + rect.Y;
            var endX = to.CenterX - panX + rect.X;
            var endY = to.Y - panY + rect.Y - 1;
            if (endY <= startY + 1) return;
            var midY = (startY + endY) / 2;
            for (var y = startY; y < midY; y++) put(startX, y, SingleVertical, ink);
            for (var x = Math.Min(startX, endX); x <= Math.Max(startX, endX); x++) put(x, midY, SingleHorizontal, ink);
            for (var y = midY + 1; y < endY; y++) put(endX, y, SingleVertical, ink);
            put(startX, midY, startX < endX ? '╰' : startX > endX ? '╯' : '│', ink);
            put(endX, midY, startX < endX ? '╮' : startX > endX ? '╭' : '│', ink);
            put(endX, endY, '▼', ink);
        }
    }

    private static char GlyphFor(EdgeDir mask, bool upper)
    {
        if (mask == EdgeDir.None) return '\0';
        var horizontal = upper ? DoubleHorizontal : SingleHorizontal;
        var vertical = upper ? DoubleVertical : SingleVertical;
        var left = mask.HasFlag(EdgeDir.Left);
        var right = mask.HasFlag(EdgeDir.Right);
        var up = mask.HasFlag(EdgeDir.Up);
        var down = mask.HasFlag(EdgeDir.Down);
        var count = (left ? 1 : 0) + (right ? 1 : 0) + (up ? 1 : 0) + (down ? 1 : 0);
        if (count == 1) return left || right ? horizontal : vertical;
        if (count == 2)
        {
            if (left && right) return horizontal;
            if (up && down) return vertical;
            if (down && right) return upper ? '╔' : '╭';
            if (down && left) return upper ? '╗' : '╮';
            if (up && right) return upper ? '╚' : '╰';
            return upper ? '╝' : '╯';
        }
        if (count == 3)
        {
            if (left && right && down) return upper ? '╦' : '┬';
            if (left && right && up) return upper ? '╩' : '┴';
            if (up && down && left) return upper ? '╣' : '┤';
            return upper ? '╠' : '├';
        }
        return upper ? '╬' : '┼';
    }

    private static (int X, int Y) LongestMidpoint(IReadOnlyList<CellPoint> route)
    {
        var best = 0;
        var bestLength = -1;
        for (var i = 0; i < route.Count - 1; i++)
        {
            var length = Math.Abs(route[i + 1].X - route[i].X) + Math.Abs(route[i + 1].Y - route[i].Y);
            if (length <= bestLength) continue;
            bestLength = length;
            best = i;
        }
        var from = route[best];
        var to = route[best + 1];
        return ((from.X + to.X) / 2, (from.Y + to.Y) / 2);
    }

    private static string SkipColumns(string text, int columns)
    {
        var index = TerminalText.IndexAtColumn(text.AsSpan(), columns);
        return index >= text.Length ? "" : text[index..];
    }

    internal static string ClipText(string text, int width) =>
        width <= 0 ? "" : TerminalText.Width(text) > width ? TerminalText.Clip(text, width) : text;
}
