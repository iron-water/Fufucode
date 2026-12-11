using System.Globalization;
using System.Text;

namespace FuFuCode.Fui.GraphDemo;

/// <summary>
/// <c>fui --graph-demo</c> 入口。隱藏命令：不進 Usage、不影響既有會話路徑。
/// 三種模式：互動（真實終端）、<c>--bench</c>（無終端量測）、<c>--capture</c>（無終端回放並匯出畫面）。
/// </summary>
internal static class GraphDemoEntry
{
    private static readonly UTF8Encoding Utf8 = new(false);

    internal const string Usage = """
        fui --graph-demo [选项]        终端画布技术验证（AutoDev/Graph 工作台复刻）

        --modules N              模块数（默认 200）
        --seed S                 随机种子（默认 42，同种子可重现）
        --relations N            关系数（默认 modules×0.7）
        --tickets N              票据数（默认 modules/6）
        --responsibilities N     责任人数量（默认 modules/10）
        --depth N                嵌套深度（默认 3）
        --lod 0|1|2|3            初始语义缩放级别（远/中/近/详）
        --layout relayout|anchored   排版策略（默认 relayout）
        --updates N              每秒模拟状态变更次数（默认 20，0 表示关闭）
        --no-live                关闭实时更新
        --organization           直接进入责任视图
        --bench                  无终端量测（固定扫 50/200/1000 三个规模）
        --capture <目录>          无终端回放并导出截图与 asciinema 录制
        --width N --height N     --bench/--capture 使用的视口尺寸
        """;

    internal static Task<int> RunAsync(string[] args)
    {
        if (args.Length > 0 && args[0] is "--help" or "-h")
        {
            Console.WriteLine(Usage);
            return Task.FromResult(0);
        }
        GraphDemoOptions options;
        string? captureDirectory = null;
        var bench = false;
        var interactiveWidth = 0;
        var interactiveHeight = 0;
        try
        {
            (options, captureDirectory, bench, interactiveWidth, interactiveHeight) = Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(TerminalText.SingleLine(error.Message));
            return Task.FromResult(2);
        }
        catch (FormatException error)
        {
            Console.Error.WriteLine(TerminalText.SingleLine(error.Message));
            return Task.FromResult(2);
        }
        var width = interactiveWidth > 0 ? interactiveWidth : 160;
        var height = interactiveHeight > 0 ? interactiveHeight : 44;
        if (bench)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "graph-demo-bench.txt");
            GraphDemoBench.Run(options with { Live = options.UpdatesPerSecond > 0 }, width, height, path);
            return Task.FromResult(0);
        }
        if (captureDirectory is not null)
            return Task.FromResult(GraphDemoCapture.Run(options, captureDirectory));
        return Task.FromResult(RunInteractive(options));
    }

    private static (GraphDemoOptions Options, string? Capture, bool Bench, int Width, int Height) Parse(string[] args)
    {
        var options = new GraphDemoOptions();
        string? capture = null, layout = null;
        var bench = false;
        var width = 0;
        var height = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!seen.Add(arg)) throw new ArgumentException("重复参数：" + arg);
            string Value() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : throw new ArgumentException(arg + " 缺少参数值。");
            int Number() => int.TryParse(Value(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
                ? value
                : throw new ArgumentException(arg + " 需要非负整数。");
            switch (arg)
            {
                case "--modules": options = options with { Modules = Math.Max(1, Number()) }; break;
                case "--seed": options = options with { Seed = Number() }; break;
                case "--relations": options = options with { Relations = Number() }; break;
                case "--tickets": options = options with { Tickets = Number() }; break;
                case "--responsibilities": options = options with { Responsibilities = Number() }; break;
                case "--depth": options = options with { Depth = Number() }; break;
                case "--updates": options = options with { UpdatesPerSecond = Number() }; break;
                case "--lod":
                    options = options with
                    {
                        Lod = Number() switch
                        {
                            0 => DemoLod.Far,
                            1 => DemoLod.Compact,
                            2 => DemoLod.Near,
                            3 => DemoLod.Detail,
                            _ => throw new ArgumentException("--lod 只能是 0..3。")
                        }
                    };
                    break;
                case "--layout": layout = Value(); break;
                case "--width": width = Number(); break;
                case "--height": height = Number(); break;
                case "--capture": capture = Value(); break;
                case "--bench": bench = true; break;
                case "--no-live": options = options with { Live = false }; break;
                case "--organization": options = options with { Organization = true }; break;
                default: throw new ArgumentException("未知参数：" + arg + "。使用 --graph-demo --help 查看用法。");
            }
        }
        if (layout is not null)
        {
            options = layout switch
            {
                "relayout" => options with { Strategy = DemoLayoutStrategy.Relayout },
                "anchored" => options with { Strategy = DemoLayoutStrategy.Anchored },
                _ => throw new ArgumentException("--layout 只能是 relayout 或 anchored。")
            };
        }
        if (options.UpdatesPerSecond == 0) options = options with { Live = false };
        return (options, capture, bench, width, height);
    }

    private static int RunInteractive(GraphDemoOptions options)
    {
        if (!TerminalSurface.IsSupported)
        {
            Console.Error.WriteLine("--graph-demo 需要交互终端；无终端环境请用 --bench 或 --capture。");
            return 2;
        }
        var theme = TuiTheme.FromEnvironment();
        using var surface = new GraphDemoSurface();
        var app = new GraphDemoApp(options with { Cols = surface.Cols, Rows = surface.Rows });
        app.SetViewport(surface.Cols, surface.Rows);
        app.Fit();
        var mouse = new List<MouseEvent>();
        var keys = new List<ConsoleKeyInfo>();
        var lastPaint = 0L;
        var quit = false;
        var painted = false;
        while (!quit)
        {
            var now = Environment.TickCount64;
            mouse.Clear();
            keys.Clear();
            surface.Pump(mouse, keys);
            var input = mouse.Count > 0 || keys.Count > 0;
            foreach (var item in mouse) app.Mouse(item, now);
            foreach (var key in keys)
                if (!app.Key(key)) { quit = true; break; }
            if (quit) break;
            app.Advance(now);
            if (surface.SizeChanged)
            {
                app.SetViewport(surface.Cols, surface.Rows);
                app.Fit();
            }
            // 節流：輸入立即出畫面（手感優先），其餘變更最多每 33ms 一次；差量輸出讓每幀流量可控。
            var due = input || now - lastPaint >= 33;
            if ((app.SceneChanged || !painted) && due)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var grid = GraphDemoView.Render(app, theme);
                watch.Stop();
                var bytes = surface.WriteFrame(grid, theme, app.DiffRepaint, out var changed, out var diffMs);
                app.MarkPainted(bytes, changed, watch.Elapsed.TotalMilliseconds, diffMs);
                lastPaint = now;
                painted = true;
            }
            Thread.Sleep(input ? 1 : 8);
        }
        return 0;
    }
}
