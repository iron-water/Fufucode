using System.Text;

namespace FuFuCode.Fui.GraphDemo;

/// <summary>
/// 無終端回放：餵真實的 <see cref="ConsoleKeyInfo"/> / <see cref="MouseEvent"/> 進同一條狀態機，
/// 匯出純文字與 ANSI 畫面（截圖）以及 asciinema v2 錄製（可用 <c>asciinema play</c> 重播）。
/// 這些檔案是渲染管線的實際輸出，不是手繪示意圖。
/// </summary>
internal static class GraphDemoCapture
{
    private static readonly UTF8Encoding Utf8 = new(false);

    internal static int Run(GraphDemoOptions options, string directory)
    {
        Directory.CreateDirectory(directory);
        var trueColor = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var ansi16 = TuiTheme.Resolve("dark", term: "xterm");
        var mono = TuiTheme.Resolve("dark", noColor: true);
        var written = new List<string>();

        void Save(string name, CellGrid grid, TuiTheme theme)
        {
            var text = DemoRaster.ToText(grid);
            File.WriteAllText(Path.Combine(directory, name + ".txt"), text, Utf8);
            var ansi = DemoRaster.Diff(null, grid, theme, out _);
            File.WriteAllText(Path.Combine(directory, name + ".ansi"), ansi, Utf8);
            written.Add(name + "（" + grid.Cols + "x" + grid.Rows + "，" + Utf8.GetByteCount(ansi) + "B）");
        }

        GraphDemoApp Build(int cols, int rows, DemoLod lod, Action<GraphDemoApp>? hook = null)
        {
            var app = new GraphDemoApp(options with { Cols = cols, Rows = rows, Live = false });
            app.SetViewport(cols, rows);
            app.Fit();
            app.SetLod(lod);
            app.CenterView();
            hook?.Invoke(app);
            _ = app.Scene;
            return app;
        }

        // 狀態列要顯示真實量測值：先渲染一次取得整幀真實位元組／臟格／耗時並回填，再渲染最終畫面。
        CellGrid Paint(GraphDemoApp app, TuiTheme theme)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var probe = GraphDemoView.Render(app, theme);
            watch.Stop();
            var payload = DemoRaster.Diff(null, probe, theme, out var stats);
            app.MarkPainted(Utf8.GetByteCount(payload), stats.ChangedCells, watch.Elapsed.TotalMilliseconds, stats.DiffMs);
            return GraphDemoView.Render(app, theme);
        }

        // 四張不同縮放級別的截圖（遠 / 中 / 近 / 詳）。
        foreach (var (name, lod) in new[]
                 {
                     ("01-lod-far", DemoLod.Far), ("02-lod-compact", DemoLod.Compact),
                     ("03-lod-near", DemoLod.Near), ("04-lod-detail", DemoLod.Detail)
                 })
        {
            var app = Build(160, 44, lod, lod == DemoLod.Near ? SelectFirstNode : null);
            Save(name, Paint(app, trueColor), trueColor);
        }

        // 鑽入分組 + 麵包屑。
        var drilled = Build(160, 44, DemoLod.Near, app =>
        {
            var group = app.Scene.Groups.FirstOrDefault();
            if (group is not null) app.Enter(group.Module.Id);
        });
        Save("05-drill-breadcrumb", Paint(drilled, trueColor), trueColor);

        // 窄屏（<100 列）單欄 + 分頁。
        var narrow = Build(80, 24, DemoLod.Near);
        Save("06-narrow-80x24", Paint(narrow, trueColor), trueColor);
        narrow.Key(Key('2'));
        Save("07-narrow-overview", Paint(narrow, trueColor), trueColor);

        // 降級：16 色與 NO_COLOR（內容相同，SGR 不同；NO_COLOR 下 minimap 隱藏）。
        var baseFrame = Build(120, 36, DemoLod.Near, SelectFirstNode);
        var grid = Paint(baseFrame, trueColor);
        Save("08-degraded-ansi16", grid, ansi16);
        var monochrome = Build(120, 36, DemoLod.Near, SelectFirstNode);
        Save("09-degraded-nocolor", Paint(monochrome, mono), mono);

        // 清單視圖與責任視圖。
        var list = Build(140, 40, DemoLod.Near, app => app.Key(Key('v')));
        Save("10-list-view", Paint(list, trueColor), trueColor);
        var organization = Build(140, 40, DemoLod.Near, app => app.Key(Key('o')));
        Save("11-organization", Paint(organization, trueColor), trueColor);

        // asciinema v2 錄製：0 秒整幀，之後每 0.4s 一幀差量。
        WriteCast(Path.Combine(directory, "graph-demo.cast"), options, trueColor);
        written.Add("graph-demo.cast（asciinema v2）");

        File.WriteAllText(Path.Combine(directory, "README.md"), BuildReadme(written), Utf8);
        foreach (var item in written) Console.WriteLine("写出 " + item);
        return 0;
    }

    private static void SelectFirstNode(GraphDemoApp app)
    {
        // 用真實滑鼠事件選一個畫布上的節點（證明滑鼠路徑與畫布命中測試都通）。
        var node = app.Scene.Nodes.FirstOrDefault(n => !n.IsReference);
        if (node is null) return;
        var canvas = app.Chrome.Canvas;
        var column = canvas.X + node.Bounds.CenterX - app.PanX;
        var row = canvas.Y + node.Bounds.CenterY - app.PanY;
        app.Mouse(new MouseEvent(0, column, row, false, MouseWheel.None, false, true), 1000);
        app.Key(new ConsoleKeyInfo('\0', ConsoleKey.Tab, false, false, false));
        app.Key(new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false));
    }

    private static ConsoleKeyInfo Key(char character, bool shift = false) =>
        new(character, (ConsoleKey)0, shift, false, false);

    private static void WriteCast(string path, GraphDemoOptions options, TuiTheme theme)
    {
        var builder = new StringBuilder();
        const int cols = 140;
        const int rows = 40;
        builder.Append("{\"version\":2,\"width\":").Append(cols).Append(",\"height\":").Append(rows)
            .Append(",\"timestamp\":0,\"title\":\"FUI Graph Demo\",\"env\":{\"TERM\":\"xterm-256color\",\"SHELL\":\"pwsh\"}}\n");
        var app = new GraphDemoApp(options with { Cols = cols, Rows = rows, Live = false });
        app.SetViewport(cols, rows);
        app.Fit();
        var previous = GraphDemoView.Render(app, theme);
        AppendFrame(builder, 0, DemoRaster.Diff(null, previous, theme, out _));
        var script = new Action[]
        {
            () => app.Pan(6, 0), () => app.Pan(6, 0), () => app.Zoom(1), () => app.Zoom(1),
            () => app.Zoom(-1), () => app.SetLod(DemoLod.Near), () => app.CenterView(),
            () => SelectFirstNode(app), () => app.Pan(0, 4), () => app.Pan(0, 4),
            () => app.Zoom(1), () => app.CenterView()
        };
        var time = 0.0;
        foreach (var step in script)
        {
            step();
            var frame = GraphDemoView.Render(app, theme);
            var payload = DemoRaster.Diff(previous, frame, theme, out _);
            previous = frame;
            time += 0.4;
            AppendFrame(builder, time, payload);
        }
        File.WriteAllText(path, builder.ToString(), Utf8);

        static void AppendFrame(StringBuilder builder, double time, string payload)
        {
            if (payload.Length == 0) return;
            builder.Append('[').Append(time.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture))
                .Append(",\"o\",").Append(System.Text.Json.JsonSerializer.Serialize("\x1b[?2026h" + payload + "\x1b[?2026l"))
                .Append("]\n");
        }
    }

    private static string BuildReadme(List<string> written) =>
        "# GraphDemo 截圖 / 錄製\n\n" +
        "這些檔案由 `fui --graph-demo --capture <目錄>` 生成：餵真實按鍵與滑鼠事件進同一狀態機，" +
        "渲染結果直接寫成文字與 ANSI 位元組流，不是手繪示意圖。\n\n" +
        "- `*.txt`：純文字畫面（不含 SGR），可直接 diff，也可貼進任何編輯器。\n" +
        "- `*.ansi`：同一畫面的真實輸出位元組（整幀），`cat` 後終端會顯示配色與縮圖。\n" +
        "- `graph-demo.cast`：asciinema v2 錄製，`asciinema play graph-demo.cast` 可回放平移／縮放／選中過程。\n\n" +
        "本次寫出：\n\n" + string.Join("\n", written.Select(item => "- " + item)) + "\n";
}
