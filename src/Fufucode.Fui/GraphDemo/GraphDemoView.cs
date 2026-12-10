namespace Fufucode.Fui.GraphDemo;

/// <summary>工具列、狀態列、停靠面板、清單視圖、說明浮層與最外層畫面組裝。</summary>
internal static class GraphDemoView
{
    internal static CellGrid Render(GraphDemoApp app, TuiTheme theme)
    {
        var chrome = app.Chrome;
        var grid = new CellGrid(chrome.Cols, chrome.Rows);
        grid.Fill();
        DrawToolbar(grid, app);
        DrawStatus(grid, app);
        if (chrome.Narrow) DrawTabs(grid, app, chrome.Tabs);
        if (chrome.ShowsLeft) DrawOverview(grid, app, chrome.Left);
        if (chrome.ShowsRight) DrawProperties(grid, app, chrome.Right);
        if (chrome.ShowsBottom) DrawHistory(grid, app, chrome.Bottom);
        if (chrome.ShowsCanvas)
        {
            if (app.ListMode) DrawList(grid, app, chrome.Canvas);
            else GraphDemoCanvasView.Draw(grid, app, theme, chrome.Canvas);
        }
        if (app.HelpVisible) DrawHelp(grid, app);
        return grid;
    }

    private static void DrawToolbar(CellGrid grid, GraphDemoApp app)
    {
        var chrome = app.Chrome;
        var row = chrome.Toolbar.Y;
        const string prefix = " FUMO 图 ";
        grid.Text(0, row, prefix, GraphDemoApp.CrumbStart, Ink.Header);
        // 麵包屑：每一段都可由滑鼠點擊回到那一層（見 GraphDemoApp.TryCrumbAt）。
        var x = GraphDemoApp.CrumbStart;
        for (var i = 0; i < app.Crumbs.Count; i++)
        {
            var name = app.Crumbs[i].Name;
            var crumbWidth = TerminalText.Width(name);
            if (x + crumbWidth > chrome.Cols - 30) break;
            var ink = i == app.Crumbs.Count - 1 ? Ink.Plain : Ink.Quiet;
            grid.Text(x, row, i == app.Crumbs.Count - 1 ? name : name + " ›", crumbWidth + 2, ink);
            x += crumbWidth + 3;
        }
        if (app.OrganizationMode)
            grid.Text(x, row, "责任视图", Math.Max(1, chrome.Cols - 30 - x), Ink.Info);

        var lodName = app.Lod switch
        {
            DemoLod.Far => "远景",
            DemoLod.Compact => "中景",
            DemoLod.Near => "近景",
            _ => "详景"
        };
        var right = string.Join("  ", app.ListMode ? "清单" : "画布", "缩放 " + ((int)app.Lod + 1) + "/4 " + lodName,
            "fit:f", app.Live ? "更新 " + app.UpdateRate + "/s" : "更新 停", app.DiffRepaint ? "差量 开" : "差量 关");
        var width = TerminalText.Width(right);
        if (width < chrome.Cols - x - 2) grid.Text(chrome.Cols - width - 1, row, right, width, Ink.Quiet);
    }

    private static void DrawStatus(CellGrid grid, GraphDemoApp app)
    {
        var chrome = app.Chrome;
        var row = chrome.Status.Y;
        var bytes = app.LastBytes >= 1024 ? (app.LastBytes / 1024.0).ToString("0.0") + "KiB" : app.LastBytes + "B";
        var fps = app.LastFps.ToString("0.0");
        var parts = new List<string>
        {
            "节点 " + app.NodeCount,
            "连线 " + app.EdgeCount,
            "分组 " + app.GroupCount,
            app.SiteLabel,
            "帧 " + fps + "fps",
            "差分 " + bytes,
            "脏格 " + app.LastChangedCells,
            "布局 " + app.LastLayoutMs.ToString("0.0") + "ms",
            "路由 " + app.LastRouteMs.ToString("0.0") + "ms"
        };
        if (app.DisplacementSamples > 0) parts.Add("位移 " + app.AverageDisplacement.ToString("0.0") + "格");
        if (app.CurrentRouteStats.Crossings > 0) parts.Add("交叉 " + app.CurrentRouteStats.Crossings);
        if (app.HiddenEdges > 0) parts.Add("隐藏连线 " + app.HiddenEdges);
        if (app.HiddenEdgeLabels > 0) parts.Add("隐藏标签 " + app.HiddenEdgeLabels);
        if (!app.MinimapVisible) parts.Add("minimap 已隐藏");
        var text = string.Join(" · ", parts);
        var hint = "  ? 帮助";
        var room = chrome.Cols - TerminalText.Width(hint) - 1;
        grid.Text(0, row, " " + GraphDemoCanvasView.ClipText(text, Math.Max(1, room - 1)), room, Ink.Status);
        grid.Text(chrome.Cols - TerminalText.Width(hint), row, hint, TerminalText.Width(hint), Ink.Quiet);
    }

    private static void DrawTabs(CellGrid grid, GraphDemoApp app, CellRect rect)
    {
        grid.Clear(rect);
        var names = new[] { "画布", "概览", "属性", "历史" };
        for (var i = 0; i < names.Length; i++)
        {
            var x = rect.X + i * 12;
            var ink = i == app.NarrowPage ? Ink.Selection : Ink.Quiet;
            grid.Text(x, rect.Y, " " + names[i] + " ", 12, ink);
        }
    }

    private static void DrawOverview(CellGrid grid, GraphDemoApp app, CellRect rect)
    {
        grid.Clear(rect);
        var rows = app.OverviewRows();
        var visible = rect.Rows - 2;
        grid.Text(rect.X + 1, rect.Y, "概览", Math.Max(1, rect.Cols - 2), Ink.PanelTitle);
        grid.Text(Math.Max(rect.X + 1, rect.Right - 8), rect.Y, rows.Count + " 项", 7, Ink.Quiet);
        var selectedIndex = rows.FindIndex(r => app.Selection.Contains(r.Id));
        var offset = Math.Max(0, Math.Min(rows.Count - visible, selectedIndex - visible / 2));
        if (selectedIndex < 0) offset = 0;
        for (var i = 0; i < visible && offset + i < rows.Count; i++)
        {
            var (id, depth, hasChildren) = rows[offset + i];
            var module = app.Snapshot.Modules.FirstOrDefault(m => m.Id == id);
            if (module is null) continue;
            var selected = app.Selection.Contains(id);
            var scoped = app.Crumbs.Any(c => c.Id == id);
            var activity = app.ActivityOf(id);
            var marker = hasChildren ? "▸" : "·";
            var dot = activity is null ? " " : activity.Kind == DemoActivityKind.Attention ? "◆" : "●";
            var indent = new string(' ', Math.Min(6, depth * 2));
            var nameWidth = Math.Max(1, rect.Cols - 3 - TerminalText.Width(indent));
            var text = indent + marker + dot + " " + module.Name;
            var ink = selected ? Ink.Selection : scoped ? Ink.Header : Ink.Plain;
            var y = rect.Y + 1 + i;
            grid.Text(rect.X + 1, y, GraphDemoCanvasView.ClipText(text, nameWidth), nameWidth, ink);
        }
        grid.Vertical(rect.Right - 1, rect.Y, rect.Rows, '│', Ink.ToolBorder);
    }

    private static void DrawProperties(CellGrid grid, GraphDemoApp app, CellRect rect)
    {
        grid.Clear(rect);
        grid.Text(rect.X + 2, rect.Y, "属性", Math.Max(1, rect.Cols - 2), Ink.PanelTitle);
        grid.Vertical(rect.X, rect.Y, rect.Rows, '│', Ink.ToolBorder);
        var id = app.Selection.FirstOrDefault() ?? app.FocusedId;
        var module = id is null ? null : app.Snapshot.Modules.FirstOrDefault(m => m.Id == id);
        var width = rect.Cols - 3;
        var y = rect.Y + 1;
        if (module is null)
        {
            grid.Text(rect.X + 2, y, "未选中模块", width, Ink.Quiet);
            grid.Text(rect.X + 2, y + 1, "Tab 进入焦点模式", width, Ink.Quiet);
            grid.Text(rect.X + 2, y + 2, "Enter 下钻分组", width, Ink.Quiet);
            return;
        }
        void Line(string label, string value, Ink ink = Ink.Plain)
        {
            if (y >= rect.Bottom - 1) return;
            grid.Text(rect.X + 2, y, GraphDemoCanvasView.ClipText(label + " " + value, width), width, ink);
            y++;
        }
        Line("名称", module.Name);
        Line("ID", module.Id, Ink.Quiet);
        Line("摘要", DemoLabels.ModuleSummary(module.Summary), Ink.Quiet);
        Line("来源", module.SourcePaths.Length > 0 ? module.SourcePaths[0] : "（无）", Ink.Quiet);
        Line("更新", DemoLabels.Time(module.UpdatedUtc), Ink.Quiet);
        var activity = app.ActivityOf(module.Id);
        Line("活动", activity?.Label ?? "空闲",
            activity is null ? Ink.Quiet : activity.Kind == DemoActivityKind.Attention ? Ink.ToolWarn : Ink.ToolRunning);
        var outgoing = app.Scene.Edges.Where(e => e.Relation.SourceId == module.Id).ToArray();
        var incoming = app.Scene.Edges.Where(e => e.Relation.TargetId == module.Id).ToArray();
        Line("关系", "出 " + outgoing.Length + " · 入 " + incoming.Length, Ink.Quiet);
        if (y < rect.Bottom - 1) { y++; }
        foreach (var edge in outgoing.Take(Math.Max(0, rect.Bottom - y - 1)))
        {
            var target = app.Snapshot.Modules.FirstOrDefault(m => m.Id == edge.Relation.TargetId)?.Name ?? edge.Relation.TargetId;
            var upper = edge.IsUpperLevel ? "（上层）" : "";
            Line("→", target + " · " + edge.Label + upper, Ink.Quiet);
        }
        foreach (var edge in incoming.Take(Math.Max(0, rect.Bottom - y - 1)))
        {
            var source = app.Snapshot.Modules.FirstOrDefault(m => m.Id == edge.Relation.SourceId)?.Name ?? edge.Relation.SourceId;
            if (edge.Relation.SourceId == module.Id) continue;
            Line("←", source + " · " + edge.Label, Ink.Quiet);
        }
    }

    private static void DrawHistory(CellGrid grid, GraphDemoApp app, CellRect rect)
    {
        grid.Clear(rect);
        grid.Horizontal(rect.X, rect.Y, rect.Cols, '─', Ink.ToolBorder);
        grid.Text(rect.X + 2, rect.Y, " 历史 ", 8, Ink.PanelTitle);
        var y = rect.Y + 1;
        foreach (var revision in app.Snapshot.Revisions)
        {
            if (y >= rect.Bottom - 1) break;
            var current = revision.Version == app.Snapshot.Revision;
            var text = "v" + revision.Version + "  " + DemoLabels.Time(revision.CreatedUtc) + "  " + revision.Summary;
            var width = Math.Min(rect.Cols / 2 - 2, 56);
            if (width > 8)
                grid.Text(rect.X + 2, y, GraphDemoCanvasView.ClipText(text, width), width,
                    current ? Ink.Header : Ink.Quiet);
            y++;
        }
        // 右半邊放最近的往來紀錄，和 APP 的 graph-history 一列一則對應。
        var entryX = rect.X + Math.Min(rect.Cols / 2, 58);
        var entryWidth = rect.Right - entryX - 2;
        if (entryWidth < 12) return;
        var entryY = rect.Y + 1;
        foreach (var entry in app.Snapshot.Entries.Reverse().Take(Math.Max(0, rect.Rows - 2)))
        {
            if (entryY >= rect.Bottom - 1) break;
            var module = app.Snapshot.Modules.FirstOrDefault(m => m.Id == entry.ModuleId)?.Name ?? "-";
            var text = DemoLabels.Time(entry.CreatedUtc) + "  " + module + "  " + entry.Text;
            grid.Text(entryX, entryY, GraphDemoCanvasView.ClipText(text, entryWidth), entryWidth,
                entry.Actor is "agent" ? Ink.Info : Ink.Quiet);
            entryY++;
        }
    }

    private static void DrawList(CellGrid grid, GraphDemoApp app, CellRect rect)
    {
        grid.Clear(rect);
        var header = "  状态  名称                     分组                 活动       关系";
        grid.Text(rect.X + 1, rect.Y, GraphDemoCanvasView.ClipText(header, rect.Cols - 2), rect.Cols - 2, Ink.Header);
        grid.Horizontal(rect.X, rect.Y + 1, rect.Cols, '─', Ink.ToolBorder);
        var rows = app.Snapshot.Modules
            .OrderBy(m => m.ParentId ?? "", StringComparer.Ordinal)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();
        var selectedIndex = Array.FindIndex(rows, m => app.Selection.Contains(m.Id));
        var visible = Math.Max(1, rect.Rows - 3);
        var offset = selectedIndex < 0 ? 0 : Math.Max(0, Math.Min(rows.Length - visible, selectedIndex - visible / 2));
        var relationCounts = app.Snapshot.Relations
            .SelectMany(r => new[] { r.SourceId, r.TargetId })
            .GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        for (var i = 0; i < visible && offset + i < rows.Length; i++)
        {
            var module = rows[offset + i];
            var selected = app.Selection.Contains(module.Id);
            var activity = app.ActivityOf(module.Id);
            var dot = activity is null ? "·" : activity.Kind == DemoActivityKind.Attention ? "◆" : "●";
            var parent = module.ParentId is null
                ? "-"
                : app.Snapshot.Modules.FirstOrDefault(m => m.Id == module.ParentId)?.Name ?? module.ParentId;
            var line = "  " + dot + "  " + Pad(module.Name, 24) + Pad(parent, 20) + Pad(activity?.Label ?? "空闲", 10) +
                (relationCounts.GetValueOrDefault(module.Id)).ToString();
            grid.Text(rect.X + 1, rect.Y + 2 + i, GraphDemoCanvasView.ClipText(line, rect.Cols - 2), rect.Cols - 2,
                selected ? Ink.Selection : Ink.Plain);
        }
        static string Pad(string value, int width)
        {
            var clipped = GraphDemoCanvasView.ClipText(value, width);
            var pad = width - TerminalText.Width(clipped);
            return clipped + new string(' ', Math.Max(0, pad));
        }
    }

    private static void DrawHelp(CellGrid grid, GraphDemoApp app)
    {
        var lines = new[]
        {
            "移动      方向键 / hjkl（Shift 加速）",
            "缩放      + - 或滚轮（4 级语义缩放）",
            "适应      f（自动选能整张塞进画布的最大级别）",
            "焦点模式  Tab 进入 / 退出；方向键在 2D 图上移动焦点",
            "选中      Enter 选中并下钻分组；s 叠加选择",
            "返回      Backspace 上层；Esc 依次关闭浮层、清选择、返回",
            "视图      v 画布/清单；o 责任视图；m 缩略图",
            "面板      1 概览 2 属性 3 历史（窄屏 <100 列时为分页）",
            "量测      x 停/开实时更新；d 差量/整屏；t 换排版策略；i/u 增删模块",
            "退出      q 或 Ctrl+C"
        };
        var width = Math.Min(app.Chrome.Cols - 2, 62);
        var height = Math.Min(app.Chrome.Rows - 2, lines.Length + 4);
        if (width < 20 || height < 6) return;
        var box = new CellRect((app.Chrome.Cols - width) / 2, (app.Chrome.Rows - height) / 2, width, height);
        grid.Clear(box);
        grid.Box(box, Ink.BorderActive, "按键", Ink.PanelTitle);
        for (var i = 0; i < lines.Length && i < box.Rows - 2; i++)
            grid.Text(box.X + 2, box.Y + 1 + i, GraphDemoCanvasView.ClipText(lines[i], box.Cols - 4), box.Cols - 4, Ink.Plain);
    }
}
