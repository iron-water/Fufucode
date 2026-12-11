using System.Diagnostics;
using System.Text;

namespace FuFuCode.Fui.GraphDemo;

internal sealed record DemoScaleResult(
    int Modules, int Groups, int NodeCount, int Edges,
    double LayoutMs, double RouteMs, double RouteUnbudgetedMs,
    double FarLayoutMs, double CompactLayoutMs, double NearLayoutMs, double DetailLayoutMs,
    int SceneCols, int SceneRows,
    int FullFrameBytes, int Full16Bytes, int FullMonoBytes, int FullFrameCells, double BuildMs, double DiffMs,
    int RepaintFrames, double RepaintPerSecond, long TotalBytes, double AverageFrameBytes,
    double AverageDirtyCells, double MaxBuildMs,
    double DisplacementRelayoutInsert, double DisplacementRelayoutRemove,
    double DisplacementAnchoredInsert, double DisplacementAnchoredRemove,
    int AnchoredSlotCount, int Crossings, int BlockedEdges, int Overlaps);

/// <summary>
/// 量測。全部在無終端環境跑同一條渲染管線（真實排版、真實路由、真實格差量），
/// 只把「寫到 stdout」換成「量位元組數」，因此數字可重現也可對照。
/// 固定近景（邊只在近景/詳景畫）以便跨規模比較。
/// </summary>
internal static class GraphDemoBench
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private const int Ticks = 60;
    private const int IntervalMs = 50;

    internal static void Run(GraphDemoOptions options, int cols, int rows, string? outputPath)
    {
        var report = new StringBuilder();
        void Line(string text = "")
        {
            report.AppendLine(text);
            Console.WriteLine(text);
        }
        Line("GraphDemo bench · 视口 " + cols + "x" + rows + " · seed " + options.Seed + " · depth " + options.Depth +
            " · 更新 " + options.UpdatesPerSecond + "/s · 近景（有连线的级别）");
        var theme = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var sixteen = TuiTheme.Resolve("dark", term: "xterm");
        var mono = TuiTheme.Resolve("dark", noColor: true);

        // JIT 热身：不热身的话第一个规模会虚高几十 ms。
        var warmup = new GraphDemoApp(new GraphDemoOptions { Modules = 24, Seed = 1, Cols = 80, Rows = 24, Live = false });
        warmup.SetViewport(80, 24);
        warmup.SetLod(DemoLod.Near);
        warmup.CenterView();
        _ = warmup.Scene;
        var warmGrid = GraphDemoView.Render(warmup, theme);
        _ = DemoRaster.Diff(null, warmGrid, theme, out _);

        var results = new List<DemoScaleResult>();
        foreach (var modules in new[] { 50, 200, 1000 })
            results.Add(Measure(options with { Modules = modules, Lod = DemoLod.Near }, cols, rows, theme, sixteen, mono, Line));

        Line();
        Line("== 汇总（近景 · truecolor · 视口 " + cols + "x" + rows + "） ==");
        Line(Pad("模块", 6) + Pad("分组", 6) + Pad("连线", 6) + Pad("布局ms", 9) + Pad("路由ms", 9) + Pad("整帧B", 9) +
             Pad("帧均B", 9) + Pad("脏格", 7) + Pad("重绘/s", 8) + Pad("绘制ms", 8) + Pad("最慢ms", 8));
        foreach (var r in results)
            Line(Pad(r.Modules.ToString(), 6) + Pad(r.Groups.ToString(), 6) + Pad(r.Edges.ToString(), 6) +
                 Pad(r.LayoutMs.ToString("0.0"), 9) + Pad(r.RouteMs.ToString("0.0"), 9) + Pad(r.FullFrameBytes.ToString(), 9) +
                 Pad(r.AverageFrameBytes.ToString("0"), 9) + Pad(r.AverageDirtyCells.ToString("0"), 7) +
                 Pad(r.RepaintPerSecond.ToString("0.0"), 8) + Pad((r.BuildMs + r.DiffMs).ToString("0.0"), 8) +
                 Pad(r.MaxBuildMs.ToString("0.0"), 8));

        Line();
        Line("== 颜色能力与字节数（整帧） ==");
        Line(Pad("模块", 6) + Pad("truecolor", 11) + Pad("ANSI16", 9) + "NO_COLOR");
        foreach (var r in results)
            Line(Pad(r.Modules.ToString(), 6) + Pad(r.FullFrameBytes.ToString(), 11) + Pad(r.Full16Bytes.ToString(), 9) +
                 r.FullMonoBytes);

        Line();
        Line("== 版面稳定性（插入/删除一个模块后，其余节点的平均曼哈顿位移，单位：格） ==");
        Line(Pad("模块", 6) + Pad("重排/插入", 11) + Pad("重排/删除", 11) + Pad("稳定/插入", 11) + Pad("稳定/删除", 11) + "格位");
        foreach (var r in results)
            Line(Pad(r.Modules.ToString(), 6) + Pad(r.DisplacementRelayoutInsert.ToString("0.00"), 11) +
                 Pad(r.DisplacementRelayoutRemove.ToString("0.00"), 11) +
                 Pad(r.DisplacementAnchoredInsert.ToString("0.00"), 11) +
                 Pad(r.DisplacementAnchoredRemove.ToString("0.00"), 11) + r.AnchoredSlotCount);

        Line();
        Line("== 各级别排版成本与路由 ==");
        Line(Pad("模块", 6) + Pad("远景", 8) + Pad("中景", 8) + Pad("近景", 8) + Pad("详景", 8) + Pad("路由(全量边)", 13) + "场景格");
        foreach (var r in results)
            Line(Pad(r.Modules.ToString(), 6) + Pad(r.FarLayoutMs.ToString("0.0"), 8) +
                 Pad(r.CompactLayoutMs.ToString("0.0"), 8) + Pad(r.NearLayoutMs.ToString("0.0"), 8) +
                 Pad(r.DetailLayoutMs.ToString("0.0"), 8) + Pad(r.RouteUnbudgetedMs.ToString("0.0"), 13) +
                 r.SceneCols + "x" + r.SceneRows);

        Line();
        Line("== 路由质量（近景、带连线预算） ==");
        foreach (var r in results)
            Line("模块 " + r.Modules + "：交叉 " + r.Crossings + " · 重叠 " + r.Overlaps + " · 无解边 " + r.BlockedEdges);

        if (outputPath is null) return;
        try
        {
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(outputPath, report.ToString(), Utf8);
        }
        catch (IOException error)
        {
            Line("（写入 " + outputPath + " 失败：" + error.Message + "）");
        }
    }

    private static DemoScaleResult Measure(GraphDemoOptions options, int cols, int rows, TuiTheme theme, TuiTheme sixteen,
        TuiTheme mono, Action<string> log)
    {
        var app = new GraphDemoApp(options with { Live = true });
        app.SetViewport(cols, rows);
        app.SetLod(DemoLod.Near);
        app.CenterView();
        var scene = app.Scene;
        var layoutMs = app.LastLayoutMs;
        var routeMs = app.LastRouteMs;

        // 各级别排版成本（独立量，避免快取掩盖）；路由另量全量边，说明为什么需要连线预算。
        double LayoutOnly(DemoLod lod)
        {
            var layout = new GraphDemoLayout(options.Strategy);
            var watch = Stopwatch.StartNew();
            _ = layout.Build(app.Snapshot, null, options.Depth, lod);
            watch.Stop();
            return watch.Elapsed.TotalMilliseconds;
        }
        var farLayout = LayoutOnly(DemoLod.Far);
        var compactLayout = LayoutOnly(DemoLod.Compact);
        var nearLayout = LayoutOnly(DemoLod.Near);
        var detailLayout = LayoutOnly(DemoLod.Detail);
        var unbudgetedScene = new GraphDemoLayout(options.Strategy).Build(app.Snapshot, null, options.Depth, DemoLod.Near);
        var routeWatch = Stopwatch.StartNew();
        _ = GraphDemoRouter.Route(unbudgetedScene);
        routeWatch.Stop();
        var unbudgetedRoute = routeWatch.Elapsed.TotalMilliseconds;

        // 热身后再量：首帧包含 JIT，不能拿来当稳态数字。
        for (var warmup = 0; warmup < 3; warmup++)
        {
            var warm = GraphDemoView.Render(app, theme);
            _ = DemoRaster.Diff(null, warm, theme, out _);
        }

        var buildWatch = Stopwatch.StartNew();
        var grid = GraphDemoView.Render(app, theme);
        buildWatch.Stop();
        var full = DemoRaster.Diff(null, grid, theme, out var fullStats);
        var fullBytes = Utf8.GetByteCount(full);
        var full16 = Utf8.GetByteCount(DemoRaster.Diff(null, grid, sixteen, out _));
        var fullMono = Utf8.GetByteCount(DemoRaster.Diff(null, grid, mono, out _));

        // 高频更新：20 次/秒，模拟 3 秒。
        var previous = grid;
        var frames = 0;
        var totalBytes = 0L;
        var dirty = 0L;
        var buildTotal = 0.0;
        var diffTotal = 0.0;
        var maxBuild = 0.0;
        var clock = 0L;
        for (var step = 0; step < Ticks; step++)
        {
            clock += IntervalMs;
            app.Advance(clock);
            if (!app.SceneChanged) continue;
            var watch = Stopwatch.StartNew();
            var frame = GraphDemoView.Render(app, theme);
            watch.Stop();
            var frameBuild = watch.Elapsed.TotalMilliseconds;
            var payload = DemoRaster.Diff(previous, frame, theme, out var stats);
            previous = frame;
            var bytes = payload.Length == 0 ? 0 : Utf8.GetByteCount(payload);
            app.MarkPainted(bytes, stats.ChangedCells, frameBuild, stats.DiffMs);
            frames++;
            totalBytes += bytes;
            dirty += stats.ChangedCells;
            buildTotal += frameBuild;
            diffTotal += stats.DiffMs;
            maxBuild = Math.Max(maxBuild, frameBuild);
        }
        var simulatedSeconds = Ticks * IntervalMs / 1000.0;

        // 稳定性：两种策略各用新实例，近景、同一随机序列下插入/删除。
        var maxDisplacementAnchored = 0.0;
        var maxDisplacementRelayout = 0.0;
        double Displacement(DemoLayoutStrategy strategy, bool insert)
        {
            var probe = new GraphDemoApp(options with { Live = false, Strategy = strategy });
            probe.SetViewport(cols, rows);
            probe.SetLod(DemoLod.Near);
            probe.CenterView();
            _ = probe.Scene;
            if (insert) probe.InsertModule();
            else probe.RemoveModule();
            if (strategy == DemoLayoutStrategy.Anchored) maxDisplacementAnchored = probe.MaxDisplacement;
            else maxDisplacementRelayout = probe.MaxDisplacement;
            return probe.AverageDisplacement;
        }
        var relayoutInsert = Displacement(DemoLayoutStrategy.Relayout, insert: true);
        var relayoutRemove = Displacement(DemoLayoutStrategy.Relayout, insert: false);
        var anchoredInsert = Displacement(DemoLayoutStrategy.Anchored, insert: true);
        var anchoredRemove = Displacement(DemoLayoutStrategy.Anchored, insert: false);
        var anchoredProbe = new GraphDemoApp(options with { Live = false, Strategy = DemoLayoutStrategy.Anchored });
        anchoredProbe.SetViewport(cols, rows);
        anchoredProbe.SetLod(DemoLod.Near);
        anchoredProbe.CenterView();
        _ = anchoredProbe.Scene;

        var result = new DemoScaleResult(options.Modules, scene.Groups.Count, scene.Nodes.Count, scene.Edges.Count,
            layoutMs, routeMs, unbudgetedRoute, farLayout, compactLayout, nearLayout, detailLayout,
            scene.Bounds.Cols, scene.Bounds.Rows, fullBytes, full16, fullMono, fullStats.ChangedCells,
            buildWatch.Elapsed.TotalMilliseconds, fullStats.DiffMs, frames, frames / simulatedSeconds, totalBytes,
            frames == 0 ? 0 : totalBytes / (double)frames, frames == 0 ? 0 : dirty / (double)frames, maxBuild,
            relayoutInsert, relayoutRemove, anchoredInsert, anchoredRemove, anchoredProbe.CurrentLayoutSlotCount,
            app.CurrentRouteStats.Crossings, app.CurrentRouteStats.BlockedEdges, app.CurrentRouteStats.Overlaps);

        log("── 模块 " + options.Modules + " ──");
        log("  排版 " + layoutMs.ToString("0.0") + "ms（远景 " + farLayout.ToString("0.0") + " / 中景 " +
            compactLayout.ToString("0.0") + " / 近景 " + nearLayout.ToString("0.0") + " / 详景 " +
            detailLayout.ToString("0.0") + "ms）· 路由（带预算）" + routeMs.ToString("0.0") + "ms · 全量边 " +
            unbudgetedRoute.ToString("0.0") + "ms");
        log("  场景 " + scene.Bounds.Cols + "x" + scene.Bounds.Rows + " 格 · 节点 " + scene.Nodes.Count + " · 分组 " +
            scene.Groups.Count + " · 连线 " + scene.Edges.Count + "（隐藏 " + app.HiddenEdges + "）");
        log("  整帧输出 " + fullBytes + "B（truecolor）/ " + full16 + "B（16 色）/ " + fullMono + "B（NO_COLOR）· 脏格 " +
            fullStats.ChangedCells);
        log("  20 次/秒 × " + simulatedSeconds.ToString("0") + "s：重绘 " + frames + " 帧（" +
            (frames / simulatedSeconds).ToString("0.0") + " 帧/秒）· 帧均 " +
            (frames == 0 ? 0 : totalBytes / (double)frames).ToString("0") + "B · 脏格均 " +
            (frames == 0 ? 0 : dirty / (double)frames).ToString("0") + " · 绘制均 " +
            (frames == 0 ? 0 : (buildTotal + diffTotal) / frames).ToString("0.00") + "ms · 最慢 " +
            maxBuild.ToString("0.00") + "ms");
        log("  稳定性：重排 插入 " + relayoutInsert.ToString("0.00") + " 格 / 删除 " + relayoutRemove.ToString("0.00") +
            " 格；稳定 插入 " + anchoredInsert.ToString("0.00") + " 格 / 删除 " + anchoredRemove.ToString("0.00") +
            " 格（单点最大位移：重排 " + maxDisplacementRelayout.ToString("0.0") + " / 稳定 " +
            maxDisplacementAnchored.ToString("0.0") + " 格）");
        return result;
    }

    private static string Pad(string value, int width) =>
        TerminalText.Width(value) >= width ? value + " " : value + new string(' ', width - TerminalText.Width(value));
}
