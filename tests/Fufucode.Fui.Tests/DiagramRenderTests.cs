using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

internal static class DiagramRenderTests
{
    private static readonly ImageCells DarkCell = new(10, 20, Foreground: 0xF2F1EE, Background: 0x121622);
    private static readonly ImageCells LightCell = new(10, 20, Foreground: 0x0F172A, Background: 0xF8FAFC);

    internal static void Run()
    {
        TestMermaidExistingSevenTypes();
        TestMermaidGantt();
        TestMermaidMindmap();
        TestMermaidTimeline();
        TestMermaidErrors();
        TestSkiaRasterThemesAndCjk();
        TestMindmapDiagram();
        TestPlotDiagram();
        TestWavedromDiagram();
        TestRelationGraph();
        TestDecisionTree();
        TestVennDiagram();
        TestUpSetPlot();
        TestDispatcherLanguagesAndErrors();
    }

    // ───────────────────────── D1: Mermaid ─────────────────────────

    private static void TestMermaidExistingSevenTypes()
    {
        Check(MermaidDiagram.TryRender("flowchart TD\nA[开始] -->|ok| B[结束]", 70, out var fl, out _) &&
              fl.Any(l => l.Contains("开始", StringComparison.Ordinal) && l.Contains('│')),
            "existing flowchart still renders");
        Check(MermaidDiagram.TryRender("sequenceDiagram\nA->>B: 请求\nB-->>A: 响应", 70, out var sq, out _) &&
              sq.Any(l => l.Contains("请求", StringComparison.Ordinal)),
            "existing sequenceDiagram still renders");
        Check(MermaidDiagram.TryRender("stateDiagram-v2\n[*] --> Active\nActive --> [*]", 70, out var st, out _) &&
              st.Any(l => l.Contains("Active", StringComparison.Ordinal)),
            "existing stateDiagram still renders");
        Check(MermaidDiagram.TryRender("classDiagram\nclass Engine {\n+Render()\n}\nEngine --> Canvas", 70, out var cl, out _) &&
              cl.Any(l => l.Contains("+Render()", StringComparison.Ordinal)),
            "existing classDiagram still renders");
        Check(MermaidDiagram.TryRender("erDiagram\nUSER ||--o{ ORDER : places", 70, out var er, out _) &&
              er.Any(l => l.Contains("places", StringComparison.Ordinal)),
            "existing erDiagram still renders");
        Check(MermaidDiagram.TryRender("xychart-beta\nx-axis [A B C]\nbar [2 5 3]", 60, out var xy, out _) &&
              xy.Any(l => l.Contains('█')),
            "existing xychart still renders");
        Check(MermaidDiagram.TryRender("pie\n title Demo\n \"X\" : 70\n \"Y\" : 30", 60, out var pi, out _) &&
              pi.Any(l => l.Contains("70.0%", StringComparison.Ordinal)),
            "existing pie still renders");
    }

    private static void TestMermaidGantt()
    {
        const string gantt = """
            gantt
                title 终端可视化引擎发布计划
                dateFormat YYYY-MM-DD
                excludes weekends
                section 设计与调研
                需求评审     :done, des1, 2026-05-01, 2026-05-04
                架构设计     :active, des2, after des1, 3d
                方案定稿     :crit, milestone, m1, after des2, 0d
                section 研发交付
                核心渲染实现 :crit, dev1, after des2, 5d
                单元测试验证 :dev2, after dev1, 48h
            """;

        Check(MermaidDiagram.TryRender(gantt, 84, out var lines, out var reason), "gantt renders: " + reason);
        var joined = string.Join('\n', lines);
        Check(joined.Contains("终端可视化引擎发布计划", StringComparison.Ordinal), "gantt title visible");
        Check(joined.Contains("设计与调研", StringComparison.Ordinal) && joined.Contains("研发交付", StringComparison.Ordinal),
            "gantt section headers visible");
        Check(joined.Contains("需求评审", StringComparison.Ordinal) && joined.Contains("核心渲染实现", StringComparison.Ordinal),
            "gantt CJK task labels visible");
        Check(joined.Contains('✓') && joined.Contains('▶') && joined.Contains('!') && joined.Contains('◆'),
            "gantt status badges (done/active/crit/milestone) visible");
        Check(joined.Contains('▒') && joined.Contains('█') && joined.Contains('▓'),
            "gantt distinct bar fills visible");
        Check(joined.Contains("05-01", StringComparison.Ordinal), "gantt date axis tick visible");
        CheckTerminalSafe(lines, 84, "gantt");
    }

    private static void TestMermaidMindmap()
    {
        const string mm = """
            mindmap
              root((核心渲染体系))
                ::icon(fa fa-book)
                文本引擎
                  [Markdown 扩展]
                  (Mermaid 图表)
                图形引擎
                  {{Skia 2x SSAA}}
                  SIXEL 输出
                  半块字符回退
            """;

        Check(MermaidDiagram.TryRender(mm, 76, out var lines, out var reason), "mermaid mindmap renders: " + reason);
        var joined = string.Join('\n', lines);
        Check(joined.Contains("核心渲染体系", StringComparison.Ordinal) &&
              joined.Contains("Markdown 扩展", StringComparison.Ordinal) &&
              joined.Contains("Skia 2x SSAA", StringComparison.Ordinal) &&
              joined.Contains("半块字符回退", StringComparison.Ordinal),
            "mermaid mindmap preserves hierarchy and CJK labels");
        Check(joined.Contains('╭') && joined.Contains("├──", StringComparison.Ordinal) && joined.Contains("└──", StringComparison.Ordinal),
            "mermaid mindmap renders box root and tree connectors");
        Check(!joined.Contains("::icon", StringComparison.Ordinal), "mermaid mindmap strips ::icon directive");
        CheckTerminalSafe(lines, 76, "mermaid mindmap");
    }

    private static void TestMermaidTimeline()
    {
        const string tl = """
            timeline
                title Fufucode 演进里程碑
                section 2025 奠基期
                  Q1 : 架构立项 : 终端核心原型
                  Q2 : 异步事件流落地
                section 2026 增强期
                  Q1 : SIXEL 图像渲染
                     : 数学公式栅格化
                  Q2 : 多图表引擎扩展
            """;

        Check(MermaidDiagram.TryRender(tl, 80, out var lines, out var reason), "mermaid timeline renders: " + reason);
        var joined = string.Join('\n', lines);
        Check(joined.Contains("Fufucode 演进里程碑", StringComparison.Ordinal), "timeline title visible");
        Check(joined.Contains("2025 奠基期", StringComparison.Ordinal) && joined.Contains("2026 增强期", StringComparison.Ordinal),
            "timeline sections visible");
        Check(joined.Contains("终端核心原型", StringComparison.Ordinal) && joined.Contains("数学公式栅格化", StringComparison.Ordinal),
            "timeline multi-events and continuation events visible");
        Check(joined.Contains("──●──", StringComparison.Ordinal) && joined.Contains('│'),
            "timeline milestone rail visible");
        CheckTerminalSafe(lines, 80, "mermaid timeline");
    }

    private static void TestMermaidErrors()
    {
        Check(!MermaidDiagram.TryRender("", 80, out _, out var r1) && r1.Length > 0, "empty mermaid fails cleanly");
        Check(!MermaidDiagram.TryRender("flowchart TD\nA-->B", 8, out _, out var r2) && r2.Length > 0, "narrow width fails cleanly");
        Check(!MermaidDiagram.TryRender("quadrantChart\n title Q", 80, out _, out var r3) && r3.Contains("不支持", StringComparison.Ordinal),
            "unsupported mermaid type reports honest reason");
        Check(!MermaidDiagram.TryRender("gantt\n title EmptyOnly", 80, out _, out var r4) && r4.Length > 0, "empty gantt fails cleanly");
        Check(!MermaidDiagram.TryRender("timeline\n title EmptyOnly", 80, out _, out var r5) && r5.Length > 0, "empty timeline fails cleanly");
    }

    // ───────────────────────── Skia Shared Raster ─────────────────────────

    private static void TestSkiaRasterThemesAndCjk()
    {
        const string sample = """
            # 中文架构总览
            - 渲染管线
              - 矢量抗锯齿
            - 输出适配
              - SIXEL 真彩
            """;

        var darkPng = MindmapDiagram.TryRenderPng(sample, isDark: true, out var errDark);
        var lightPng = MindmapDiagram.TryRenderPng(sample, isDark: false, out var errLight);
        Check(darkPng is { Length: > 200 } && string.IsNullOrEmpty(errDark), "dark PNG renders");
        Check(lightPng is { Length: > 200 } && string.IsNullOrEmpty(errLight), "light PNG renders");
        Check(!darkPng!.SequenceEqual(lightPng!), "dark and light themes produce distinct rendered images");

        var decodedDark = ImageDecoder.TryDecode(darkPng, "image/png");
        var decodedLight = ImageDecoder.TryDecode(lightPng, "image/png");
        Check(decodedDark is { Width: >= 200, Height: >= 120, FormatLabel: "PNG" }, "dark PNG decodes cleanly");
        Check(decodedLight is { Width: >= 200, Height: >= 120, FormatLabel: "PNG" }, "light PNG decodes cleanly");
        // Verify dark background pixel vs light background pixel luminance
        var darkLum = decodedDark!.Rgba[0] + decodedDark.Rgba[1] + decodedDark.Rgba[2];
        var lightLum = decodedLight!.Rgba[0] + decodedLight.Rgba[1] + decodedLight.Rgba[2];
        Check(darkLum < 160 && lightLum > 650, $"dark bg luminance ({darkLum}) < light bg luminance ({lightLum})");
    }

    // ───────────────────────── D2: MindmapDiagram ─────────────────────────

    private static void TestMindmapDiagram()
    {
        const string mdMindmap = """
            title: FUI 图表生态
            direction=both
            # FUI 渲染引擎
            ## 思维导图
            - Markmap 语法
              - 标题层级
              - 缩进列表
            - 贝塞尔连线
            ## 数据可视化
            - 折线与柱状图
            - 韦恩与 UpSet
            """;

        AssertDispatcherSixelAndHalfBlock("mindmap", mdMindmap, "MINDMAP");
        AssertDispatcherSixelAndHalfBlock("markmap", "direction=lr\n- Root\n  - Child A\n  - Child B\n    - Grandchild", "MINDMAP");
        AssertDispatcherSixelAndHalfBlock("mindmap", "direction=rl\n- Root\n  - Left 1\n  - Left 2", "MINDMAP");

        Check(MindmapDiagram.TryRenderText(mdMindmap, 72, out var textFallback, out var err), "mindmap text fallback: " + err);
        var joined = string.Join('\n', textFallback);
        Check(joined.Contains("FUI 渲染引擎", StringComparison.Ordinal) && joined.Contains("贝塞尔连线", StringComparison.Ordinal) &&
              joined.Contains("├──", StringComparison.Ordinal),
            "mindmap text fallback renders CJK Unicode tree");
        CheckTerminalSafe(textFallback, 72, "mindmap text fallback");

        Check(!MindmapDiagram.TryRender("   ", 80, DarkCell, true, out _, out var emptyErr) && emptyErr.Length > 0,
            "empty mindmap fails cleanly");
    }

    // ───────────────────────── D3: PlotDiagram ─────────────────────────

    private static void TestPlotDiagram()
    {
        // 1. Line chart (JSON multi-series with hex color)
        const string lineJson = """
            {
              "type": "line",
              "title": "吞吐量趋势 (QPS)",
              "xLabel": "季度",
              "yLabel": "QPS",
              "labels": ["Q1", "Q2", "Q3", "Q4"],
              "series": [
                { "name": "核心服务", "data": [120, 240, 310, 480], "color": "#38bdf8" },
                { "name": "边缘缓存", "data": [80, 150, 210, 340], "color": "#34d399" }
              ]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("plot", lineJson, "PLOT");

        // 2. Bar chart (concise YAML-like)
        const string barYaml = """
            type: bar
            title: 月度交付对比
            labels: [1月, 2月, 3月, 4月]
            series:
              - name: 计划
                data: [12, 18, 22, 26]
              - name: 实际
                data: [14, 16, 25, 30]
            """;
        AssertDispatcherSixelAndHalfBlock("chart", barYaml, "PLOT");

        // 3. Area chart (concise key-value)
        const string areaYaml = """
            type: area
            title: 内存占用 (MB)
            labels: T1, T2, T3, T4, T5
            Heap: 45, 62, 58, 74, 68
            """;
        AssertDispatcherSixelAndHalfBlock("plot", areaYaml, "PLOT");

        // 4. Scatter + Flot [[x,y],...] array
        const string flotScatter = """
            {
              "type": "scatter",
              "title": "延迟分布",
              "series": [
                { "name": "样本A", "data": [[1.0, 12.5], [2.5, 18.2], [4.0, 27.8], [5.5, 33.1]] },
                { "name": "样本B", "data": [[1.2, 9.0], [3.0, 22.0], [4.8, 25.5]] }
              ]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("plot", flotScatter, "PLOT");
        AssertDispatcherSixelAndHalfBlock("plot", "[[0, 1], [1, 4], [2, 9], [3, 16]]", "PLOT");

        // 5. Pie chart
        const string pieJson = """
            {
              "type": "pie",
              "title": "语言分布",
              "labels": ["C#", "Rust", "TypeScript", "Python"],
              "data": [48, 22, 18, 12]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("chart", pieJson, "PLOT");

        Check(PlotDiagram.TryRenderText(pieJson, 64, out var pieTxt, out _), "plot pie text fallback works");
        Check(string.Join('\n', pieTxt).Contains("48.0%", StringComparison.Ordinal), "plot pie text fallback shows percentages");

        // Error handling
        Check(!FuiRichDiagramDispatcher.TryRender("plot", "{ invalid json", 80, DarkCell, true, out var rBad, out var tBad, out var eBad) &&
              rBad is null && tBad is null && !string.IsNullOrWhiteSpace(eBad),
            "invalid plot JSON fails cleanly with error");
    }

    // ───────────────────────── D4: WavedromDiagram ─────────────────────────

    private static void TestWavedromDiagram()
    {
        // Relaxed JS-style WaveDrom with clock arrows, groups, spacer, hatched unknown, high-Z, data buses, gap, head & foot
        const string waveRelaxed = """
            {
              head: { text: 'AXI Bus Timing', tick: 0 },
              signal: [
                { name: 'clk',   wave: 'P.......', period: 1 },
                { name: 'valid', wave: '0.1..0.1', phase: 0.2 },
                ['Data Channel',
                  { name: 'bus',  wave: 'x.=345.z', data: ['HDR', 'D0', 'D1', 'CRC'] },
                  { name: 'mask', wave: '0.h.l|h.' }
                ],
                {},
                { name: 'nclk',  wave: 'N.......' }
              ],
              foot: { text: 'Cycle Unit: 10ns', tock: 1 }
            }
            """;

        AssertDispatcherSixelAndHalfBlock("wavedrom", waveRelaxed, "WAVEDROM");

        // Strict JSON with space-separated data string
        const string waveStrict = """
            {
              "signal": [
                { "name": "clk", "wave": "p....." },
                { "name": "req", "wave": "0.H..L" },
                { "name": "data", "wave": "x.2.5.", "data": "ADDR PAYLOAD" }
              ]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("wavedrom", waveStrict, "WAVEDROM");

        Check(WavedromDiagram.TryRenderText(waveStrict, 72, out var wdText, out _), "wavedrom text fallback works");
        Check(string.Join('\n', wdText).Contains("ADDR", StringComparison.Ordinal), "wavedrom text fallback keeps bus labels");

        // Error cases
        Check(!FuiRichDiagramDispatcher.TryRender("wavedrom", "{ \"head\": { \"text\": \"no signal\" } }", 80, DarkCell, true,
              out var rBad, out var tBad, out var eBad) && rBad is null && tBad is null && !string.IsNullOrWhiteSpace(eBad),
            "wavedrom without signal fails cleanly");
    }

    // ───────────────────────── D7: AdvancedCharts ─────────────────────────

    private static void TestRelationGraph()
    {
        const string dsl = """
            title: 微服务调用拓扑
            Gateway [group=Edge, label="API 网关"]
            Auth [group=Core, label="鉴权服务"]
            Order [group=Core, label="订单服务"]
            Cache [group=Storage, label="Redis 缓存"]
            DB [group=Storage, label="主数据库"]
            Gateway -> Auth : JWT (2.0)
            Gateway -> Order : gRPC (3.0)
            Order <-> Cache : 读写 (1.5)
            Order -> DB : 落盘 (2.5)
            Auth -- Cache : Session
            """;

        AssertDispatcherSixelAndHalfBlock("relation", dsl, "RELATION");

        const string json = """
            {
              "title": "Agent Mesh",
              "nodes": [
                { "id": "C", "label": "Coordinator", "group": "Control" },
                { "id": "W1", "label": "Worker A", "group": "Exec" },
                { "id": "W2", "label": "Worker B", "group": "Exec" }
              ],
              "edges": [
                { "from": "C", "to": "W1", "label": "assign", "weight": 2 },
                { "from": "C", "to": "W2", "label": "assign", "weight": 2 },
                { "from": "W1", "to": "W2", "label": "handoff", "bidirectional": true }
              ]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("network", json, "RELATION");
        Check(AdvancedCharts.TryRenderRelationText(dsl, 72, out var relTxt, out _) &&
              string.Join('\n', relTxt).Contains("API 网关", StringComparison.Ordinal),
            "relation text fallback works");
    }

    private static void TestDecisionTree()
    {
        const string dsl = """
            title: 自动发布审批决策树
            ? 所有单测通过?
              [是] ? 覆盖率 >= 80%?
                [是] -> (批准发布)
                [否] -> [补充测试用例]
              [否] -> (阻断并修复)
            """;

        AssertDispatcherSixelAndHalfBlock("decision", dsl, "DECISION");

        const string json = """
            {
              "title": "Scaling Policy",
              "root": {
                "label": "CPU > 85%?",
                "kind": "decision",
                "children": [
                  {
                    "edge": "Yes (p=0.3)",
                    "label": "Add 2 Replicas",
                    "kind": "action",
                    "children": [
                      { "edge": "Stable", "label": "Healthy", "kind": "outcome" }
                    ]
                  },
                  { "edge": "No (p=0.7)", "label": "Keep Current", "kind": "outcome" }
                ]
              }
            }
            """;
        AssertDispatcherSixelAndHalfBlock("decision-tree", json, "DECISION");
        Check(AdvancedCharts.TryRenderDecisionText(dsl, 72, out var decTxt, out _) &&
              string.Join('\n', decTxt).Contains("批准发布", StringComparison.Ordinal),
            "decision text fallback works");
    }

    private static void TestVennDiagram()
    {
        // 2-set DSL
        const string venn2 = """
            title: 前后端能力交集
            A: 前端 = 24
            B: 后端 = 30
            A&B: 10
            """;
        AssertDispatcherSixelAndHalfBlock("venn", venn2, "VENN");

        // 3-set DSL
        const string venn3 = """
            title: 团队技能分布
            A: C# = 18
            B: Rust = 12
            C: AI = 15
            A&B: 5
            B&C: 3
            A&C: 7
            A&B&C: 2
            """;
        AssertDispatcherSixelAndHalfBlock("venn", venn3, "VENN");

        // JSON 3-set
        const string vennJson = """
            {
              "title": "Overlap JSON",
              "sets": [
                { "id": "X", "label": "Set X", "size": 20 },
                { "id": "Y", "label": "Set Y", "size": 16 },
                { "id": "Z", "label": "Set Z", "size": 14 }
              ],
              "intersections": [
                { "sets": ["X", "Y"], "value": "6" },
                { "sets": ["X", "Y", "Z"], "value": "3" }
              ]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("venn", vennJson, "VENN");
        Check(AdvancedCharts.TryRenderVennText(venn3, 72, out var vennTxt, out _) &&
              string.Join('\n', vennTxt).Contains("∩", StringComparison.Ordinal),
            "venn text fallback works");

        // Reject 1-set or 4-set
        Check(!FuiRichDiagramDispatcher.TryRender("venn", "A: 10", 80, DarkCell, true, out _, out _, out var e1) && !string.IsNullOrEmpty(e1),
            "1-set venn rejected cleanly");
        Check(!FuiRichDiagramDispatcher.TryRender("venn", "A: 1\nB: 2\nC: 3\nD: 4", 80, DarkCell, true, out _, out _, out var e4) && !string.IsNullOrEmpty(e4),
            "4-set venn rejected cleanly");
    }

    private static void TestUpSetPlot()
    {
        const string upsetDsl = """
            title: 缺陷来源交集矩阵 (UpSet)
            sets: UI=45, API=38, DB=29, Auth=18
            UI & API: 14
            UI & DB: 9
            API & DB & Auth: 7
            UI: 16
            API: 12
            DB: 8
            Auth: 5
            """;

        AssertDispatcherSixelAndHalfBlock("upset", upsetDsl, "UPSET");

        const string upsetJson = """
            {
              "title": "Feature Adoption",
              "sets": { "Sixel": 60, "Math": 42, "Mermaid": 55 },
              "intersections": [
                { "sets": ["Sixel", "Math", "Mermaid"], "size": 24 },
                { "sets": ["Sixel", "Mermaid"], "size": 18 },
                { "sets": ["Math", "Mermaid"], "size": 9 },
                { "sets": ["Sixel"], "size": 12 }
              ]
            }
            """;
        AssertDispatcherSixelAndHalfBlock("upset", upsetJson, "UPSET");
        Check(AdvancedCharts.TryRenderUpSetText(upsetDsl, 72, out var upTxt, out _) &&
              string.Join('\n', upTxt).Contains('█'),
            "upset text fallback works");
    }

    private static void TestDispatcherLanguagesAndErrors()
    {
        string[] supported = ["mindmap", "markmap", "plot", "chart", "wavedrom", "relation", "network", "decision", "decision-tree", "venn", "upset"];
        foreach (var lang in supported)
            Check(FuiRichDiagramDispatcher.IsSupportedLanguage(lang), $"dispatcher supports '{lang}'");

        Check(!FuiRichDiagramDispatcher.IsSupportedLanguage("csharp"), "dispatcher ignores regular code languages");
        Check(!FuiRichDiagramDispatcher.IsSupportedLanguage("unknown-viz"), "dispatcher rejects unknown language");
        Check(!FuiRichDiagramDispatcher.TryRender("unknown-viz", "foo", 80, DarkCell, true, out var r, out var t, out var err) &&
              r is null && t is null && !string.IsNullOrWhiteSpace(err),
            "dispatcher returns clean error on unsupported language");
    }

    // ───────────────────────── Helpers ─────────────────────────

    private static void AssertDispatcherSixelAndHalfBlock(string lang, string source, string expectedFormat)
    {
        // SIXEL (Dark theme)
        Check(FuiRichDiagramDispatcher.TryRender(lang, source, 88, DarkCell, isDark: true,
                out var sixelDark, out _, out var errDark) &&
              sixelDark is not null && sixelDark.Strips.Count > 0 && sixelDark.FormatLabel == expectedFormat,
            $"{lang} SIXEL dark renders ({errDark})");
        Check(sixelDark!.Strips.Any(s => s.StartsWith("\x1bP0;1;0q", StringComparison.Ordinal) && s.EndsWith("\x1b\\", StringComparison.Ordinal)),
            $"{lang} SIXEL dark emits valid P2=1 SIXEL strips");

        // SIXEL (Light theme)
        Check(FuiRichDiagramDispatcher.TryRender(lang, source, 88, LightCell, isDark: false,
                out var sixelLight, out _, out var errLight) &&
              sixelLight is not null && sixelLight.Strips.Count > 0,
            $"{lang} SIXEL light renders ({errLight})");
        Check(!sixelDark.Strips.SequenceEqual(sixelLight!.Strips),
            $"{lang} dark and light SIXEL rasters differ");

        // TrueColor half-block fallback (cell: null)
        Check(FuiRichDiagramDispatcher.TryRender(lang, source, 72, cell: null, isDark: true,
                out var halfBlock, out _, out var errHb) &&
              halfBlock is not null && halfBlock.Strips.Count > 0 && halfBlock.FormatLabel == expectedFormat,
            $"{lang} half-block renders ({errHb})");
        Check(halfBlock!.Strips.All(s => !s.Contains("\x1bP", StringComparison.Ordinal)),
            $"{lang} half-block emits zero SIXEL escapes");
        Check(halfBlock.Strips.Any(s => s.Contains('▀') && s.Contains("\x1b[38;2;", StringComparison.Ordinal)),
            $"{lang} half-block emits TrueColor half-block rows");
    }

    private static void CheckTerminalSafe(string[] lines, int width, string context)
    {
        Check(lines.Length > 0, context + " produced rows");
        foreach (var line in lines)
        {
            Check(TerminalText.Width(line) <= width, $"{context} line width {TerminalText.Width(line)} <= {width}: {line}");
            Check(!line.Any(char.IsControl), $"{context} line contains no control chars");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DiagramRenderTests failed: " + message);
    }
}
