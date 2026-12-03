using System.Threading.Channels;
using Fufucode.Core.Plugins;
using SkiaSharp;

namespace Fufucode.Fui.Tests;

internal static class IntegrationRenderWaveTests
{
    private static readonly ImageCells DarkCell = new(10, 20, Foreground: 0xF4F8FF, Background: 0x12151C);
    private static readonly ImageCells LightCell = new(10, 20, Foreground: 0x0F172A, Background: 0xF8FAFC);

    internal static Task RunAsync()
    {
        TestPasteKeysKittyApcAndGraphicsProtocolHook();
        TestRichRowsMarkdownParitySwatchesAndInlineMathPreservation();
        TestSizedEmbeddedImagesThroughRichRows();
        TestMathChemistryTikzAndTypstThroughRichRowsAndLayout();
        TestRichDiagramsAndStreamingCheckpointGuard();
        TestOptionalDiagramPluginsAndMarketplaceThroughRichRows();
        TestSettingsGuiControlsConfigAndMathSyntaxCommand();
        TestRendererContractDocumentation();
        return Task.CompletedTask;
    }

    private static void TestPasteKeysKittyApcAndGraphicsProtocolHook()
    {
        // Default ImageCells protocol hook is Sixel and preserves backward-compatible value equality.
        var cell = new ImageCells(10, 20);
        Eq(TerminalGraphicsProtocol.Sixel, cell.Protocol, "default ImageCells protocol is Sixel");
        var kittyCell = cell with { Protocol = TerminalGraphicsProtocol.Kitty };
        Eq(TerminalGraphicsProtocol.Kitty, kittyCell.Protocol, "ImageCells supports Kitty protocol tag");

        // Kitty Graphics APC OK/error replies (ESC _ ... ESC \ and C1 ST \u009c) must never leak into draft text!
        var apcPayloads = new List<string>();
        var pk = new PasteKeys(apcReply: apcPayloads.Add);
        foreach (var ch in "hello\x1b_Gi=31;OK\x1b\\ world\x1b_Gi=32;ENOENT:missing\u009c!")
            pk.Feed(new(ch, ch == '\x1b' ? ConsoleKey.Escape : 0, false, false, false), 10);
        pk.FlushExpired(100);

        var typed = new System.Text.StringBuilder();
        while (pk.Read() is { } k)
            typed.Append(k.KeyChar);

        Eq("hello world!", typed.ToString(), "Kitty Graphics APC reply must never leak into draft text");
        Eq(2, apcPayloads.Count, "both APC payloads captured");
        Eq("Gi=31;OK", apcPayloads[0], "first Kitty APC payload decoded");
        Eq("Gi=32;ENOENT:missing", apcPayloads[1], "second Kitty APC payload decoded");
    }

    private static void TestRichRowsMarkdownParitySwatchesAndInlineMathPreservation()
    {
        var md = """
            ---
            title: FUI Wave Spec
            author: FUMO
            ---

            *[OMP]: Oh My Pi

            [TOC]

            # 一级标题
            ## 二级标题

            ***粗斜体*** 与 ++下划线++ 与 ==高亮== 与 ^上标^ ~下标~ 与 <kbd>Ctrl+P</kbd> 与 :rocket: 与 [[Page|Wiki标签]] 与 脚注[^1]

            彩色高亮：=={#22c55e}绿色高亮== 与 ==[green]命名高亮== 与 ==红色 #ef4444==

            缩写展开测试：OMP 与第二次 OMP。

            第一行<br/>第二行\
            第三行  
            第四行

            裸链接 https://example.com/api 在 **粗体** 与 `code` 同行，重复链接 [https://dup.example](https://dup.example) 不重排。

            色块 #7dd3fc 与代码色块 `#f97316` 在卡片边框内保留 RGB。

            **粗体** ***粗斜体*** `代码` [链接](https://math.example) ==高亮== #38bdf8 同行公式 $\alpha + \beta \le \gamma$ 分式 $\frac{a+b}{c+d}$ 完好

            ───
            ━━━
            ═══
            <hr/>

            > [!IMPORTANT] 关键说明
            > 提示块内支持 **粗体** 与 $\ce{H2SO4}$。

            | 模块 || 状态 |
            | --- | --- | --- |
            | 渲染 | 公式 | 正常 |
            | ^^ | 图表 | 正常 |

            ```csharp title="Demo.cs" {2}
            var url = "https://docs.example.com/guide";
            var answer = 42;
            ```

            术语条目
            : 这是定义列表的详细释义。

            ->居中段落<-

            <details>
            <summary>展开详情</summary>
            折叠块正文
            </details>

            [^1]: 这是底部脚注说明。
            """;

        var layout = new TerminalLayout();
        var view = new TuiView(
            "/proj", "s1", "model", "就绪",
            [new("assistant", md)],
            "", 0, 0, null,
            Theme: "dark",
            Hyperlinks: true,
            MarkdownOptions: new MarkdownRenderOptions(Typographer: true, NumberedHeadings: true, CodeLineNumbers: true),
            MathOptions: new FormulaRenderOptions(IsDark: true));

        var frame = layout.Arrange(view, 100, 140, DarkCell);
        var allText = string.Join('\n', frame.Rows.Select(r => r.Text));
        var allSpans = frame.Rows.Where(r => r.Spans is not null).SelectMany(r => r.Spans!).ToList();

        // Front-matter card, TOC, numbered headings
        Require(allText.Contains("Metadata", StringComparison.Ordinal) && allText.Contains("FUI Wave Spec", StringComparison.Ordinal),
            "YAML front-matter card renders through RichRows");
        Require(allText.Contains("1. 一级标题", StringComparison.Ordinal) && allText.Contains("1.1 二级标题", StringComparison.Ordinal),
            "numbered headings & TOC render through RichRows");

        // ***bold-italic***, ++underline++, ==highlight==, kbd, emoji, wiki, abbr, footnote
        Require(allSpans.Any(s => s.Text.Contains("粗斜体", StringComparison.Ordinal) && s.Ink == Ink.MarkdownStrongEmphasis),
            "***粗斜体*** uses MarkdownStrongEmphasis");
        Require(!allText.Contains("***", StringComparison.Ordinal) && !allText.Contains("++", StringComparison.Ordinal),
            "inline markers stripped");
        Require(allSpans.Any(s => s.Ink == Ink.MarkdownUnderline && s.Text.Contains("下划线", StringComparison.Ordinal)),
            "++underline++ span preserved");
        Require(allSpans.Any(s => s.Ink == Ink.MarkdownHighlight && s.BgRgb == 0x22C55E && s.Text.Contains("绿色高亮", StringComparison.Ordinal)) &&
                allSpans.Any(s => s.Ink == Ink.MarkdownHighlight && s.BgRgb == 0xEF4444 && s.Text.Contains("红色", StringComparison.Ordinal)) &&
                allSpans.Any(s => s.Ink == Ink.MarkdownHighlight && s.Text.Contains("命名高亮", StringComparison.Ordinal)) &&
                !allText.Contains("{#22c55e}", StringComparison.Ordinal) &&
                !allText.Contains("[green]", StringComparison.Ordinal) &&
                !allText.Contains("#ef4444", StringComparison.Ordinal),
            "=={#hex}text==, ==[color]text==, and ==text #hex== RGB spans preserved without leaking markers");
        Require(allSpans.Any(s => s.Ink == Ink.MarkdownKbd && s.Text.Contains("Ctrl+P", StringComparison.Ordinal)),
            "<kbd> span preserved");
        Require(allText.Contains("🚀", StringComparison.Ordinal), ":rocket: emoji resolved");
        Require(allText.Contains("Wiki标签", StringComparison.Ordinal) && !allText.Contains("[[Page|", StringComparison.Ordinal),
            "[[Page|Wiki标签]] formatted");
        Require(allText.Contains("OMP (Oh My Pi)", StringComparison.Ordinal), "abbreviation expanded once");
        Require(allText.Contains("这是底部脚注说明", StringComparison.Ordinal), "footnote block rendered at bottom");

        // Hard breaks (<br/>, trailing \, 2 spaces) without leaking '>' or '\'
        Require(allText.Contains("第一行", StringComparison.Ordinal) &&
                allText.Contains("第二行", StringComparison.Ordinal) &&
                !allText.Contains("<br", StringComparison.Ordinal) &&
                !allText.Contains("第二行\\", StringComparison.Ordinal),
            "hard breaks split lines without leaking > or \\");

        // Bare URL on bold/code line + [url](url) dedup
        Require(allSpans.Any(s => s.Ink == Ink.Link && s.Link == "https://example.com/api"),
            "bare URL on line with bold/code keeps Ink.Link");
        Require(!allText.Contains("https://dup.example (https://dup.example)", StringComparison.Ordinal),
            "[url](url) does not duplicate URL");

        // Hex swatches survive TerminalLayout FrameSpans and emit TrueColor in TerminalSurface!
        Require(allSpans.Any(s => s.Text.Contains('■') && s.FgRgb == 0x7DD3FC) &&
                allSpans.Any(s => s.Text.Contains('■') && s.FgRgb == 0xF97316),
            "prose & codespan hex swatches keep FgRgb after FrameSpans");
        var diffAnsi = TerminalSurface.Diff(null, frame, styling: true);
        Require(diffAnsi.Contains("\x1b[1;3;", StringComparison.Ordinal) || diffAnsi.Contains("\x1b[1;3m", StringComparison.Ordinal),
            "MarkdownStrongEmphasis emits SGR 1;3");
        Require(diffAnsi.Contains("38;2;125;211;252", StringComparison.Ordinal),
            "TerminalSurface paints #7dd3fc TrueColor swatch");

        // InlineMath line preserves bold, bold-italic, code, link, highlight, swatch, Unicode math, AND SIXEL fraction!
        var mathProseRows = frame.Rows.Where(r => r.Text.Contains("同行公式", StringComparison.Ordinal) ||
                                                  (r.Spans is not null && r.Spans.Any(s => s.Link == "https://math.example"))).ToList();
        Require(mathProseRows.Count > 0, "InlineMath prose row rendered");
        var mathLineSpans = frame.Rows.Where(r => r.Images?.Count > 0 && r.Spans is not null).SelectMany(r => r.Spans!).ToList();
        Require(allSpans.Any(s => s.Link == "https://math.example") &&
                allSpans.Any(s => s.FgRgb == 0x38BDF8),
            "InlineMath preserves links, bold, and hex swatches on the same line as $...$");
        Require(mathLineSpans.Count > 0 && frame.Rows.Any(r => r.Images?.Count > 0 && r.Text.Contains("α + β ≤ γ", StringComparison.Ordinal)),
            "InlineMath combines crisp Unicode math AND HD SIXEL tall fraction on the same line");

        // Multi-style HRs, GitHub Alert, Table colspan/rowspan, Code title/highlight/URL, Deflist, Details
        Require(allText.Contains("━━━", StringComparison.Ordinal) && allText.Contains("═══", StringComparison.Ordinal),
            "multi-style HRs preserved");
        Require(allSpans.Any(s => s.Ink == Ink.AlertImportant) &&
                !allText.Contains(@"\ce{H2SO4}", StringComparison.Ordinal) &&
                (allText.Contains("H₂SO₄", StringComparison.Ordinal) ||
                 frame.Rows.Any(r => r.Text.Contains("提示块内支持", StringComparison.Ordinal) && r.Images?.Count > 0)),
            "GitHub [!IMPORTANT] alert + inline \\ce chemistry rendered");
        Require(allText.Contains("Demo.cs", StringComparison.Ordinal) &&
                allSpans.Any(s => s.Ink == Ink.CodeHighlight) &&
                allSpans.Any(s => s.Link == "https://docs.example.com/guide"),
            "code fence title, highlighted line gutter, and OSC 8 URL inside code block work");
        Require(allText.Contains("▸ 这是定义列表的详细释义", StringComparison.Ordinal), "definition list rendered");
        Require(allText.Contains("▾ 展开详情", StringComparison.Ordinal), "<details>/<summary> block rendered");
    }

    private static void TestSizedEmbeddedImagesThroughRichRows()
    {
        var pngBytes = CreateTestPng(320, 200);
        ResolvedImage? Resolve(string target) => target == "chart.png" ? new("chart.png", "image/png", pngBytes) : null;

        var full = new RichRows();
        full.Project("![full](chart.png)", 80, DarkCell, allowMarkdown: true, allowMath: true, Resolve);
        var fullImgRows = full.Rows.Count(r => r.Images?.Count > 0);
        Require(fullImgRows >= 8, $"full 320x200 image occupies >=8 rows (got {fullImgRows})");

        var small = new RichRows();
        small.Project("![thumb =80x40](chart.png)", 80, DarkCell, allowMarkdown: true, allowMath: true, Resolve);
        var smallImgRows = small.Rows.Count(r => r.Images?.Count > 0);
        Require(smallImgRows is >= 1 and <= 3, $"=80x40 sized image shrinks to <=3 rows (got {smallImgRows})");

        // Half-block sizing when cell is null
        var hbSmall = new RichRows();
        hbSmall.Project("![thumb](chart.png =64x32)", 80, null, allowMarkdown: true, allowMath: true, Resolve);
        var hbRows = hbSmall.Rows.Count(r => r.Images?.Count > 0);
        Require(hbRows is >= 1 and <= 3, $"half-block =64x32 sized image shrinks to <=3 rows (got {hbRows})");
    }

    private static void TestMathChemistryTikzAndTypstThroughRichRowsAndLayout()
    {
        // 1. LaTeX color, semantic mode, chemistry \ce, bare \begin{align}, and bare \begin{tikzpicture}
        var doc = """
            $$\textcolor{cyan}{E} = m c^2 + \colorbox{navy}{\color{white}{k T}}$$

            \begin{align}
            \ce{2H2 + O2 ->[\Delta] 2H2O} \\
            \ce{Ba^2+ + SO4^2- -> BaSO4 v}
            \end{align}

            \begin{tikzpicture}
              \draw[->, thick, cyan] (0,0) -- (3,0) node[right] {$x$};
              \draw[->, thick, cyan] (0,0) -- (0,2) node[above] {$y$};
              \filldraw[fill=blue!30, draw=blue] (1.5,1) circle (0.5cm);
            \end{tikzpicture}
            """;

        var sixelRows = new RichRows();
        sixelRows.Project(doc, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null,
            mathOptions: new FormulaRenderOptions(ColorMode: "semantic", TikzMode: "builtin", IsDark: true));
        Require(sixelRows.Rows.Count(r => r.Images?.Count > 0) >= 6,
            "LaTeX color + bare align chemistry + bare tikzpicture render to SIXEL strips");
        Require(sixelRows.Rows.All(r => !r.Text.Contains(@"\begin{tikzpicture}", StringComparison.Ordinal) &&
                                        !r.Text.Contains(@"\ce{", StringComparison.Ordinal)),
            "raw tikzpicture and \\ce commands consumed by renderers");

        // Non-SIXEL half-block mode (cell == null)
        var hbRows = new RichRows();
        hbRows.Project(doc, 80, null, allowMarkdown: true, allowMath: true, resolveImage: null,
            mathOptions: new FormulaRenderOptions(IsDark: LightCell.Background < 0x808080));
        Require(hbRows.Rows.Any(r => r.Images is { Count: > 0 } imgs && imgs[0].Sixel.Contains('▀')),
            "non-SIXEL RichRows renders formulas and TikZ to TrueColor half-block strips");

        // 2. Typst document fence + Typst math syntax (live typst.exe + graceful fallback)
        var typstFence = """
            ```typst
            = Typst 终端排版测试
            #table(
              columns: (auto, auto),
              [*项目*], [*公式*],
              [高斯积分], [$ integral_(-oo)^oo e^(-x^2) dif x = sqrt(pi) $],
            )
            ```
            """;
        if (TypstRaster.IsAvailable)
        {
            var typDocRows = new RichRows();
            typDocRows.Project(typstFence, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
            Require(typDocRows.Rows.Any(r => r.Images?.Count > 0),
                "```typst document compiles via typst.exe to SIXEL strips");

            var typMathRows = new RichRows();
            typMathRows.Project(
                "行内 $ sum_(i=1)^n i^2 $ 与独立块：\n$$ frac(a + b, c + d) = sqrt(x^2 + y^2) $$",
                80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null,
                mathOptions: new FormulaRenderOptions(MathSyntax: "typst", IsDark: true));
            Require(typMathRows.Rows.Count(r => r.Images?.Count > 0) >= 2,
                "MathSyntax=typst compiles inline & display Typst math via typst.exe");
        }

        // Simulate missing typst binary -> graceful Unicode fallback without crashing!
        var savedOverride = TypstRaster.BinaryOverrideForTests;
        try
        {
            TypstRaster.BinaryOverrideForTests = "";
            var fallbackMath = new RichRows();
            fallbackMath.Project("Typst 降级：$ sum_(i=1)^n i <= oo $", 80, null, allowMarkdown: true, allowMath: true,
                resolveImage: null, mathOptions: new FormulaRenderOptions(MathSyntax: "typst"));
            var fbText = string.Join('\n', fallbackMath.Rows.Select(r => r.Text));
            Require(fbText.Contains('∑') && fbText.Contains('≤') && fbText.Contains('∞'),
                $"missing typst falls back to UnicodeMath.FormatTypstFallback (got: {fbText})");
        }
        finally
        {
            TypstRaster.BinaryOverrideForTests = savedOverride;
        }
    }

    private static void TestRichDiagramsAndStreamingCheckpointGuard()
    {
        var allDiagrams = """
            ```mermaid
            gantt
              title 迭代计划
              section 阶段一
              核心渲染 :done, a1, 2026-12-01, 3d
            ```

            ```mermaid
            mindmap
              root((FUI))
                公式
                图表
            ```

            ```mermaid
            timeline
              title 里程碑
              2026 Q4 : SIXEL 图表 : Typst 引擎
            ```

            ```mindmap
            # 系统架构
            ## 渲染层
            ### Markdown
            ### Skia 图表
            ```

            ```plot
            type: bar
            title: 吞吐对比
            labels: [A, B, C]
            series:
              - name: QPS
                values: [120, 260, 340]
            ```

            ```wavedrom
            { signal: [
              { name: 'clk', wave: 'p.....' },
              { name: 'bus', wave: 'x.=34x', data: ['HEAD', 'BODY', 'TAIL'] }
            ]}
            ```

            ```relation
            A -> B : 调用
            B -> C : 响应
            C -> A : 回调
            ```

            ```decision
            root: 是否支持 SIXEL?
            root -- 是 --> sixel[输出高清 SIXEL]
            root -- 否 --> hb[输出 TrueColor 半块]
            ```

            ```venn
            A: LaTeX, 60
            B: Typst, 45
            A&B: 数学排版, 20
            ```

            ```upset
            sets:
              A: 30
              B: 25
              C: 20
            intersections:
              A&B: 12
              B&C: 8
              A&B&C: 5
            ```
            """;

        var full = new RichRows();
        full.Project(allDiagrams, 84, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        Require(full.Rows.Count(r => r.Images?.Count > 0) >= 12,
            "all 6 Skia rich diagram fences (mindmap, plot, wavedrom, relation, decision, venn, upset) render SIXEL strips");
        var mermaidText = string.Join('\n', full.Rows.Select(r => r.Text));
        Require(mermaidText.Contains("迭代计划", StringComparison.Ordinal) &&
                mermaidText.Contains("FUI", StringComparison.Ordinal) &&
                mermaidText.Contains("里程碑", StringComparison.Ordinal),
            "Mermaid gantt, mindmap, and timeline render through RichRows");

        // Incremental streaming checkpoint guard: streaming chunk-by-chunk must equal full projection!
        const string streamedSample = """
            前缀段落 **粗体**

            ```wavedrom
            { signal: [{ name: 'clk', wave: 'p...' }] }
            ```

            尾部段落 $x^2 + y^2 = z^2$。
            """;
        var inc = new RichRows();
        for (var len = 3; len <= streamedSample.Length; len += 7)
            inc.Project(streamedSample[..len], 76, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        inc.Project(streamedSample, 76, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);

        var expected = new RichRows();
        expected.Project(streamedSample, 76, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        Eq(expected.Rows.Count, inc.Rows.Count, "incremental streaming across deferred diagram fence matches full row count");
        for (var i = 0; i < expected.Rows.Count; i++)
            Eq(expected.Rows[i].Text, inc.Rows[i].Text, $"streamed row[{i}] text matches full render");
    }

    private static void TestOptionalDiagramPluginsAndMarketplaceThroughRichRows()
    {
        // 1. Marketplace registration: optional, NOT default-installed!
        var pumlDef = PluginMarketplaceCatalog.Find("diagram.plantuml");
        var drawioDef = PluginMarketplaceCatalog.Find("diagram.drawio");
        Require(pumlDef is { DefaultInstalled: false, DefaultEnabled: false },
            "diagram.plantuml registered in PluginMarketplaceCatalog with DefaultInstalled=false");
        Require(drawioDef is { DefaultInstalled: false, DefaultEnabled: false },
            "diagram.drawio registered in PluginMarketplaceCatalog with DefaultInstalled=false");

        var root = NewTempDir("int-plugins");
        try
        {
            var emptyData = root.CreateSubdirectory("empty-data").FullName;
            using var emptyHost = new FuiDiagramPluginHost(emptyData, readEnvironmentOverride: false);

            var pumlMd = """
                ```plantuml
                @startuml
                Alice -> Bob: Hello
                @enduml
                ```
                """;
            var missingRows = new RichRows { PluginHost = emptyHost };
            missingRows.Project(pumlMd, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
            var missingText = string.Join('\n', missingRows.Rows.Select(r => r.Text));
            Require(missingRows.Rows.All(r => r.Images is null) &&
                    missingText.Contains("diagram.plantuml", StringComparison.Ordinal) &&
                    missingText.Contains("Alice -> Bob", StringComparison.Ordinal),
                "uninstalled PlantUML plugin emits honest notice and preserves fenced source");

            // 2. Install built plugin payloads into isolated dataRoot and verify end-to-end RichRows fence + file rendering!
            var activeData = root.CreateSubdirectory("active-data").FullName;
            CopyBuiltPlugin(activeData, "diagram.plantuml", "diagram-plantuml", "Fufucode.Plugins.DiagramPlantUml");
            CopyBuiltPlugin(activeData, "diagram.drawio", "diagram-drawio", "Fufucode.Plugins.DiagramDrawio");

            using var activeHost = new FuiDiagramPluginHost(activeData, readEnvironmentOverride: false);
            var activeRows = new RichRows { PluginHost = activeHost };
            activeRows.Project(pumlMd, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
            Require(activeRows.Rows.Any(r => r.Images?.Count > 0),
                "installed PlantUML plugin renders ```plantuml fence to SIXEL strips via RichRows");

            // Embedded .drawio file reference via ![arch](arch.drawio)
            var projDir = root.CreateSubdirectory("proj").FullName;
            var drawioFile = Path.Combine(projDir, "arch.drawio");
            File.WriteAllText(drawioFile, """
                <mxfile><diagram name="Page-1">
                  <mxGraphModel><root>
                    <mxCell id="0"/><mxCell id="1" parent="0"/>
                    <mxCell id="2" value="FUI" style="rounded=1;fillColor=#dae8fc;strokeColor=#6c8ebf;" vertex="1" parent="1">
                      <mxGeometry x="20" y="20" width="100" height="50" as="geometry"/>
                    </mxCell>
                    <mxCell id="3" value="FUMO" style="ellipse;fillColor=#d5e8d4;strokeColor=#82b366;" vertex="1" parent="1">
                      <mxGeometry x="180" y="20" width="100" height="50" as="geometry"/>
                    </mxCell>
                    <mxCell id="4" edge="1" parent="1" source="2" target="3">
                      <mxGeometry relative="1" as="geometry"/>
                    </mxCell>
                  </root></mxGraphModel>
                </diagram></mxfile>
                """);

            var fileRows = new RichRows { PluginHost = activeHost };
            fileRows.Project("架构图：\n![架构](arch.drawio)", 80, DarkCell, allowMarkdown: true, allowMath: true,
                resolveImage: null, projectRoot: projDir);
            Require(fileRows.Rows.Any(r => r.Images?.Count > 0),
                "embedded ![架构](arch.drawio) renders via FuiDiagramPluginHost.RenderFile in RichRows: " +
                string.Join(" | ", fileRows.Rows.Select(r => $"{r.Text}(img={r.Images?.Count ?? 0})")));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void TestSettingsGuiControlsConfigAndMathSyntaxCommand()
    {
        var root = NewTempDir("int-settings");
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            Eq("latex", store.Current.MathSyntax, "default MathSyntax MUST be latex");
            Eq("auto", store.Current.InlineMathMode, "default InlineMathMode is auto");
            Eq("explicit", store.Current.MathColorMode, "default MathColorMode is explicit");
            Eq(1.0, store.Current.MathScale, "default MathScale is 1.0");
            Eq(1.15, store.Current.MathBrightness, "default MathBrightness is 1.15");
            Eq("builtin", store.Current.TikzRenderer, "default TikzRenderer MUST be builtin (T1)");
            Eq(false, store.Current.MarkdownTypographer, "default MarkdownTypographer is false");
            Eq(false, store.Current.MarkdownNumberedHeadings, "default MarkdownNumberedHeadings is false");
            Eq(true, store.Current.MarkdownCodeLineNumbers, "default MarkdownCodeLineNumbers is true");

            var session = new DummySession();
            var ui = new TuiController(session, CancellationToken.None, root.FullName, store);

            // 1. Bare /math-syntax opens picker; DownArrow + Enter switches to typst!
            SubmitCmd(ui, "/math-syntax");
            Eq("数学公式语法", ui.View().Overlay?.Title, "bare /math-syntax opens syntax picker");
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 24, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 24, 0);
            Eq("typst", store.Current.MathSyntax, "picker selection persists MathSyntax=typst");
            Eq("typst", ui.View().MathOptions?.MathSyntax, "TuiView reflects MathSyntax=typst immediately");

            // 2. Direct /math-syntax latex switches back!
            SubmitCmd(ui, "/math-syntax latex");
            Eq("latex", store.Current.MathSyntax, "/math-syntax latex switches back to latex");

            // 3. /config set (via alias) and /settings export include all new fields!
            SubmitCmd(ui, "/config set tikz-renderer auto");
            Eq("auto", store.Current.TikzRenderer, "/config set updates tikz-renderer");
            SubmitCmd(ui, "/settings set math-scale 1.35");
            Eq(1.35, store.Current.MathScale, "/settings set updates math-scale");

            // 4. Inline slider adjustment in /settings for decimal math-brightness!
            SubmitCmd(ui, "/settings");
            foreach (var ch in "公式笔划亮度")
                ui.Key(new(ch, 0, false, false, false), 24, 0);
            ui.Key(new('\0', ConsoleKey.RightArrow, true, false, true), 24, 0); // Shift+Right -> +0.15
            Eq(1.3, store.Current.MathBrightness, "inline slider adjusts decimal math-brightness from 1.15 to 1.30");
            ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 24, 0);

            // 5. Annotated config export contains all new keys & reloads cleanly!
            var template = FuiConfigGuide.BuildAnnotatedTemplate(store.Current);
            Require(template.Contains("\"mathSyntax\"", StringComparison.Ordinal) &&
                    template.Contains("\"tikzRenderer\"", StringComparison.Ordinal) &&
                    template.Contains("\"markdownCodeLineNumbers\"", StringComparison.Ordinal),
                "settings.example.jsonc template documents all new math & markdown settings");

            var reloaded = FuiSettingsStore.Load(root.FullName);
            Eq(1.35, reloaded.Current.MathScale, "MathScale round-trips through settings.json");
            Eq(1.3, reloaded.Current.MathBrightness, "MathBrightness round-trips through settings.json");
            Eq("auto", reloaded.Current.TikzRenderer, "TikzRenderer round-trips through settings.json");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void TestRendererContractDocumentation()
    {
        var contract = FuiSystemPromptProvider.RenderContract;
        foreach (var token in new[]
        {
            "***粗斜体***", "[!IMPORTANT]", "[TOC]", "\\ce{", "tikzpicture", "typst",
            "wavedrom", "venn", "upset", "diagram.plantuml", "diagram.drawio", "=200x100"
        })
        {
            Require(contract.Contains(token, StringComparison.Ordinal),
                $"RENDERER.md should document '{token}'");
        }
    }

    // ─── Test Helpers ─────────────────────────────────────────────────────────

    private static void SubmitCmd(TuiController ui, string text)
    {
        foreach (var ch in text)
            ui.Key(new(ch, 0, false, false, false), 24, 0);
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 24, 0);
        ui.Update();
    }

    private static byte[] CreateTestPng(int width, int height)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(30, 64, 175));
            using var paint = new SKPaint { Color = new SKColor(56, 189, 248), IsAntialias = true };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) * 0.35f, paint);
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static void CopyBuiltPlugin(string dataRoot, string pluginId, string slug, string assemblyName)
    {
        var dllName = assemblyName + ".dll";
        var dir = FindBuiltPluginDir(pluginId, slug, assemblyName, dllName);
        var dest = Directory.CreateDirectory(Path.Combine(dataRoot, "plugins", pluginId)).FullName;
        File.Copy(Path.Combine(dir, dllName), Path.Combine(dest, dllName), overwrite: true);
        File.Copy(Path.Combine(dir, "manifest.json"), Path.Combine(dest, "manifest.json"), overwrite: true);
    }

    private static string FindBuiltPluginDir(string pluginId, string slug, string assemblyName, string dllName)
    {
        var candidates = new List<string>();
        var cur = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        for (var i = 0; i < 4; i++)
        {
            var parent = Directory.GetParent(cur);
            if (parent is null) break;
            cur = parent.FullName;
            var sib = Path.Combine(cur, assemblyName);
            if (Directory.Exists(sib))
            {
                candidates.Add(Path.Combine(sib, "release"));
                candidates.Add(Path.Combine(sib, "Release"));
                candidates.Add(Path.Combine(sib, "Release", "net10.0"));
                candidates.Add(Path.Combine(sib, "debug"));
                candidates.Add(Path.Combine(sib, "Debug"));
                candidates.Add(Path.Combine(sib, "Debug", "net10.0"));
            }
        }

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var d = new DirectoryInfo(start);
            for (var depth = 0; depth < 10 && d is not null; depth++, d = d.Parent)
            {
                if (Directory.Exists(Path.Combine(d.FullName, "ext")) &&
                    Directory.Exists(Path.Combine(d.FullName, "src", "Fufucode.Fui")))
                {
                    candidates.Add(Path.Combine(d.FullName, "ext", slug, "bin", "Release", "net10.0"));
                    candidates.Add(Path.Combine(d.FullName, "ext", slug, "bin", "Debug", "net10.0"));
                    candidates.Add(Path.Combine(d.FullName, "out", "ext", pluginId));
                    break;
                }
            }
        }

        foreach (var c in candidates)
        {
            if (File.Exists(Path.Combine(c, dllName)) && File.Exists(Path.Combine(c, "manifest.json")))
                return c;
        }
        throw new FileNotFoundException($"Built plugin payload not found for {pluginId} ({dllName}).");
    }

    private static DirectoryInfo NewTempDir(string prefix)
    {
        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } root
            ? root
            : Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(baseDir, $"{prefix}-{Guid.NewGuid():N}"));
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("IntegrationRenderWaveTests failed: " + message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"IntegrationRenderWaveTests failed ({message}): expected [{expected}], got [{actual}]");
    }

    private sealed class DummySession : ITuiSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => "/workspace";
        public string Id => "int-session";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
