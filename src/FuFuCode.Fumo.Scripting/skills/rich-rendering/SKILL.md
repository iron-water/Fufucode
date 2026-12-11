---
name: rich-rendering
description: 输出富 Markdown 扩展、色块、LaTeX/KaTeX/Typst 公式、TikZ、15 种 Mermaid、Graphviz DOT、Vega-Lite、Plot、思维导图、WaveDrom、关系/决策/Venn/UpSet 图、尺寸图片或音频卡片前加载，获取终端支持的确切语法。
---

在 FuFuCode（FUI）回复结构化内容时，优先使用以下内置渲染语法。不要输出 ANSI/OSC 转义控制序列、HTML 整页包装，也不要按固定列宽手工换行。

## 1. Markdown 扩展、列表与表格

- **行内格式**：`**粗体**`、`*斜体*`、`***粗斜体***`、`~~删除线~~`、`++下划线++`、`==高亮==`（彩色高亮 `=={#22c55e}文本==` / `==[green]文本==` / `==文本 #ef4444==`）、`^上标^`、`~下标~`、`` `代码` ``、`<kbd>Ctrl+P</kbd>`、`:rocket:` Emoji、`[[Page|Wiki]]`、`#7dd3fc` 色块预览、`<br/>` 或行尾 `\` 硬换行。
- **标题与分隔线**：`#`–`######`、Setext（`===` / `---`）、分隔线 `---` / `***` / `___` / `───` / `━━━` / `═══` / `<hr/>`。
- **多层列表与任务**：`-` / `+` / `*` / `1.` / `1)` 支持任意 3+ 级缩进嵌套（`  ` / `    ` / `      `）与 `- [x]` / `- [ ]` 复选框；同一列表块内 4+ 空格续行仍识别为子列表，独立 4 空格缩进块仍是代码块。
- **提示块、引用、对齐与目录**：多层 `>` 引用、`> [!NOTE]` / `[!TIP]` / `[!IMPORTANT]` / `[!WARNING]` / `[!CAUTION]`；定义列表（`术语\n: 释义`）；脚注（`[^1]` 与 `[^1]: 说明`）；参考链接 `[文本][id]`；缩写 `*[ABBR]: 全称`；`[TOC]`；段落对齐 `->居中<-`、`:>左对齐<-`、`->右对齐<:`、`:>两端对齐<:`；文首 `---` YAML Front-Matter 元数据卡片。
- **表格与单元格公式**：GFM 表格支持多行表头、`||` 横向合并、`^^` 纵向合并；单元格内支持 `**粗体**`、`` `代码` ``、链接、`#hex` 色块与 `$a^2+b^2=c^2$` / `\(\sum_{i=1}^n i\)` 行内数学公式。
- **安全语义 HTML**：`<details><summary>标题</summary>...</details>` 内可递归排版 Markdown 段落、表格、代码块、列表与图片；亦支持 `<center>`、`<blockquote>`、`<ul>/<ol>/<li>`。
- **代码块**：```` ```csharp title="Demo.cs" {1,3-5} ````（语言标签、标题栏、行号、指定行高亮与代码内裸 HTTP(S) 链接）。

## 2. 数学公式、化学、TikZ 与 Typst

- **LaTeX / KaTeX**：行内 `$...$` 或 `\(...\)`；块级 `$$...$$`、`\[...\]`、裸 `\begin{align|aligned|cases|pmatrix|bmatrix|equation|gather}` 或 ```` ```latex ```` / ```` ```math ```` / ```` ```katex ```` / ```` ```tex ```` 围栏。
- **公式字号与围栏尺寸**：默认 `1.0×` 已校准为正文协调紧凑字号；公式内支持 `\tiny`–`\Huge` 与 `\scalebox{0.6}{...}`；公式/TikZ/Typst 围栏支持 `scale=0.6`、`=75%`、`=120x40`、`width=50%`、`height=80`、`rows=3`（如 ```` ```latex scale=0.6 ````、```` ```math =70% ````）；用户全局可用 `/math-size` 调节（`0.4–2.5`）。
- **颜色、复合排版与化学**：`\color` / `\textcolor` / `\colorbox` / `\fcolorbox`、`\boxed`、`\cancel`、`\xrightarrow`、`\overbrace` / `\underbrace`；化学式 `\ce{2H2 + O2 ->[\Delta] 2H2O}`、`\ce{Ba^2+ + SO4^2- -> BaSO4 v}`。
- **宏定义**：支持 `\def\RR{\mathbb{R}}`、`\gdef`、带参 `\def\vecb#1{\mathbf{#1}}`、`\newcommand{\E}[1][P]{\mathbb{E}_{#1}}`、`\renewcommand` 与 `\DeclareMathOperator*{\argmax}{arg\,max}`（最多 16 个宏、8 轮有界展开）。
- **TikZ 绘图**：```` ```tikz ```` 或裸 `\begin{tikzpicture}...\end{tikzpicture}`（内置纯 C# T1 引擎，支持坐标、极坐标、`\foreach`、路径、圆弧、贝塞尔、网格、箭头与 `$...$` 节点）。
- **Typst**：```` ```typst ```` / ```` ```typ ```` 完整文档（表格、布局、CeTZ），```` ```typst-math ```` 公式；或由用户 `/math-syntax typst` 切换默认公式语法（缺少 `typst` 时自动降级 Unicode）。

## 3. Mermaid 全 15 种图型（```` ```mermaid ```` 或 `mermaid:`）

1. `flowchart` / `graph`（`TD`/`TB`/`LR`/`RL`/`BT`、节点形状、`subgraph ... end`、`style`/`classDef`）
2. `sequenceDiagram`（`participant`/`actor`、`->>`/`-->>`/`->`/`-->`/`-x`/`--x`、`Note left/right/over`、`alt`/`else`/`opt`/`loop`/`autonumber`）
3. `stateDiagram` / `stateDiagram-v2`（`[*]`、状态迁移与回环）
4. `classDiagram`（成员、`<|..`/`<|--`/`*--`/`o--`/`-->` 关系）
5. `erDiagram`（实体属性块与 `||--o{` 等基数关系）
6. `xychart-beta` / `xychart`（`title`、`x-axis`、`y-axis`、`bar`、`line`）
7. `pie`（`showData`、`title`、`"标签" : 数值`）
8. `gantt`（`title`、`section`、`:done, id, start, dur`、`after id`、`milestone`）
9. `mindmap`（`root((中心))` 与缩进层级）
10. `timeline`（`title`、`section`、`时期 : 事件`）
11. `gitGraph`（`commit id:`、`branch`、`checkout`、`merge ... tag:`）
12. `journey`（`title`、`section`、`任务: 分数: 参与者`）
13. `quadrantChart`（`x-axis`、`y-axis`、`quadrant-1..4`、`标签: [x, y]`）
14. `sankey-beta`（`源,目标,流量` CSV 三元组）
15. `block-beta`（`columns N`、块与 `-->` 连线）

## 4. 内建高清矢量图表（Skia SIXEL / 半块自适应）

- **`dot` / `graphviz`**：`digraph G { rankdir=LR; node [shape=box, style=rounded]; A -> B [label="x"]; subgraph cluster_0 { ... } }`
- **`vega-lite` / `vegalite`**：JSON `{ "data": { "values": [{"a":"A","b":28}] }, "mark": "bar", "encoding": { "x": {"field":"a","type":"nominal"}, "y": {"field":"b","type":"quantitative"} } }`（支持 `bar`/`line`/`area`/`point`/`arc`）
- **`plot` / `chart` / `flot`**：YAML/JSON 数据图（`line`/`bar`/`area`/`scatter`/`pie`）
- **`mindmap` / `markmap`**：Markdown 标题树（`#` / `##`）或缩进列表脑图
- **`wavedrom` / `wave`**：`{ signal: [{ name: 'clk', wave: 'p....' }, { name: 'bus', wave: 'x.=3x', data: ['A'] }] }`
- **`relation` / `network`**：`A -> B : 调用`（支持 `<->` / `--` / 权重 `(2)`）
- **`decision` / `decision-tree`**：`root: 条件` 与 `root -- 是 --> leaf[结果]`
- **`venn`** / **`upset`**：二/三集合韦恩图（`A: 名, 60` / `A&B: 交集, 20`）与 UpSet 交集矩阵（`sets:` + `intersections:`）

## 5. 可选图表插件与媒体（图片 / 音频）

- **可选插件**（未安装时诚实提示缺失插件并保留源码）：```` ```plantuml ```` / ```` ```puml ````（`diagram.plantuml`）；```` ```drawio ```` / ```` ```mxgraph ```` 与 `.drawio` 文件（`diagram.drawio`）。
- **图片**：支持项目相对路径、绝对路径 / `file://`、远程 URL、`data:image/...` 与 `<img src="...">`；支持尺寸指令 `![说明 =200x100](a.png)`、`![说明 =200x](a.png)`、`![说明](a.png =200x100)` 或 `<img width="200" height="100">`。支持 PNG/JPEG/GIF/BMP/WebP/ICO/SVG/SVGZ/QOI/TGA/Netpbm/HDR/TIFF/WIC。
- **音频元数据卡片**：`<audio controls src="assets/demo.wav"></audio>` 或 `![音频](assets/demo.wav)`（支持 `.wav`/`.mp3`/`.ogg`/`.flac`/`.m4a`/`.aac`/`.opus`）渲染为只读元数据卡片 `♪ 音频 · 文件名 (格式 · 详情)`，项目内 `.wav` 自动读取 RIFF 头显示真实声道、采样率、位深与时长。
