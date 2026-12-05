using System.Buffers.Binary;
using System.Threading.Channels;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;
using SkiaSharp;

namespace Fufucode.Fui.Tests;

internal static class IntegrationRenderWaveTests
{
    private static readonly ImageCells DarkCell = new(10, 20, Foreground: 0xF4F8FF, Background: 0x12151C);
    private static readonly ImageCells LightCell = new(10, 20, Foreground: 0x0F172A, Background: 0xF8FAFC);

    internal static async Task RunAsync()
    {
        TestPasteKeysKittyApcAndGraphicsProtocolHook();
        TestRichRowsMarkdownParitySwatchesAndInlineMathPreservation();
        TestSizedEmbeddedImagesThroughRichRows();
        TestMathChemistryTikzAndTypstThroughRichRowsAndLayout();
        TestRichDiagramsAndStreamingCheckpointGuard();
        TestOptionalDiagramPluginsAndMarketplaceThroughRichRows();
        TestSettingsGuiControlsConfigAndMathSyntaxCommand();
        TestRendererContractDocumentation();
        await TestBuiltinRichRenderingSkillDiscoveryAndPrefixParityAsync();
        TestRound2MarkdownListsTableMathDetailsKatexAndAudio();
        TestPerFenceFormulaSizingThroughRichRows();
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
            CopyBuiltPlugin(activeData, "diagram.plantuml", "diagram-plantuml", "Fufucode.Extensions.DiagramPlantUml");
            CopyBuiltPlugin(activeData, "diagram.drawio", "diagram-drawio", "Fufucode.Extensions.DiagramDrawio");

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

            // 6. /math-size commands, presets, +/- stepping, alias /math-scale, picker (including custom), and 0.4-2.5 slider!
            SubmitCmd(ui, "/math-size sm");
            Eq(0.8, store.Current.MathScale, "/math-size sm sets 0.8");
            Eq(0.8f, ui.View().MathOptions?.Scale, "TuiView.MathOptions.Scale reflects 0.8");

            SubmitCmd(ui, "/math-size 75%");
            Eq(0.75, store.Current.MathScale, "/math-size 75% sets 0.75");
            Eq(0.75f, ui.View().MathOptions?.Scale, "TuiView.MathOptions.Scale reflects 0.75");

            SubmitCmd(ui, "/math-size -");
            Eq(0.65, store.Current.MathScale, "/math-size - steps down by 0.10 to 0.65");
            SubmitCmd(ui, "/math-size +");
            Eq(0.75, store.Current.MathScale, "/math-size + steps back up by 0.10 to 0.75");

            SubmitCmd(ui, "/math-scale 0.55x");
            Eq(0.55, store.Current.MathScale, "/math-scale alias sets 0.55");
            Eq(0.55f, ui.View().MathOptions?.Scale, "TuiView.MathOptions.Scale reflects 0.55");

            SubmitCmd(ui, "/math-size reset");
            Eq(1.0, store.Current.MathScale, "/math-size reset restores 1.0");

            // Bare /math-size opens picker with presets + custom
            SubmitCmd(ui, "/math-size");
            Eq("数学公式渲染大小", ui.View().Overlay?.Title, "bare /math-size opens size picker");
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 24, 0); // 1 -> 1.2
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 24, 0);
            Eq(1.2, store.Current.MathScale, "math-size picker preset applies 1.2");
            Eq(1.2f, ui.View().MathOptions?.Scale, "TuiView.MathOptions.Scale reflects 1.2 from picker");

            // Choosing "custom" in /math-size picker opens inline editor -> typing 0.6x updates scale
            SubmitCmd(ui, "/math-size");
            for (var step = 0; step < 3; step++) // move from 1.2 -> 1.5 -> custom (and DownArrow clamps at custom if needed)
                ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 24, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 24, 0);
            ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 24, 0); // clear? Let's select all or backspace existing "1.2"
            ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 24, 0);
            ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 24, 0);
            ui.Key(new('\0', ConsoleKey.Backspace, false, false, false), 24, 0);
            foreach (var ch in "0.65x")
                ui.Key(new(ch, 0, false, false, false), 24, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 24, 0);
            Eq(0.65, store.Current.MathScale, "custom option in math-size picker applies 0.65x");
            ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 24, 0);

            // /settings 0.4-2.5 slider can step all the way down to 0.4 and up to 2.5
            SubmitCmd(ui, "/settings");
            foreach (var ch in "公式缩放倍率")
                ui.Key(new(ch, 0, false, false, false), 24, 0);
            ui.Key(new('\0', ConsoleKey.LeftArrow, true, false, false), 24, 0); // Shift+Left -> 0.65 - 0.2 = 0.45
            Eq(0.45, store.Current.MathScale, "settings slider coarse step reaches 0.45");
            ui.Key(new('\0', ConsoleKey.LeftArrow, true, false, false), 24, 0); // Shift+Left -> clamped to 0.40
            Eq(0.4, store.Current.MathScale, "settings slider reaches minimum 0.4");
            Eq(0.4f, ui.View().MathOptions?.Scale, "TuiView reflects minimum 0.4 immediately");
            ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 24, 0);
            SubmitCmd(ui, "/settings set math-scale 2.5");
            Eq(2.5, store.Current.MathScale, "/settings set accepts maximum 2.5");
            Eq(2.5f, ui.View().MathOptions?.Scale, "TuiView reflects maximum 2.5 immediately");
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
            "wavedrom", "venn", "upset", "diagram.plantuml", "diagram.drawio", "=200x100",
            "gitGraph", "journey", "quadrantChart", "sankey-beta", "block-beta",
            "vega-lite", "dot", "katex", "<audio", "/math-size", @"\scalebox"
        })
        {
            Require(contract.Contains(token, StringComparison.Ordinal),
                $"RENDERER.md should document '{token}'");
        }
    }

    private static async Task TestBuiltinRichRenderingSkillDiscoveryAndPrefixParityAsync()
    {
        var root = NewTempDir("int-skill");
        try
        {
            var proj = root.CreateSubdirectory("proj").FullName;
            var home = root.CreateSubdirectory("home").FullName;

            var discovered = SkillRegistry.Discover(proj, home);
            Require(discovered.TryGet("fumo-plugin-author", out _),
                "SkillRegistry discovers built-in fumo-plugin-author");
            Require(discovered.TryGet("rich-rendering", out var richSkill),
                "SkillRegistry discovers built-in rich-rendering skill");
            Require(!richSkill.DisableModelInvocation &&
                    richSkill.Description.Length > 0 &&
                    !richSkill.Description.Contains('\n'),
                "rich-rendering skill has single-line model-invocable description");
            Require(richSkill.Instructions.Contains("gitGraph", StringComparison.Ordinal) &&
                    richSkill.Instructions.Contains("vega-lite", StringComparison.Ordinal) &&
                    richSkill.Instructions.Contains("katex", StringComparison.Ordinal) &&
                    richSkill.Instructions.Contains("<audio", StringComparison.Ordinal),
                "rich-rendering SKILL.md documents Mermaid 15 types, Vega-Lite, KaTeX, and audio");
            Require(discovered.BuildPromptSection().Contains("rich-rendering", StringComparison.Ordinal),
                "BuildPromptSection exposes rich-rendering in pullable skill catalog");

            var pulled = await discovered.DispatchAsync(
                new PureToolCall("skill-rich", SkillRegistry.ToolName, "{\"name\":\"rich-rendering\"}"));
            Require(pulled.Success && pulled.Content.Contains("Mermaid", StringComparison.Ordinal),
                "skill tool loads rich-rendering instructions on demand");

            // Workspace override wins over bundled rich-rendering
            var overrideDir = Directory.CreateDirectory(Path.Combine(proj, ".fumo", "skills", "rich-rendering")).FullName;
            await File.WriteAllTextAsync(Path.Combine(overrideDir, "SKILL.md"),
                "---\nname: rich-rendering\ndescription: workspace override\n---\nCUSTOM_OVERRIDE_BODY");
            var overridden = SkillRegistry.Discover(proj, home);
            Require(overridden.TryGet("rich-rendering", out var custom) &&
                    custom.Instructions.Contains("CUSTOM_OVERRIDE_BODY", StringComparison.Ordinal),
                "workspace .fumo/skills override takes precedence over bundled rich-rendering");

            // System prompt prefix remains byte-for-byte unchanged (pull-on-demand only)
            var provider = new FuiSystemPromptProvider(null);
            Require(provider.Current is null, "FuiSystemPromptProvider keeps zero terminal-only prompt divergence");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void TestRound2MarkdownListsTableMathDetailsKatexAndAudio()
    {
        // 1. 3+ level nested lists (indent >= 4) must NOT turn into Ink.Code, while standalone 4-space code still does
        const string listAndCodeMd = """
            - 一级项 A
              - 二级项 A.1
                - 三级项 A.1.a
                  - 四级项 A.1.a.i
                1. 有序三级 1
                1. 有序三级 2

            - 含空行续接：

                - 四空格子项

            独立段落：

                var standalone = 42;
            """;

        var mdLists = new MarkdownLines();
        mdLists.Project(listAndCodeMd, 80);
        var mdRows = Enumerable.Range(0, mdLists.Count).Select(i => mdLists[i]).ToArray();
        VerifyNestedListRows(mdRows.Select(r => (r.Text, r.Ink)).ToArray(), "MarkdownLines");

        var richLists = new RichRows();
        richLists.Project(listAndCodeMd, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        VerifyNestedListRows(richLists.Rows.Select(r => (r.Text, r.Ink)).ToArray(), "RichRows");

        // 2. Table cell inline math ($...$, \(...\), \ce) + inline bold/code/link/swatch spans
        const string tableMd = """
            | 公式 | 样式与说明 |
            | :--- | :--- |
            | $a^2+b^2=c^2$ | **粗体** 与 `code` 与 [链接](https://tbl.example) 与 #38bdf8 |
            | $\sum_{i=1}^{n} i=\frac{n(n+1)}{2}$ | 化学 $\ce{H2O}$ 与 $5 and $10 |
            """;

        var mdTbl = new MarkdownLines();
        mdTbl.Project(tableMd, 100);
        var mdTblRows = Enumerable.Range(0, mdTbl.Count).Select(i => mdTbl[i]).ToArray();
        VerifyTableMathAndSpans(mdTblRows.Select(r => (r.Text, r.Spans)).ToArray(), "MarkdownLines");

        var richTbl = new RichRows();
        richTbl.Project(tableMd, 100, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        VerifyTableMathAndSpans(richTbl.Rows.Select(r => (r.Text, r.Spans)).ToArray(), "RichRows");

        // 3. Recursive <details> containing Markdown + GFM table + fenced JS code + nested <details>
        const string detailsMd = """
            <details>
            <summary>折叠块：点击展开</summary>

            内部是 **Markdown** 内容，含表格与代码：

            | 键 | 值 |
            |---|---|
            | 展开状态 | true |

            ```js
            const ok = true;
            console.log("inside details");
            ```

            <details>
            <summary>内层折叠</summary>
            内层正文
            </details>

            </details>
            """;

        var richDetails = new RichRows();
        richDetails.Project(detailsMd, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        var detailsText = string.Join('\n', richDetails.Rows.Select(r => r.Text));
        var detailsSpans = richDetails.Rows.Where(r => r.Spans is not null).SelectMany(r => r.Spans!).ToList();
        Require(detailsText.Contains("▾ 折叠块：点击展开", StringComparison.Ordinal) &&
                detailsText.Contains("│ ▾ 内层折叠", StringComparison.Ordinal) &&
                detailsText.Contains("│ ┌", StringComparison.Ordinal) &&
                detailsText.Contains("│ │ 展开状态", StringComparison.Ordinal) &&
                detailsText.Contains("│ └", StringComparison.Ordinal) &&
                detailsText.Contains("│ │ 内层正文", StringComparison.Ordinal),
            "RichRows <details> recursively renders nested box-drawn table and nested <details> inside rail");
        Require(detailsSpans.Any(s => s.Ink == Ink.MarkdownStrong && s.Text == "Markdown") &&
                detailsSpans.Any(s => s.Ink == Ink.SyntaxKeyword && s.Text == "const") &&
                detailsSpans.Any(s => s.Ink == Ink.ToolBorder && s.Text == "│ "),
            "RichRows <details> preserves inner bold, JS syntax highlighting, and rail spans");
        foreach (var row in richDetails.Rows)
        {
            if (row.Spans is not null)
                Eq(row.Text, row.Spans.Text, "RichRows <details> span invariant");
        }

        // 4. ```katex / ```tex fences + bounded macro expansion (\def / \newcommand / \DeclareMathOperator)
        const string katexMd = """
            ```katex
            \def\RR{\mathbb{R}}
            \RR^{n}
            ```

            ```tex
            \newcommand{\vecb}[1]{\mathbf{#1}}
            \DeclareMathOperator*{\argmax}{arg\,max}
            \argmax_{\vecb{x}} f(\vecb{x})
            ```
            """;
        Require(RichRows.MayContainMath("```katex\n\\RR\n```") && RichRows.MayContainMath("```tex\nx\n```"),
            "RichRows.MayContainMath recognizes katex and tex fences");

        var katexRows = new RichRows();
        katexRows.Project(katexMd, 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        var katexText = string.Join('\n', katexRows.Rows.Select(r => r.Text));
        Require(katexRows.Rows.Count(r => r.Images?.Count > 0) >= 2 &&
                !katexText.Contains(@"\def", StringComparison.Ordinal) &&
                !katexText.Contains(@"\newcommand", StringComparison.Ordinal) &&
                !katexText.Contains(@"\DeclareMathOperator", StringComparison.Ordinal),
            "katex and tex fences expand macros and render formula strips cleanly");

        // Cycle-safe recursive macro guard
        var cyclic = LatexPreprocessor.PreprocessMath(@"\def\loop{\loop}\loop + x", FormulaRenderOptions.Default);
        Require(cyclic.Length > 0 && cyclic.Length <= 8192, "cyclic macro expansion stays bounded");

        // Streaming guard holds unclosed ```katex fence cleanly until closed
        var streamingKatex = new RichRows();
        streamingKatex.Project("```katex\n\\def\\RR{\\mathbb{R}}\n\\RR^{n}", 80, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
        Require(streamingKatex.Rows.All(r => r.Images is null), "unclosed ```katex fence waits cleanly");

        // 5. Audio metadata cards (Markdown ![音频](*.wav) + HTML <audio controls src="..."> + link untouched)
        var audioRoot = NewTempDir("int-audio");
        try
        {
            var assets = audioRoot.CreateSubdirectory("assets").FullName;
            var wavPath = Path.Combine(assets, "render-test.wav");
            WritePcmWav(wavPath, sampleRate: 44100, channels: 1, bitsPerSample: 16, durationSeconds: 1.0);

            var audioMd = """
                ![音频](assets/render-test.wav)

                <audio controls src="assets/render-test.wav"></audio>

                ![越界](../outside.wav)

                [▶ 播放 render-test.wav](assets/render-test.wav)
                """;
            var audioRows = new RichRows();
            audioRows.Project(audioMd, 96, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null, projectRoot: audioRoot.FullName);
            var audioText = string.Join('\n', audioRows.Rows.Select(r => r.Text));

            Require(!audioText.Contains("[图片：", StringComparison.Ordinal),
                ".wav must NEVER be misclassified as broken [图片：...]");
            Require(audioRows.Rows.Count(r => r.Text.Contains("♪ 音频 · render-test.wav", StringComparison.Ordinal) &&
                                             r.Text.Contains("WAV", StringComparison.Ordinal) &&
                                             r.Text.Contains("44.1 kHz", StringComparison.Ordinal) &&
                                             r.Text.Contains("16-bit", StringComparison.Ordinal) &&
                                             r.Text.Contains("1.0s", StringComparison.Ordinal)) == 2,
                "both ![音频](...) and <audio> render real WAV header metadata card");
            Require(audioText.Contains("项目外路径", StringComparison.Ordinal),
                "audio path traversal outside projectRoot is rejected honestly");
            Require(audioRows.Rows.Any(r => r.Text.Contains("▶ 播放 render-test.wav", StringComparison.Ordinal) &&
                                            r.Spans is { Count: > 0 } sp && sp.Any(s => s.Ink == Ink.Link)),
                "Markdown link to .wav stays a normal styled link");

            // Standalone <audio> routes through TerminalLayout -> RichRows automatically
            var audioLayout = new TerminalLayout().Arrange(
                new TuiView(audioRoot.FullName, "s-audio", "m", "就绪",
                    [new("assistant", "<audio controls src=\"assets/render-test.wav\"></audio>")],
                    "", 0, 0, null),
                96, 20, DarkCell);
            Require(audioLayout.Rows.Any(r => r.Text.Contains("♪ 音频 · render-test.wav", StringComparison.Ordinal) &&
                                              r.Text.Contains("44.1 kHz", StringComparison.Ordinal)),
                "standalone <audio> message routes through TerminalLayout to RichRows audio card");
        }
        finally
        {
            try { audioRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void TestPerFenceFormulaSizingThroughRichRows()
    {
        const string bigFormula = @"\sum_{i=1}^{n} \frac{a_i + b_i}{c_i + d_i} + \int_0^\infty e^{-x^2}\,dx = \sqrt{\pi}";

        (int MaxW, int TotalH, int Rows) ProjectFencePixels(string fenceHeader, string body = bigFormula)
        {
            var rr = new RichRows();
            rr.Project($"```{fenceHeader}\n{body}\n```", 90, DarkCell, allowMarkdown: true, allowMath: true, resolveImage: null);
            var maxW = 0;
            var totalH = 0;
            var imgRows = 0;
            var rx = new System.Text.RegularExpressions.Regex(@"""1;1;(\d+);(\d+)");
            foreach (var row in rr.Rows)
            {
                if (row.Images is not { Count: > 0 }) continue;
                imgRows++;
                foreach (var strip in row.Images)
                {
                    var m = rx.Match(strip.Sixel);
                    if (m.Success)
                    {
                        maxW = Math.Max(maxW, int.Parse(m.Groups[1].Value));
                        totalH += int.Parse(m.Groups[2].Value);
                    }
                }
            }
            return (maxW, totalH, imgRows);
        }

        var baseline = ProjectFencePixels("latex");
        var scaled = ProjectFencePixels("latex scale=0.6");
        var pctSpaced = ProjectFencePixels("math =70%");
        var compactInlineEq = ProjectFencePixels("latex=75%");
        var boxed = ProjectFencePixels("latex =120x40");
        var widthRows = ProjectFencePixels("latex width=50% rows=1");

        Require(baseline.Rows >= 1 && baseline.MaxW > 120,
            $"baseline latex fence renders SIXEL ({baseline.MaxW}x{baseline.TotalH}, rows={baseline.Rows})");
        Require(scaled.Rows >= 1 && scaled.MaxW < baseline.MaxW && scaled.TotalH <= baseline.TotalH,
            $"```latex scale=0.6 shrinks dimensions ({baseline.MaxW}x{baseline.TotalH} -> {scaled.MaxW}x{scaled.TotalH})");
        Require(pctSpaced.Rows >= 1 && pctSpaced.MaxW < baseline.MaxW && pctSpaced.TotalH <= baseline.TotalH,
            $"```math =70% shrinks dimensions ({baseline.MaxW}x{baseline.TotalH} -> {pctSpaced.MaxW}x{pctSpaced.TotalH})");
        Require(compactInlineEq.Rows >= 1 && compactInlineEq.MaxW < baseline.MaxW,
            $"```latex=75% splits language and shrinks width ({baseline.MaxW} -> {compactInlineEq.MaxW})");
        Require(boxed.Rows >= 1 && boxed.MaxW <= 122 && boxed.TotalH <= 42,
            $"```latex =120x40 obeys explicit pixel bounds (got {boxed.MaxW}x{boxed.TotalH})");
        Require(widthRows.Rows >= 1 && widthRows.TotalH <= 22 && widthRows.MaxW <= 450,
            $"```latex width=50% rows=1 obeys height/row cap (got {widthRows.MaxW}x{widthRows.TotalH})");

        // Ensure ```tex=75% routes properly through RichRows.MayContainMath and TerminalLayout
        Require(RichRows.MayContainMath("```tex=75%\nx^2\n```"), "MayContainMath recognizes ```tex=75%");
        var tikzNorm = ProjectFencePixels("tikz", @"\draw[thick, cyan] (0,0) rectangle (4,2);");
        var tikzShrunk = ProjectFencePixels("tikz =120x40", @"\draw[thick, cyan] (0,0) rectangle (4,2);");
        Require(tikzNorm.Rows >= 1 && tikzShrunk.Rows >= 1 && tikzShrunk.MaxW < tikzNorm.MaxW && tikzShrunk.TotalH <= 42,
            $"```tikz =120x40 shrinks TikZ bounds ({tikzNorm.MaxW}x{tikzNorm.TotalH} -> {tikzShrunk.MaxW}x{tikzShrunk.TotalH})");
    }

    private static void VerifyNestedListRows((string Text, Ink Ink)[] rows, string label)
    {
        Require(rows.Any(r => r.Text == "    • 三级项 A.1.a" && r.Ink != Ink.Code), $"{label}: 3-level bullet");
        Require(rows.Any(r => r.Text == "      • 四级项 A.1.a.i" && r.Ink != Ink.Code), $"{label}: 4-level bullet");
        Require(rows.Any(r => r.Text == "    1. 有序三级 1" && r.Ink != Ink.Code), $"{label}: 3-level ordered 1");
        Require(rows.Any(r => r.Text == "    2. 有序三级 2" && r.Ink != Ink.Code), $"{label}: 3-level ordered 2");
        Require(rows.Any(r => r.Text == "    • 四空格子项" && r.Ink != Ink.Code), $"{label}: 3-level bullet after blank line");
        Require(rows.Any(r => r.Text.Contains("var standalone = 42;", StringComparison.Ordinal) && r.Ink == Ink.Code),
            $"{label}: standalone 4-space indented code remains Ink.Code");
    }

    private static void VerifyTableMathAndSpans((string Text, StyledSpanList? Spans)[] rows, string label)
    {
        var joined = string.Join('\n', rows.Select(r => r.Text));
        Require(joined.Contains("a²+b²=c²", StringComparison.Ordinal), $"{label}: $a^2+b^2=c^2$ formatted cleanly");
        Require(!joined.Contains("2+b", StringComparison.Ordinal) || joined.Contains("a²+b²=c²", StringComparison.Ordinal),
            $"{label}: no superscript corruption in table math");
        Require(joined.Contains('∑') && joined.Contains("H₂O", StringComparison.Ordinal) &&
                joined.Contains("$5 and $10", StringComparison.Ordinal),
            $"{label}: sum/ce rendered and currency preserved");

        var allSpans = rows.Where(r => r.Spans is not null).SelectMany(r => r.Spans!).ToList();
        Require(allSpans.Any(s => s.Ink == Ink.MarkdownStrong && s.Text == "粗体") &&
                allSpans.Any(s => s.Ink == Ink.Code && s.Text == "code") &&
                allSpans.Any(s => s.Ink == Ink.Link && s.Link == "https://tbl.example") &&
                allSpans.Any(s => s.FgRgb == 0x38BDF8),
            $"{label}: table cell preserves bold, code, link, and swatch spans");
        foreach (var row in rows)
        {
            if (row.Spans is not null)
                Eq(row.Text, row.Spans.Text, $"{label}: table row span invariant");
        }
    }

    private static void WritePcmWav(string path, int sampleRate, short channels, short bitsPerSample, double durationSeconds)
    {
        var dataBytes = (int)(sampleRate * channels * (bitsPerSample / 8) * durationSeconds);
        var buf = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(buf.AsSpan(8, 4));
        "fmt "u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(28, 4), sampleRate * channels * (bitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(32, 2), (short)(channels * (bitsPerSample / 8)));
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(34, 2), bitsPerSample);
        "data"u8.CopyTo(buf.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), dataBytes);
        File.WriteAllBytes(path, buf);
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
                candidates.Add(Path.Combine(sib, "Release", "net11.0"));
                candidates.Add(Path.Combine(sib, "debug"));
                candidates.Add(Path.Combine(sib, "Debug"));
                candidates.Add(Path.Combine(sib, "Debug", "net11.0"));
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
                    candidates.Add(Path.Combine(d.FullName, "ext", slug, "bin", "Release", "net11.0"));
                    candidates.Add(Path.Combine(d.FullName, "ext", slug, "bin", "Debug", "net11.0"));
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
