# FUI

全屏终端中的 FUMO 会话。它是一个独立可执行文件：不启动 OMP、不包装 CLI，也不需要打开桌面应用。模型提供商可在 `/connect` 内配置；没有端点时，发送会报错，不会换用其他后端。

```powershell
fui                       # 当前项目，新会话
fui --continue            # 当前项目，最近一次 FUMO 会话
fui --project C:\work\demo --session <ID>
```

Enter 有两套可在 `/settings` 选择的方案。默认“Enter 换行”：空闲时 Enter 换行、`Ctrl+Enter` 发送；运行中 `Ctrl+Enter` 插话、`Shift+Enter` 排队、Enter 换行。另一套“Enter 发送”：空闲时 Enter 发送、`Shift+Enter` 换行；运行中 Enter 直接插话、`Ctrl+Enter` 排队、`Shift+Enter` 换行。`Alt+Enter` 与 `Ctrl+J` 始终换行。`Shift+Tab` 在“请求编辑 → 自动批准 → 完全访问”三档权限间循环。终端支持 xterm modifyOtherKeys、kitty CSI-u、SS3 和带事件类型的 CSI 方向键时会启用增强键上报；完全不报告 Shift 的旧终端无法区分 Shift+Enter 与 Enter。`PgUp` / `PgDn` 翻看记录，`Esc` 先清选择或关闭候选，再停止当前回合，`Ctrl+D` 退出。`Alt+V` 粘贴剪贴板图片。`Ctrl+Z` 撤销，`Ctrl+Shift+Z` 或 `Alt+Z` 重做，`Ctrl+Y` 粘贴最近删除的文本，`Alt+Y` 轮换删除历史。工具确认使用 `F2` 允许、`F3` 或 `Esc` 拒绝。按 `F1` 或空草稿按 `?` 打开三栏交互帮助弹窗；安全动作可在 `/settings keys`（或 `/settings` 按键分组）中重绑。长审批参数可在对话区翻阅。

输入区支持 `Ctrl+A` 全选，`Shift+方向/Home/End/PgUp/PgDn` 按字素扩选；选中区域使用终端反色。输入或粘贴会替换选区，`Ctrl+C` / `Ctrl+X` / `Ctrl+V` 与 `Shift+Insert` 分别复制、剪切、粘贴。`Esc` 先清选择。鼠标滚轮每次滚动一行，`PgUp` / `PgDn` 按页翻看；鼠标点击草稿可定位字符；点击已选中的选择器行执行该项，点击其他行只移动选择；点击工具卡片切换折叠/紧凑/详细；点击已绘制的模型、effort、执行模式、队列、子代理、用量或上下文状态分段会打开对应入口。`Ctrl+Space` 只用当前 transcript、输入历史和项目相对路径生成词候选，不读取文件正文、不调用模型；输入 `:smile:` 等已知短码会显示 Emoji 候选，可在设置关闭并保留原始冒号文本。

Vim 模式可通过 `/settings vim` 或 `/settings` 的 `vim-mode` 持久开关启用，提示符显示 `INSERT` / `NORMAL`。实现的是明确子集：Insert 模式保持普通编辑；Normal 模式支持 `h/j/k/l`、`0/$`、`w/b`、`x`、`dd`、`yy/p`、`u`、`i/a/o`、`Esc`。Normal 中未列出的普通键会被吞掉，不会误提交；`Ctrl+C` 仍用于停止/清空/退出。

## 在工作台里操作

`Ctrl+P` 打开可搜索的命令面板（可在 `/settings keys` 改键）；方向键选项、`Enter` 确认、`Esc` 返回草稿。输入 `/` 可看到命令，`Tab` 补全。`//` 发送字面斜杠；`/skill:name` 仍由 FUMO 处理。宽度至少 80 列时，选择器显示左右双栏：左侧搜索和选择，右侧查看当前项的详情；窄窗口自动回到单栏。

| 要做什么 | 操作 |
|---|---|
| 连接模型提供商 | `/connect` 选择 Magpie、OpenAI Chat Completions、OpenAI Responses、Anthropic Messages 或自定义端点。Magpie 是普通网关入口，直接读取实时 `/v1/models`；Magpie 侧另有统一的 `fufu-magpie` 插件（合并管理 Fufucode 桌面端与 FUI），可让 Magpie 的 Agent 模型与思考等级写入 Fufucode 共享根 `settings.json`。手填端点可粘贴 `/v1` 或完整 `/chat/completions`、`/responses`、`/messages` 地址，有歧义时选择协议；模型目录不可用时仍可手填模型 ID。API Key 可直接存入 Windows Credential Manager，或输入 `env:NAME` 只引用环境变量。 |
| 管理会话与内核 | `/new`（别名 `/clear`）新建；`/resume [ID\|all\|tree]` 搜索同项目或全部 FUMO 会话，传 `tree` 按父子分支树展开/折叠切换；`/rename [名称]` 改名（无参进入行内编辑）；`/fork [节点]` 从选中的用户消息分叉；`/move [路径]`（别名 `/mv`）移动到项目或文件夹；`/compact [force]` 压缩上下文；`/kernel [reload\|rollback]` 热重载新代前缀缓存或种子层回退上一代；`/context export [路径]` 导出 Markdown。切换后可找回本次打开期间原会话的未发草稿与附件。 |
| 切模型、effort、能力与插件 | `/model` 从实际端点目录搜索选择并联动选择 effort。`/thinking`（别名 `/effort`，`Alt+T`）打开 6 档滑条+芯片弹窗修改推理等级；`/capabilities [skills\|mcp\|关键词]` 查看能力、动态来源状态和项目信任。`Tab` 按来源、`Shift+Tab` 按类型过滤，支持管理的条目按 `F2` 查看保存与移除操作。`skills` 视图按 `Enter` 插入可调用的 `/skill:<名称>`，`mcp` 视图列出服务器及其状态；`/plugins`（别名 `/ext`、`/plugin`）管理与桌面端共享 `ext/` 的插件生命周期、声明式设置与数据面板。 |
| 在运行中补充输入 | 默认方案下 `Ctrl+Enter` 插话、`Shift+Enter` 排队；“Enter 发送”方案下直接 Enter 插话、`Ctrl+Enter` 排队。也可显式使用 `/steer [文本]`（无参行内编辑）、`/queue [文本]`；`Alt+↑` 撤回排队消息；草稿在服务端 ack 前保留，失败时显示真实错误。 |
| 查看与控制子代理 / 后台作业 | 状态栏显示运行中的子代理数量；`/jobs` 在同一面板分「后台 Shell」、「子代理运行中」与「子代理已完成/取消/未知」展示 `FuiAgentActivitySnapshot` 作业事件与后台 `run_command` 命令，支持关键词检索、新事件实时刷新与重开会话自动恢复持久化线程；FUMO 会话支持 `F2`/`Ctrl+R` 后台恢复续跑、`F3`/`Ctrl+X` 单作业取消（保留上下文）以及 `/jobs resume|stop <jobId>`，无控制事实源的会话明确标为不可用。 |
| 浏览项目、Diff 与附件 | `/diff [路径\|review]` 无参列出工作区 Git 变更列表，传 `review` 输出概览，传 `<路径>` 查看着色 unified diff。`/attach [路径\|preview [路径]\|detach [路径]]`（或 `@路径` + `Tab`）浏览并附加项目文本/图片、本机预览文本或图片（含 SIXEL/半块），≥2 附件时 `/attach detach` 打开批量复选框移除弹窗；`/paste` 或 `Alt+V` 直接粘贴 Windows 剪贴板图片。`/context` 统一展示模型、窗口、已报告 Token（`usage`）、统计（`stats`）、详情（`info`）、附件、队列、计划与工具索引，未知值保持未知，绝不按字符估算 token。每回合最多 4 个附件、合计 10 MiB，单个文本文件最多 64 KiB。 |
| 阅读、复制与外观调节 | `/transcript [关键词]`（`Ctrl+F`）统一搜索与全量浏览：支持 `Tab`/`Shift+Tab` 按角色过滤、流式 350ms 自动刷新与 `F5` 手动刷新、`Enter` 定位正文。`/copy` 选择最近或任意助手/用户消息、代码块、工具结果、提取出的所有 HTTP(S) URL 与会话 ID 写入剪贴板；`/retry` 重发上一条用户消息；`/history [关键词]`（`Ctrl+R`）找回输入历史；`/tools [collapsed\|compact\|detailed]`（`Ctrl+O`/`Alt+H`）切换工具卡片；`/settings thoughts`（`Ctrl+T`）切换思考块；`/panel [l\|r] [toggle\|focus\|zoom\|timeline\|layout\|名称]` 开关左右侧栏与 GUI 调优台；`/math-syntax [latex\|typst]`（别名 `/math`）切换公式语法。`Ctrl+U` / `Ctrl+K` / `Ctrl+W` 删除并写入 kill ring。 |

Magpie 默认网关是 `http://127.0.0.1:3425/v1`。Magpie Agents 页面选中 Fufucode（别名 `fui`/`fufu`/`fumo`）后，直接正常启动 Fufucode 桌面端或 `fui` 即可；本机回环网关使用 Magpie 的本地 key（`magpie-fufucode`），不需要特殊环境变量或 shell wrapper。远端网关仍要求 Windows Credential Manager 或 `MAGPIE_API_KEY`。Fufucode 只调用标准 `/v1` 接口，不修改 Magpie 的第三方插件、路由或账户配置；Magpie 侧集成源码同步维护在 `ext/fufu-magpie/`（公开仓库 `iron-water/fufu-magpie`）。

大纲在流式输出期间按节流刷新，选项身份使用稳定行位置，追加内容不会把当前选择指向另一条消息。复制成功显示 Unicode 字符数和 UTF-8 字节数，失败显示系统剪贴板原因；复制是本地操作，不发送消息、不改会话。FUI 不发射 OSC 52：终端协议没有可靠完成回执，无法证明远端剪贴板真的写入，因此不在失败时伪装成功。

### Markdown 呈现

FUI 把终端 Markdown 作为只读呈现层：GFM 风格表格按显示宽度对齐，支持左/中/右列，中文与 emoji 不按字符数计算；`[文字](URL)` 显示为 `文字 (URL)`，引用和列表有可读前缀。粗体、斜体、删除线、行内代码、任务列表、嵌套列表和 setext 标题由 FUI 消费标记并生成终端样式。代码围栏支持 C#、PowerShell、JSON、JavaScript/TypeScript、Python、Bash、Rust、Go、SQL 和 diff，并按真彩色、256 色、16 色和 `NO_COLOR` 降级。未闭合围栏保持已出现的代码行稳定，原始消息和历史文件不被改写。

终端渲染能力参考维护在本地 [`RENDERER.md`](RENDERER.md)（作为嵌入资源保留在 `fui.exe` 中，不直接注入 System Prompt 固定前缀，以保证 FUI、桌面端与 CLI 的系统提示词及前缀缓存字节级一致）；同时 FUMO 通过内置可按需拉取的 `rich-rendering` 技能（经 `skill` 工具按需加载）向模型提供紧凑的渲染语法速查，可选插件人格仍追加在 System Prompt 尾部。

正文中的超链接支持点击直接复制 URL，也可通过 `/copy` 搜索回复中的所有 Markdown 链接、标题链接、`www.` 与裸 HTTP(S) URL 一步写入 Windows 文本剪贴板，不自动打开外部站点。`/settings` 的 hyperlinks 策略为 `auto/on/off`；`auto` 只在终端能力已知时发射 OSC 8，`on` 强制尝试，`off` 或 `NO_COLOR` 只显示可读文字。链接和显示文本会过滤控制字符，非 HTTP(S) 目标不会获得 OSC 8。

Mermaid 围栏支持 15 种图型：`flowchart`/`graph`（含 `TD`/`TB`/`LR`/`RL`/`BT` 与 `subgraph`）、`sequenceDiagram`、`stateDiagram[-v2]`、`classDiagram`、`erDiagram`、`xychart[-beta]`、`pie`、`gantt`、`mindmap`、`timeline`、`gitGraph`、`journey`、`quadrantChart`、`sankey-beta` 与 `block-beta`；另内置 `dot`/`graphviz`、`vega-lite`/`vegalite`、`plot`/`chart`、`mindmap`/`markmap`、`wavedrom`、`relation`、`decision`、`venn`、`upset` 矢量图表，以及 `<audio>` / `.wav` 音频元数据卡片。超出支持范围时明确显示提示并保留围栏源码，不会伪装输出。

## 设置与诊断

FUI 使用独立设置文件 `<data root>/fui/settings.json`，不读写 GUI 与底层 CLI 的 `settings.json`。文件损坏时回退默认值，在对话区和 `/doctor` 显示真实原因；下一次成功修改会保留 `.before-repair-*.bak`。写入使用同目录临时文件后替换。

`/settings`（别名 `/config`）统一提供交互式设置中心（`Ctrl+Alt+S`）、`/settings theme [值]` 快捷切主题、`/settings keys` 安全按键录制、`/settings title-model [值]`、`vim`/`thoughts`/`math-syntax` 开关，以及配置文件运维（`show`/`path`/`set`/`reload`/`export`/`reset`）。可配置主题（auto/dark/light/mono）、Enter 方案、排版与公式（`math-syntax` / `inline-math-mode` / `math-color-mode` / `math-scale` / `math-brightness` / `tikz-renderer` / Markdown 排版选项）、思考与工具三态、状态栏分段、紧凑卡片、滚轮、超链接、桌面通知、Emoji 短码与 Vim 模式，以及全部 16 项安全快捷键。冲突、输入编辑键和审批键会被拒绝，坏按键配置不会阻止启动。

`/settings keys` 展示并修改当前安全按键。`/doctor` 输出终端家族、尺寸、UTF-8/code page、bracketed paste、mouse、Sixel、颜色、hyperlinks、notifications、multiplexer、data root、FUMO shell 与 FUI build/version；未探测项明确写未知；`/doctor terminal` 打开可逐项浏览的终端详情面板。tmux、Zellij、screen、Windows Terminal、kitty 等能力按实际宿主降级说明，不把 BEL 或复用器吞掉的 OSC 当成成功 toast。

回合完成或失败时，FUI 优先使用 Windows Terminal 的 OSC 777，或其他终端的 OSC 9（tmux 走 passthrough）；不支持文本通知时只发 BEL。可用 `FUI_NOTIFICATIONS=off`、`FUI_NO_NOTIFY=1` 或设置 `desktop-notifications=off` 关闭。通知失败不会改变回合结果。

### 图片直接渲染（输入与 AI 回复）

在支持 SIXEL 的终端（含 Windows Terminal 1.22+、xterm.js SIXEL 等）中，FUI 直接以透明背景、240 色中位切分 + Floyd-Steinberg 抖动的方式渲染位图与矢量图，无需离开终端：

- **输入与历史**：`/attach`、`@`、`/paste`、`Alt+V`、`/attach preview` 与 `/context` 会立即显示缩略图或大图；已发送的用户消息及 `--continue` / `/resume` 恢复的会话历史（含原生 `.assets`）都会直接渲染对应图片。模型原生支持 `PNG` / `JPEG` / `WebP` / `GIF` 时按原样发送，其余已解码格式会在发送前自动无损转码为 `PNG`。
- **AI 回复与工具输出**：自动识别并渲染 Markdown `![alt](路径)`、HTML `<img src="...">` 以及内联 `data:image/...`（Base64 与 URL 编码 SVG）；流式输出未闭合的 `data:image/...` 会折叠为 `[图片加载中：…]`，不刷屏泄露原始 Base64。仅读取项目内且安全中心放行的路径；绝不发起远程 HTTP 拉取（`http://`/`https://` 显示 `[外链图片：…]`），越界路径、`.git`、符号链接和代码块内的图片语法保持原文。
- **支持格式**：
  - **内置光栅 / 矢量**：`PNG` / `APNG`、`JPEG`（含 EXIF 方向校正）、`WebP`、`GIF`、`BMP` / 无头 `DIB`、`ICO`、`CUR`、`WBMP`、`SVG` / `SVGZ`（加载前做 XML 安全审计：拒绝 `<!ENTITY`、`<script>`、`<foreignObject>`、`on*` 及外部 `href`/`src`/`url(...)`）。
  - **内置纯 C# 解码**：`QOI`、`TGA`（未压缩 / RLE、8/15/16/24/32 位）、`Netpbm`（`PBM`/`PGM`/`PPM`/`PNM`/`PAM`，P1–P7，8/16 位）、`Farbfeld`（`.ff`）、`Radiance HDR`（`.hdr`，未压缩 / RLE，Reinhard 色调映射）。
  - **Windows WIC 自动扩展**：内置 `TIFF`、`JPEG XR`（`.jxr/.wdp/.hdp`）、`DDS`，并自动接入系统已安装的 `HEIC`/`HEIF`、`AVIF`、`JPEG XL`（`.jxl`）、`DNG` 与相机 `RAW` 解码器。终端层固定走 SIXEL 静态帧输出（动画格式渲染首帧；高色深/HDR 自动色调映射为 8-bit sRGB 后量化）。

### LaTeX 公式

在支持 SIXEL 的终端中，FUMO 回复里的公式会按数学字体排版成图。`$E=mc^2$` 和 `\(E=mc^2\)` 随正文显示。独立公式可用 `$$…$$`、`\[…\]` 或标为 `math`、`latex` 的围栏。比如让 FUMO 解释下面的求根公式。

```latex
\[
x = \frac{-b \pm \sqrt{b^2-4ac}}{2a}
\]
```

公式背景透明。FUI 启动时查询 SIXEL 能力、字符格像素大小及前景色、背景色，按当前配色生成字形和抗锯齿边缘。终端未报告颜色时采用白色字形。仅支持文字的终端显示公式源码。已知终端支持 SIXEL 但没有响应探测时，可在启动前设置 `$env:FUI_GRAPHICS = 'sixel'`；设为 `'off'` 可查看原文。普通代码围栏、行内代码、草稿、搜索和 Markdown 导出都保留原始 LaTeX。无法排版、超过 512 个字符或窗口过窄的公式也显示原文。

例如，先输入 `请解释 @src/`，按 `Tab` 选中源码文件，确认状态栏出现「附件 1」后按 `Enter`。FUI 只附上选中的文件，不扫描并发送整个项目。

## 审批与后台操作

回合运行时可以搜索会话和模型目录、预览文件、查看 Git 差异或查用量。要切换会话、模型或思考等级，须等当前回合结束。声明了 Git 内容过滤器的文件会在差异预览中说明原因。

工具请求审批时，FUI 收起选择器，停止当前后台预览。`F2` 允许屏幕上这一个请求，`F3` 或 `Esc` 拒绝，`Ctrl+C` 停止当前回合。窗口只能显示按键或工具名时，放大终端，显示请求参数后才能允许。长参数可以用 `PgUp`、`PgDn` 在对话中查看。审批关闭后，未发送的文字和附件仍可编辑。

带附件按 `Enter` 后先在本机复核文件。复核期间按 `Esc`、编辑草稿或遇到工具审批，都会取消这次发送。再次按 `Enter` 才会重新提交。

`--app-data <目录>` 可隔离 FUI 设置和会话，也可设 `FUFUCODE_DATA_ROOT`。会话 ID 可在 `/context info`（或顶栏 `#会话ID`）查看，或用同一项目、同一数据根的 `fufucode sessions list --json` 查询。管道、批处理和 JSON 输出仍使用底层 CLI `fufucode`。

从仓库根开发运行：

```powershell
dotnet run --project src/Fufucode.Fui -- --project C:\work\demo
dotnet run --project tests/Fufucode.Fui.Tests
dotnet run --project src/Fufucode.Fui -- --graph-demo      # 终端画布技术验证 Demo（隐藏命令）
pwsh scripts/packaging/publish-fui.ps1          # 可选，自包含，不改 App/CLI 安装
pwsh fucode/tests/fui-install-layout.ps1        # 检查 fui\fui.exe、PATH、旧 cli\fui.exe 迁移
```

`--graph-demo` 是 AutoDev/Graph 工作台的终端复刻技术验证（不进会话、不读真实项目），
用法、量测数据、复刻程度对照与结论见 [`src/Fufucode.Fui/GraphDemo/REPORT.md`](GraphDemo/REPORT.md)；
`--bench` 与 `--capture` 是无终端模式（量测／导出截图）。

默认 Windows 构建位置为 `out/fui/win-x64/fui.exe`。本机安装版位于独立的 `C:\CustomPrograms\Fufucode\fui\fui.exe`，不在底层 CLI 的 `cli` 目录；`pwsh fucode/publish-local.ps1 -Configuration Release -SelfContained -FuiOnly` 会创建 `fui` 目录、原子替换文件、迁移旧 `cli\fui.exe`，并把 `fui` 目录加入用户 PATH 且排在 `cli` 前；已打开的终端需重开才会读到新 PATH。单文件仍可复制到其它目录便携运行；Magpie 集成不由 `fui.exe` 携带。需要可交互的 VT 终端，建议 Windows Terminal。
