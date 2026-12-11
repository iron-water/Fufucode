using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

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
        TestMermaidBugFixesEv60AndEv80();
        TestMermaidNewFiveTypes();
        TestMermaidErrors();
        TestSkiaRasterThemesAndCjk();
        TestMindmapDiagram();
        TestPlotDiagram();
        TestVegaLiteDiagram();
        TestDotDiagram();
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
                title FuFuCode 演进里程碑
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
        Check(joined.Contains("FuFuCode 演进里程碑", StringComparison.Ordinal), "timeline title visible");
        Check(joined.Contains("2025 奠基期", StringComparison.Ordinal) && joined.Contains("2026 增强期", StringComparison.Ordinal),
            "timeline sections visible");
        Check(joined.Contains("终端核心原型", StringComparison.Ordinal) && joined.Contains("数学公式栅格化", StringComparison.Ordinal),
            "timeline multi-events and continuation events visible");
        Check(joined.Contains("──●──", StringComparison.Ordinal) && joined.Contains('│'),
            "timeline milestone rail visible");
        CheckTerminalSafe(lines, 80, "mermaid timeline");
    }

    private static void TestMermaidBugFixesEv60AndEv80()
    {
        // 1a. Sequence diagram ghost participant fix (ev60 & ev80)
        const string seq60 = """
            sequenceDiagram
                participant U as 用户
                participant K as FUMO 内核
                participant T as 工具执行器
                U->>K: 测试渲染
                K->>T: read_file / run_command
                T-->>K: 结果文本
                K-->>U: Markdown + 图表
                Note over K,U: 全流程单代内完成
            """;
        Check(MermaidDiagram.TryRender(seq60, 88, out var sq60, out var rSeq60), "ev60 sequence renders: " + rSeq60);
        var sq60Join = string.Join('\n', sq60);
        Check(!sq60Join.Contains("K-", StringComparison.Ordinal) &&
              !sq60Join.Contains("T-", StringComparison.Ordinal) &&
              !sq60Join.Contains("C-", StringComparison.Ordinal),
            "ev60 sequence has zero ghost K-/T-/C- participants");
        Check(sq60Join.Contains("用户", StringComparison.Ordinal) &&
              sq60Join.Contains("FUMO 内核", StringComparison.Ordinal) &&
              sq60Join.Contains("工具执行器", StringComparison.Ordinal) &&
              sq60Join.Contains("全流程单代内完成", StringComparison.Ordinal),
            "ev60 sequence keeps aliases and note intact");
        CheckTerminalSafe(sq60, 88, "ev60 sequence");

        const string seq80 = """
            sequenceDiagram
                autonumber
                participant U as 用户
                participant C as 客户端渲染器
                participant K as FUMO 内核
                U->>C: 提交消息
                C->>K: 发起推理
                K->>K: 选择工具
                K-->>C: 流式 token
                C-->>U: 实时排版
                Note over C,K: 渲染层能力独立于工具层
                alt 围栏类型已知
                    C->>C: 直接渲染
                else 未知类型
                    C->>C: 回退代码块
                end
            """;
        Check(MermaidDiagram.TryRender(seq80, 96, out var sq80, out var rSeq80), "ev80 sequence renders: " + rSeq80);
        var sq80Join = string.Join('\n', sq80);
        Check(!sq80Join.Contains("K-", StringComparison.Ordinal) &&
              !sq80Join.Contains("C-", StringComparison.Ordinal),
            "ev80 sequence has zero ghost K-/C- columns");
        Check(sq80Join.Contains("1. 提交消息", StringComparison.Ordinal) &&
              sq80Join.Contains("4. 流式 token", StringComparison.Ordinal) &&
              sq80Join.Contains("[alt]", StringComparison.Ordinal) &&
              sq80Join.Contains("未知类型", StringComparison.Ordinal),
            "ev80 sequence supports autonumber, self-calls, and alt/else frames");
        CheckTerminalSafe(sq80, 96, "ev80 sequence");

        // 1b. Flowchart skip-layer / back-edge collision fix (ev60) & subgraph frames (ev80)
        const string flow60 = """
            flowchart TD
                A[用户请求] --> B{需要工具?}
                B -->|是| C[调用 run_command]
                B -->|否| D[直接回复]
                C --> E{退出码 = 0?}
                E -->|是| F[读取输出并总结]
                E -->|否| G[分析 STDERR 并修正]
                G --> C
                F --> D
            """;
        Check(MermaidDiagram.TryRender(flow60, 88, out var fl60, out var rFl60), "ev60 flowchart renders: " + rFl60);
        var fl60Join = string.Join('\n', fl60);
        Check(fl60Join.Contains("调用 run_command", StringComparison.Ordinal) &&
              fl60Join.Contains("退出码 = 0?", StringComparison.Ordinal) &&
              fl60Join.Contains("读取输出并总结", StringComparison.Ordinal) &&
              fl60Join.Contains("分析 STDERR 并修正", StringComparison.Ordinal) &&
              fl60Join.Contains("直接回复", StringComparison.Ordinal),
            "ev60 flowchart renders every box label intact without edge slicing");
        CheckTerminalSafe(fl60, 88, "ev60 flowchart");

        const string flow80 = """
            flowchart LR
                subgraph Client[客户端]
                    A[用户输入] --> B{是否渲染?}
                end
                subgraph Kernel[FUMO 内核]
                    B -->|是| C[解析围栏]
                    C --> D[分发渲染器]
                    D --> E{支持?}
                    E -->|是| F([输出图形])
                    E -->|否| G([降级为文本])
                end
                F --> H[(会话历史)]
                G --> H
                style A fill:#4f46e5,color:#fff
                style F fill:#16a34a,color:#fff
                classDef warn fill:#f59e0b,color:#000
                class G warn
            """;
        Check(MermaidDiagram.TryRender(flow80, 88, out var fl80, out var rFl80), "ev80 flowchart renders: " + rFl80);
        var fl80Join = string.Join('\n', fl80);
        Check(fl80Join.Contains("客户端", StringComparison.Ordinal) &&
              fl80Join.Contains("FUMO 内核", StringComparison.Ordinal) &&
              fl80Join.Contains("会话历史", StringComparison.Ordinal) &&
              fl80Join.Contains("降级为文本", StringComparison.Ordinal) &&
              fl80Join.Contains('╭'),
            "ev80 flowchart renders subgraph titles/frames and all nodes");
        Check(!fl80Join.Contains("classDef", StringComparison.Ordinal) &&
              !fl80Join.Contains("#4f46e5", StringComparison.Ordinal),
            "ev80 flowchart strips style/classDef directives cleanly");
        CheckTerminalSafe(fl80, 88, "ev80 flowchart");

        // Also test wide horizontal LR subgraph rendering
        Check(MermaidDiagram.TryRender(flow80, 160, out var fl80Wide, out _), "ev80 flowchart wide LR renders");
        Check(string.Join('\n', fl80Wide).Contains("客户端", StringComparison.Ordinal), "ev80 wide LR includes subgraph label");
        CheckTerminalSafe(fl80Wide, 160, "ev80 flowchart wide LR");

        // State diagram back-edge & self-loop collision fix (ev80)
        const string state80 = """
            stateDiagram-v2
                [*] --> Idle
                Idle --> Planning: 收到请求
                Planning --> Executing: 计划就绪
                Executing --> Executing: 工具返回
                Executing --> Done: 全部完成
                Executing --> Failed: 连续失败
                Failed --> Planning: 修订计划
                Done --> [*]
            """;
        Check(MermaidDiagram.TryRender(state80, 88, out var st80, out var rSt80), "ev80 stateDiagram renders: " + rSt80);
        var st80Join = string.Join('\n', st80);
        Check(st80Join.Contains("Idle", StringComparison.Ordinal) &&
              st80Join.Contains("Planning", StringComparison.Ordinal) &&
              st80Join.Contains("Executing", StringComparison.Ordinal) &&
              st80Join.Contains("Failed", StringComparison.Ordinal) &&
              st80Join.Contains("Done", StringComparison.Ordinal) &&
              st80Join.Contains("修订计划", StringComparison.Ordinal) &&
              st80Join.Contains("工具返回", StringComparison.Ordinal),
            "ev80 stateDiagram preserves all state box labels and back-edge/self-loop labels intact");
        CheckTerminalSafe(st80, 88, "ev80 stateDiagram");

        // 1c. Class & ER diagrams with expressive Unicode arrows
        const string class80 = """
            classDiagram
                class Tool {
                    <<interface>>
                    +String Name
                    +Object Arguments
                    +invoke() Result
                }
                class CommandTool {
                    +String Shell
                    +Int TimeoutSeconds
                    +invoke() Result
                }
                class FileTool {
                    +String Path
                    +invoke() Result
                }
                Tool <|.. CommandTool
                Tool <|.. FileTool
                CommandTool --> Result : produces
            """;
        Check(MermaidDiagram.TryRender(class80, 88, out var cl80, out var rCl80), "ev80 classDiagram renders: " + rCl80);
        var cl80Join = string.Join('\n', cl80);
        Check(cl80Join.Contains("<<interface>>", StringComparison.Ordinal) &&
              cl80Join.Contains("◁┄┄", StringComparison.Ordinal) &&
              cl80Join.Contains("──▶", StringComparison.Ordinal) &&
              cl80Join.Contains("produces", StringComparison.Ordinal),
            "ev80 classDiagram renders stereotype and Unicode UML arrows");
        CheckTerminalSafe(cl80, 88, "ev80 classDiagram");

        const string er80 = """
            erDiagram
                SESSION ||--o{ GENERATION : contains
                GENERATION ||--o{ TOOL_CALL : records
                GENERATION ||--o{ MESSAGE : appends
                ORDER }o..|| CUSTOMER : belongs_to
                SESSION {
                    string id PK
                    datetime created_at
                }
                GENERATION {
                    int number PK
                    string approval
                }
                TOOL_CALL {
                    string name
                    int exit_code
                }
            """;
        Check(MermaidDiagram.TryRender(er80, 88, out var er80Out, out var rEr80), "ev80 erDiagram renders: " + rEr80);
        var er80Join = string.Join('\n', er80Out);
        Check(er80Join.Contains("╟──o{", StringComparison.Ordinal) &&
              er80Join.Contains("}o┄┄╢", StringComparison.Ordinal) &&
              er80Join.Contains("contains", StringComparison.Ordinal),
            "ev80 erDiagram renders Unicode crow-foot cardinality arrows");
        CheckTerminalSafe(er80Out, 88, "ev80 erDiagram");
    }

    private static void TestMermaidNewFiveTypes()
    {
        // 1. gitGraph (ev80)
        const string git80 = """
            gitGraph
                commit id: "init"
                branch feature/render
                checkout feature/render
                commit id: "md-ext"
                commit id: "mermaid"
                checkout main
                merge feature/render tag: "v1.1"
                commit id: "release"
            """;
        Check(MermaidDiagram.TryRender(git80, 80, out var gg, out var rGg), "gitGraph renders: " + rGg);
        var ggJoin = string.Join('\n', gg);
        Check(ggJoin.Contains("init", StringComparison.Ordinal) &&
              ggJoin.Contains("feature/render", StringComparison.Ordinal) &&
              ggJoin.Contains("v1.1", StringComparison.Ordinal) &&
              ggJoin.Contains("release", StringComparison.Ordinal) &&
              ggJoin.Contains('●') && ggJoin.Contains('◎'),
            "gitGraph renders commit rail, branches, merges, and tags");
        CheckTerminalSafe(gg, 80, "gitGraph");

        // 2. journey (ev80)
        const string journey80 = """
            journey
                title 用户验证渲染的体验
                section 提交
                  写消息: 5: 用户
                  等待: 4: 用户
                section 观察
                  看图表: 5: 用户
                  看公式: 4: 用户
                  看图片: 5: 用户
            """;
        Check(MermaidDiagram.TryRender(journey80, 80, out var jn, out var rJn), "journey renders: " + rJn);
        var jnJoin = string.Join('\n', jn);
        Check(jnJoin.Contains("用户验证渲染的体验", StringComparison.Ordinal) &&
              jnJoin.Contains("★★★★★", StringComparison.Ordinal) &&
              jnJoin.Contains("★★★★☆", StringComparison.Ordinal) &&
              jnJoin.Contains("[用户]", StringComparison.Ordinal) &&
              jnJoin.Contains("均值 4.5 / 5", StringComparison.Ordinal) &&
              jnJoin.Contains("4.6 / 5", StringComparison.Ordinal),
            "journey renders sectioned star scores, actors, and section summary");
        CheckTerminalSafe(jn, 80, "journey");

        // 3. quadrantChart (ev80)
        const string quad80 = """
            quadrantChart
                title 渲染优先级
                x-axis 实现成本低 --> 实现成本高
                y-axis 视觉收益低 --> 视觉收益高
                quadrant-1 优先投入
                quadrant-2 立即支持
                quadrant-3 可忽略
                quadrant-4 谨慎评估
                Mermaid: [0.3, 0.9]
                LaTeX: [0.45, 0.85]
                图片: [0.15, 0.8]
                音频视频: [0.85, 0.55]
                3D 模型: [0.9, 0.3]
            """;
        Check(MermaidDiagram.TryRender(quad80, 80, out var qc, out var rQc), "quadrantChart renders: " + rQc);
        var qcJoin = string.Join('\n', qc);
        Check(qcJoin.Contains("渲染优先级", StringComparison.Ordinal) &&
              qcJoin.Contains("优先投入", StringComparison.Ordinal) &&
              qcJoin.Contains("立即支持", StringComparison.Ordinal) &&
              qcJoin.Contains("可忽略", StringComparison.Ordinal) &&
              qcJoin.Contains("谨慎评估", StringComparison.Ordinal) &&
              qcJoin.Contains("Mermaid", StringComparison.Ordinal) &&
              qcJoin.Contains("LaTeX", StringComparison.Ordinal) &&
              qcJoin.Contains("3D 模型", StringComparison.Ordinal) &&
              qcJoin.Contains('●'),
            "quadrantChart renders 2x2 grid, quadrant titles, axes, and collision-safe points");
        CheckTerminalSafe(qc, 80, "quadrantChart");

        // 4. sankey-beta (ev80)
        const string sankey80 = """
            sankey-beta

            请求,Markdown渲染,60
            请求,Mermaid渲染,25
            请求,LaTeX渲染,10
            请求,降级文本,5
            """;
        Check(MermaidDiagram.TryRender(sankey80, 80, out var sk, out var rSk), "sankey-beta renders: " + rSk);
        var skJoin = string.Join('\n', sk);
        Check(skJoin.Contains("Markdown渲染", StringComparison.Ordinal) &&
              skJoin.Contains("60.0%", StringComparison.Ordinal) &&
              skJoin.Contains("25.0%", StringComparison.Ordinal) &&
              skJoin.Contains('█') && skJoin.Contains('▓'),
            "sankey-beta renders weighted flow bars and share percentages");
        CheckTerminalSafe(sk, 80, "sankey-beta");

        // 5. block-beta (ev80 + column spans + space)
        const string block80 = """
            block-beta
                columns 3
                a["用户消息"] b["渲染器"] c["会话历史"]
                a --> b
                b --> c
            """;
        Check(MermaidDiagram.TryRender(block80, 80, out var bk, out var rBk), "block-beta renders: " + rBk);
        var bkJoin = string.Join('\n', bk);
        Check(bkJoin.Contains("用户消息", StringComparison.Ordinal) &&
              bkJoin.Contains("渲染器", StringComparison.Ordinal) &&
              bkJoin.Contains("会话历史", StringComparison.Ordinal) &&
              bkJoin.Contains('▶'),
            "block-beta renders multi-column blocks and connecting arrows");
        CheckTerminalSafe(bk, 80, "block-beta");

        const string blockSpan = """
            block-beta
                columns 3
                hdr["Header"]:2 space
                x["Left"] y["Mid"] z["Right"]
                x --> y
            """;
        Check(MermaidDiagram.TryRender(blockSpan, 76, out var bks, out _), "block-beta with spans and space renders");
        Check(string.Join('\n', bks).Contains("Header", StringComparison.Ordinal), "block-beta span keeps header");
        CheckTerminalSafe(bks, 76, "block-beta span");
    }

    private static void TestMermaidErrors()
    {
        Check(!MermaidDiagram.TryRender("", 80, out _, out var r1) && r1.Length > 0, "empty mermaid fails cleanly");
        Check(!MermaidDiagram.TryRender("flowchart TD\nA-->B", 8, out _, out var r2) && r2.Length > 0, "narrow width fails cleanly");
        Check(!MermaidDiagram.TryRender("C4Context\n title Sys", 80, out _, out var r3) && r3.Contains("不支持", StringComparison.Ordinal),
            "unsupported mermaid type reports honest reason");
        Check(!MermaidDiagram.TryRender("quadrantChart\n title Q", 80, out _, out var rQ) && rQ.Length > 0, "empty quadrantChart fails cleanly");
        Check(!MermaidDiagram.TryRender("gantt\n title EmptyOnly", 80, out _, out var r4) && r4.Length > 0, "empty gantt fails cleanly");
        Check(!MermaidDiagram.TryRender("timeline\n title EmptyOnly", 80, out _, out var r5) && r5.Length > 0, "empty timeline fails cleanly");
        Check(!MermaidDiagram.TryRender("gitGraph\n title Empty", 80, out _, out var r6) && r6.Length > 0, "empty gitGraph fails cleanly");
        Check(!MermaidDiagram.TryRender("journey\n title Empty", 80, out _, out var r7) && r7.Length > 0, "empty journey fails cleanly");
        Check(!MermaidDiagram.TryRender("sankey-beta\n", 80, out _, out var r8) && r8.Length > 0, "empty sankey fails cleanly");
        Check(!MermaidDiagram.TryRender("block-beta\n columns 3", 80, out _, out var r9) && r9.Length > 0, "empty block-beta fails cleanly");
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

    // ───────────────────────── D3b: Vega-Lite JSON ─────────────────────────

    private static void TestVegaLiteDiagram()
    {
        const string vlEv80 = """
            { "data": { "values": [{"a":"A","b":28},{"a":"B","b":55}] },
              "mark": "bar",
              "encoding": { "x": {"field":"a","type":"nominal"}, "y": {"field":"b","type":"quantitative"} } }
            """;
        AssertDispatcherSixelAndHalfBlock("vega-lite", vlEv80, "PLOT");
        AssertDispatcherSixelAndHalfBlock("vegalite", vlEv80, "PLOT");
        AssertDispatcherSixelAndHalfBlock("plot", vlEv80, "PLOT");

        Check(FuiRichDiagramDispatcher.TryRenderTextOnly("vega-lite", vlEv80, 64, out var vlText, out _) &&
              vlText is not null &&
              string.Join('\n', vlText).Contains("28", StringComparison.Ordinal) &&
              string.Join('\n', vlText).Contains("55", StringComparison.Ordinal) &&
              string.Join('\n', vlText).Contains('█'),
            "vega-lite text fallback renders categories and bars");

        const string vlMultiSeries = """
            {
              "$schema": "https://vega.github.io/schema/vega-lite/v5.json",
              "title": "Render Latency",
              "data": {
                "values": [
                  { "step": "Parse", "ms": 4.2, "engine": "Skia" },
                  { "step": "Layout", "ms": 7.8, "engine": "Skia" },
                  { "step": "Parse", "ms": 3.1, "engine": "Text" },
                  { "step": "Layout", "ms": 2.4, "engine": "Text" }
                ]
              },
              "mark": { "type": "line" },
              "encoding": {
                "x": { "field": "step", "type": "ordinal", "title": "Stage" },
                "y": { "field": "ms", "type": "quantitative", "title": "Milliseconds" },
                "color": { "field": "engine", "type": "nominal" }
              }
            }
            """;
        AssertDispatcherSixelAndHalfBlock("vega-lite", vlMultiSeries, "PLOT");

        const string vlPie = """
            {
              "title": "Format Share",
              "data": { "values": [ {"fmt": "PNG", "cnt": 45}, {"fmt": "SVG", "cnt": 35}, {"fmt": "WAV", "cnt": 20} ] },
              "mark": "arc",
              "encoding": {
                "theta": { "field": "cnt", "type": "quantitative" },
                "color": { "field": "fmt", "type": "nominal" }
              }
            }
            """;
        AssertDispatcherSixelAndHalfBlock("vega-lite", vlPie, "PLOT");
    }

    // ───────────────────────── D3c: Graphviz DOT ─────────────────────────

    private static void TestDotDiagram()
    {
        const string dotEv80 = """
            digraph G {
                rankdir=LR;
                node [shape=box, style=rounded];
                Request -> Renderer -> Output;
                Renderer -> Fallback [style=dashed, label="未知语法"];
            }
            """;
        AssertDispatcherSixelAndHalfBlock("dot", dotEv80, "DOT");
        AssertDispatcherSixelAndHalfBlock("graphviz", dotEv80, "DOT");

        Check(DotDiagram.TryRenderText(dotEv80, 80, out var dotText, out var dotErr), "dot text fallback renders: " + dotErr);
        var dotJoin = string.Join('\n', dotText);
        Check(dotJoin.Contains("Request", StringComparison.Ordinal) &&
              dotJoin.Contains("Renderer", StringComparison.Ordinal) &&
              dotJoin.Contains("Output", StringComparison.Ordinal) &&
              dotJoin.Contains("Fallback", StringComparison.Ordinal) &&
              dotJoin.Contains("未知语法", StringComparison.Ordinal) &&
              dotJoin.Contains('┄') && dotJoin.Contains('▶'),
            "dot text fallback renders nodes, dashed edge, and CJK label");
        CheckTerminalSafe(dotText, 80, "dot text fallback");

        const string dotComplex = """
            digraph Pipeline {
                rankdir=TB;
                label="渲染管线";
                subgraph cluster_front {
                    label="Frontend";
                    A [shape=diamond, label="Valid?"];
                    B [shape=box, style="rounded,filled", fillcolor="#4f46e5", label="Render"];
                }
                C [shape=record, label="{Cache|Hit}"];
                D [shape=doublecircle, label="Done"];
                A -> B [label="yes"];
                A -> C [style=dotted, label="miss"];
                B -> D;
                C -> A [label="retry"];
            }
            """;
        AssertDispatcherSixelAndHalfBlock("dot", dotComplex, "DOT");
        var darkPng = DotDiagram.TryRenderPng(dotComplex, isDark: true, out _);
        var lightPng = DotDiagram.TryRenderPng(dotComplex, isDark: false, out _);
        Check(darkPng is { Length: > 200 } && lightPng is { Length: > 200 } && !darkPng.SequenceEqual(lightPng),
            "dot PNG renders distinct dark and light rasters");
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
        string[] supported =
        [
            "mindmap", "markmap", "plot", "chart", "vega-lite", "vegalite",
            "dot", "graphviz", "wavedrom", "relation", "network",
            "decision", "decision-tree", "venn", "upset"
        ];
        foreach (var lang in supported)
            Check(FuiRichDiagramDispatcher.IsSupportedLanguage(lang), $"dispatcher supports '{lang}'");

        Check(FuiRichDiagramDispatcher.TryRenderTextOnly("dot", "digraph G { A -> B; }", 60, out var dotTxt, out _) &&
              dotTxt is { Length: > 0 },
            "TryRenderTextOnly supports dot");
        Check(FuiRichDiagramDispatcher.TryRenderTextOnly("vega-lite",
                """{"data":{"values":[{"a":"X","b":10}]},"mark":"bar","encoding":{"x":{"field":"a"},"y":{"field":"b"}}}""",
                60, out var vlTxt, out _) && vlTxt is { Length: > 0 },
            "TryRenderTextOnly supports vega-lite");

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
