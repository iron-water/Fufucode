using System.Text;
using FuFuCode.App.Abstractions.Graph;
using FuFuCode.Fui;
using FuFuCode.Fui.GraphDemo;

namespace FuFuCode.Fui.Tests;

/// <summary>
/// GraphDemo 的核心断言：字元座標排版、正交路由不穿節點、LOD 規則、焦點導航、CJK 對齊、差量輸出。
/// 這些都是「可行／不可行」的判據，不只測畫面長什麼樣。
/// </summary>
internal static class GraphDemoTests
{
    internal static void Run()
    {
        DataIsDeterministic();
        LayoutUsesCellCoordinates();
        LayoutBoxesDoNotOverlap();
        LayoutKeepsChildrenInsideGroups();
        RouterAvoidsNodeInteriors();
        RouterIsOrthogonal();
        LodSwitchingRules();
        FocusNavigationPicksSpatialNeighbour();
        CrumbNavigationDrillsAndReturns();
        CjkNamesKeepFramesAligned();
        DiffIsMinimal();
        StableLayoutDoesNotShiftNeighbours();
        ArrowGlyphsDistinguishUpperLevel();
    }

    private static GraphDemoApp Create(int modules = 60, int seed = 7, DemoLod lod = DemoLod.Near, int cols = 150,
        int rows = 44, DemoLayoutStrategy strategy = DemoLayoutStrategy.Relayout)
    {
        var app = new GraphDemoApp(new GraphDemoOptions
        {
            Modules = modules, Seed = seed, Lod = lod, Cols = cols, Rows = rows, Strategy = strategy, Live = false
        });
        app.SetViewport(cols, rows);
        return app;
    }

    private static void DataIsDeterministic()
    {
        var first = GraphDemoData.Build(80, 11);
        var second = GraphDemoData.Build(80, 11);
        Eq(80, first.Modules.Count, "模块数必须精确等于请求值");
        Eq(string.Join(",", first.Modules.Select(m => m.Id)), string.Join(",", second.Modules.Select(m => m.Id)),
            "同 seed 的模块 id 顺序一致");
        Eq(string.Join(",", first.Relations.Select(r => r.SourceId + ">" + r.TargetId)),
            string.Join(",", second.Relations.Select(r => r.SourceId + ">" + r.TargetId)), "同 seed 的关系一致");
        Require(first.Modules.Any(m => m.ParentId is not null), "默认数据必须有嵌套");
        Require(first.Modules.Select(m => m.Name).Any(name => name.Any(c => c > 0x2e80)), "默认数据包含 CJK 名称");
        Require(first.Modules.Select(m => m.Name).Any(name => name.Any(char.IsSurrogate)), "默认数据包含 emoji 名称");
        Eq(first.Modules.Count, first.Modules.Select(m => m.Id).Distinct().Count(), "模块 id 唯一");
    }

    private static void LayoutUsesCellCoordinates()
    {
        var app = Create(lod: DemoLod.Near);
        var scene = app.Scene;
        var metrics = DemoMetrics.For(DemoLod.Near);
        Require(scene.Nodes.Count > 0, "近景必须有节点");
        foreach (var node in scene.Nodes.Where(n => !n.IsReference))
        {
            Eq(metrics.NodeCols, node.Bounds.Cols, "节点宽度取字元格度量");
            Eq(metrics.NodeRows, node.Bounds.Rows, "节点高度取字元格度量");
            Require(node.Bounds.X >= 0 && node.Bounds.Y >= 0, "座标不为负");
        }
        Require(scene.Bounds.Cols > 0 && scene.Bounds.Rows > 0, "场景边界非空");
        foreach (var node in scene.Nodes)
            Require(scene.Bounds.Contains(node.Bounds.X, node.Bounds.Y), "节点落在场景边界内");
    }

    private static void LayoutBoxesDoNotOverlap()
    {
        foreach (var lod in new[] { DemoLod.Compact, DemoLod.Near, DemoLod.Detail })
        {
            var app = Create(lod: lod);
            var nodes = app.Scene.Nodes;
            for (var i = 0; i < nodes.Count; i++)
            for (var j = i + 1; j < nodes.Count; j++)
                Require(!nodes[i].Bounds.Intersects(nodes[j].Bounds),
                    lod + " 层级节点重叠：" + nodes[i].Module.Name + " ↔ " + nodes[j].Module.Name);
        }
    }

    private static void LayoutKeepsChildrenInsideGroups()
    {
        foreach (var lod in new[] { DemoLod.Compact, DemoLod.Near, DemoLod.Detail })
        {
            var app = Create(lod: lod);
            var scene = app.Scene;
            var modules = app.Snapshot.Modules.GroupBy(m => m.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Require(scene.Groups.Count > 0, lod + " 必须有分组");
            foreach (var node in scene.Nodes.Where(n => !n.IsReference))
            {
                // 沿祖先链检查：每个可见祖先分组都必须完整包住这个节点。
                var parent = node.Module.ParentId;
                while (parent is not null && modules.TryGetValue(parent, out var module))
                {
                    var group = scene.Groups.FirstOrDefault(g => g.Module.Id == parent);
                    if (group is not null)
                    {
                        Require(group.Bounds.X < node.Bounds.X && group.Bounds.Right >= node.Bounds.Right &&
                                group.Bounds.Y < node.Bounds.Y && group.Bounds.Bottom >= node.Bounds.Bottom,
                            lod + "：节点 " + node.Module.Name + "(" + node.Bounds.X + "," + node.Bounds.Y + " " +
                            node.Bounds.Cols + "x" + node.Bounds.Rows + ") 必须落在分组 " + group.Module.Name + "(" +
                            group.Bounds.X + "," + group.Bounds.Y + " " + group.Bounds.Cols + "x" + group.Bounds.Rows +
                            ") 内");
                        break;
                    }
                    parent = module.ParentId;
                }
            }
        }
    }

    private static void RouterAvoidsNodeInteriors()
    {
        var app = Create(modules: 80, lod: DemoLod.Near);
        var scene = app.Scene;
        Require(scene.Edges.Count > 0, "近景必须有连线");
        var blocked = 0;
        foreach (var edge in scene.Edges)
        {
            Require(edge.Route.Count >= 2, "连线路由至少两个点");
            var hits = 0;
            for (var i = 0; i < edge.Route.Count - 1; i++)
            {
                var from = edge.Route[i];
                var to = edge.Route[i + 1];
                var length = Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y);
                for (var step = 1; step <= length; step++)
                {
                    var x = from.X + Math.Sign(to.X - from.X) * step;
                    var y = from.Y + Math.Sign(to.Y - from.Y) * step;
                    foreach (var node in scene.Nodes)
                        if (node.Bounds.Contains(x, y)) hits++;
                }
            }
            if (hits > 0)
            {
                // 无解边必须自报：不能静默穿过节点。
                Require(edge.RouteBlocked, "穿过节点的连线必须标记 RouteBlocked");
                blocked++;
                Console.WriteLine("  [blocked] " + edge.Relation.SourceId + "→" + edge.Relation.TargetId +
                    " route=" + string.Join(" ", edge.Route.Select(p => p.X + "," + p.Y)));
            }
            else Require(!edge.RouteBlocked, "标记为无解的连线实际上并没有穿过节点");
        }
        Require(blocked * 20 <= scene.Edges.Count, "无解边不得超过 5%（实际 " + blocked + "/" + scene.Edges.Count + "）");
        Eq(blocked, app.CurrentRouteStats.BlockedEdges, "统计值与实际标记一致");
    }

    private static void RouterIsOrthogonal()
    {
        var app = Create(modules: 40, lod: DemoLod.Near);
        foreach (var edge in app.Scene.Edges)
        {
            for (var i = 0; i < edge.Route.Count - 1; i++)
            {
                var dx = Math.Abs(edge.Route[i + 1].X - edge.Route[i].X);
                var dy = Math.Abs(edge.Route[i + 1].Y - edge.Route[i].Y);
                Require(dx == 0 || dy == 0, "每一段都必须是水平或垂直段");
            }
            var start = edge.Route[0];
            var source = edge.Source;
            Require(start.X == source.Right || start.X == source.X - 1 ||
                    start.Y == source.Y - 1 || start.Y == source.Bottom,
                "起点必须贴着源节点边界");
            var end = edge.Route[^1];
            var target = edge.Target;
            Require(end.X == target.X - 1 || end.X == target.Right ||
                    end.Y == target.Y - 1 || end.Y == target.Bottom,
                "终点必须贴着目标节点边界");
        }
    }

    private static void LodSwitchingRules()
    {
        var app = Create(lod: DemoLod.Near);
        Eq(DemoLod.Near, app.Lod, "初始 LOD 取参数");
        app.Zoom(1);
        Eq(DemoLod.Detail, app.Lod, "放大一级");
        app.Zoom(5);
        Eq(DemoLod.Detail, app.Lod, "放大到顶不再变");
        app.Zoom(-9);
        Eq(DemoLod.Far, app.Lod, "缩小到底不再变");
        app.Fit();
        Require(app.Lod >= DemoLod.Far, "fit 后仍在合法级别");
        // 节点尺寸必须随级别变化：远景 1 格、中景单行、近景多行框。
        foreach (var (lod, expected) in new[]
                 {
                     (DemoLod.Far, 1), (DemoLod.Compact, 1), (DemoLod.Near, 5), (DemoLod.Detail, 8)
                 })
        {
            var probe = Create(lod: lod);
            var node = probe.Scene.Nodes.FirstOrDefault(n => !n.IsReference);
            Require(node is not null, lod + " 层级必须有节点");
            Eq(expected, node!.Bounds.Rows, lod + " 层级的节流行数");
        }
        // 远景不画连线：一格子一格点的图里连线只会变成噪声。
        Eq(0, Create(lod: DemoLod.Far).Scene.Edges.Count, "远景不画连线");
    }

    private static void FocusNavigationPicksSpatialNeighbour()
    {
        var app = Create(modules: 40, lod: DemoLod.Near);
        var scene = app.Scene;
        app.Key(new ConsoleKeyInfo('\0', ConsoleKey.Tab, false, false, false));
        Require(app.FocusMode, "Tab 进入焦点模式");
        Require(app.FocusedId is not null, "进入焦点模式后有焦点");
        var current = scene.FindBounds(app.FocusedId!) ?? throw new Exception("焦点必须在当前场景里");
        app.Key(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false));
        Require(app.FocusedId is not null, "右移后仍有焦点");
        var next = scene.FindBounds(app.FocusedId!) ?? throw new Exception("焦点目标必须在当前场景里");
        Require(next.CenterX > current.CenterX || next.CenterY != current.CenterY, "右移不应停在原地或反向");
        app.Key(new ConsoleKeyInfo('\0', ConsoleKey.Escape, false, false, false));
        Require(!app.FocusMode, "Esc 先退出焦点模式");
    }

    private static void CrumbNavigationDrillsAndReturns()
    {
        var app = Create(modules: 60, lod: DemoLod.Near, cols: 160, rows: 48);
        var group = app.Scene.Groups.First(g => g.Bounds.Cols > 4);
        var depth = app.Crumbs.Count;
        app.Enter(group.Module.Id);
        Eq(depth + 1, app.Crumbs.Count, "Enter 进入分组后面包屑加一层");
        Require(app.Crumbs[^1].Name.Length > 0, "面包屑有名字");
        Require(app.Scene.Groups.All(g => g.Module.Id != group.Module.Id || app.Crumbs[^1].Id == g.Module.Id),
            "下钻后范围以该分组为根");
        app.Key(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false));
        Eq(depth, app.Crumbs.Count, "Backspace 返回上一层");
        // Esc 的顺序：先清选择，再返回，再退出。
        var id = app.Scene.Nodes.First().Module.Id;
        app.Select(id, additive: false);
        app.Key(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
        Eq(0, app.Selection.Count, "Esc 先清除选择");
    }

    private static void CjkNamesKeepFramesAligned()
    {
        // 直接量测画面：含 CJK / emoji 名称的节点框，左右边框必须在同一列且列宽正确。
        var app = Create(modules: 30, lod: DemoLod.Near, cols: 160, rows: 44);
        var theme = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var grid = GraphDemoView.Render(app, theme);
        var canvas = app.Chrome.Canvas;
        var found = 0;
        foreach (var node in app.Scene.Nodes.Where(n => !n.IsReference))
        {
            var column = node.Bounds.X - app.PanX + canvas.X;
            var row = node.Bounds.Y - app.PanY + canvas.Y;
            if (column < canvas.X || row < canvas.Y || column + node.Bounds.Cols >= canvas.Right ||
                row + node.Bounds.Rows >= canvas.Bottom) continue;
            var top = grid.Row(row);
            var bottom = grid.Row(row + node.Bounds.Rows - 1);
            var leftTop = CellAt(grid, column, row);
            var rightTop = CellAt(grid, column + node.Bounds.Cols - 1, row);
            var leftBottom = CellAt(grid, column, row + node.Bounds.Rows - 1);
            var rightBottom = CellAt(grid, column + node.Bounds.Cols - 1, row + node.Bounds.Rows - 1);
            Eq("╭", leftTop, "左上角圆角：" + node.Module.Name);
            Eq("╮", rightTop, "右上角圆角：" + node.Module.Name);
            Eq("╰", leftBottom, "左下角圆角：" + node.Module.Name);
            Eq("╯", rightBottom, "右下角圆角：" + node.Module.Name);
            // 右边缘的显示宽度必须正好是 NodeCols（宽字元没有把框推歪）。
            Eq(node.Bounds.Cols, TerminalText.Width(Left(top, node.Bounds.Cols)), "顶边显示宽度：" + node.Module.Name);
            Eq(node.Bounds.Cols, TerminalText.Width(Left(bottom, node.Bounds.Cols)), "底边显示宽度：" + node.Module.Name);
            found++;
            if (found >= 6) break;
        }
        Require(found >= 3, "至少要检查到 3 个可见节点框");

        static string CellAt(CellGrid grid, int x, int y) => grid.Glyphs[y * grid.Cols + x] switch
        {
            CellGrid.Continuation => "…",
            var glyph => glyph
        };

        static string Left(string row, int columns)
        {
            var width = 0;
            var index = 0;
            while (index < row.Length && width < columns)
            {
                var length = TerminalText.NextGlyph(row.AsSpan(index), out var glyphWidth);
                width += glyphWidth;
                index += length;
            }
            return row[..index];
        }
    }

    private static void DiffIsMinimal()
    {
        var app = Create(modules: 40, lod: DemoLod.Near);
        var theme = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var first = GraphDemoView.Render(app, theme);
        var full = DemoRaster.Diff(null, first, theme, out var fullStats);
        Require(fullStats.ChangedCells > 0, "整帧必须有脏格");
        var identical = DemoRaster.Diff(first.Clone(), first, theme, out var unchanged);
        Eq("", identical, "同一帧不产生任何字节");
        Eq(0, unchanged.ChangedCells, "同一帧没有脏格");

        var second = first.Clone();
        second.Set(3, 2, "X", Ink.Header);
        var patch = DemoRaster.Diff(first, second, theme, out var patchStats);
        Eq(1, patchStats.ChangedCells, "单格改动只有 1 个脏格");
        Require(Encoding.UTF8.GetByteCount(patch) < 40, "单格改动的字节数必须很小：" + Encoding.UTF8.GetByteCount(patch));
        Require(Encoding.UTF8.GetByteCount(patch) < Encoding.UTF8.GetByteCount(full) / 10, "差量必须远小于整帧");
        Require(patch.Contains("X"), "差量包含新字元");
    }

    private static void StableLayoutDoesNotShiftNeighbours()
    {
        double Displacement(DemoLayoutStrategy strategy)
        {
            var app = Create(modules: 200, lod: DemoLod.Near, strategy: strategy);
            _ = app.Scene;
            app.InsertModule();
            return app.AverageDisplacement;
        }
        var relayout = Displacement(DemoLayoutStrategy.Relayout);
        var anchored = Displacement(DemoLayoutStrategy.Anchored);
        // 稳定排版把既有模块钉在格位上：新增模块只会顶开列宽/行高，不会重新流动整张图。
        Require(anchored <= 1.5, "稳定排版的平均位移必须接近 0（实际 " + anchored + "）");
        Require(relayout > 0.5, "从头重排会把其他节点挤走：" + relayout);
        Require(relayout > anchored * 2.5, "稳定排版必须显著优于从头重排（" + anchored + " vs " + relayout + "）");
    }

    private static void ArrowGlyphsDistinguishUpperLevel()
    {
        // 上層連線用雙線字形 + 空心箭頭，因此在 16 色與 NO_COLOR 下也能與一般連線區分。
        var app = Create(modules: 80, lod: DemoLod.Near, cols: 160, rows: 48);
        var theme = TuiTheme.Resolve("dark", noColor: true);
        var grid = GraphDemoView.Render(app, theme);
        var text = DemoRaster.ToText(grid);
        var upper = app.Scene.Edges.Any(e => e.IsUpperLevel);
        Require(upper, "默认场景必须存在上层连线");
        Require(text.IndexOfAny(['═', '║', '╬', '╠', '╣', '╦', '╩', '╔', '╗', '╚', '╝', '▷', '◁']) >= 0,
            "上层连线在无颜色环境下仍有专属字形");
        Require(text.IndexOfAny(['─', '│', '╭', '╮', '╰', '╯', '▶', '◀']) >= 0, "一般连线使用单线字形");
    }

    private static void Require(bool value, string context)
    {
        if (!value) throw new Exception(context);
    }

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{context}: expected [{expected}], got [{actual}]");
    }
}
