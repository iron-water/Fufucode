using System.Text;

namespace Fufucode.Fui;

/// <summary>
/// Structured concise-then-detailed documentation shown in the scrollable right pane of the
/// <c>/</c> slash completion popup and <c>/commands</c> palette.
/// </summary>
internal static class FuiCommandDocs
{
    private sealed record DocEntry(
        string Summary,
        string Usage,
        string[] Details,
        string[] Examples,
        string? Aliases = null,
        string? Shortcut = null,
        string? Tip = null);

    private static readonly Dictionary<string, DocEntry> Docs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["commands"] = new(
            "打开可模糊搜索的全部斜杠命令面板，支持按中文说明或命令名快速筛选执行。",
            "/commands",
            [
                "输入关键词即可模糊匹配命令 ID、中文标题或功能分组。",
                "支持使用 ↑ / ↓ 选择命令、Enter 执行或填入输入框、Esc 关闭。",
                "在右侧面板可滚动查看所选命令的完整用法与示例。"
            ],
            ["/commands"],
            Shortcut: "Ctrl+P",
            Tip: "平时直接输入 / 即可实时弹出带右侧说明屏的斜杠命令提示。"),

        ["help"] = new(
            "打开 FUI 快捷键与编辑操作速查屏（不包含斜杠命令列表）。",
            "/help",
            [
                "以双栏宽敞排版展示发送控制、编辑剪贴板、视图侧栏与快捷前缀。",
                "快捷键会根据当前 Enter 方案与自定义键位动态更新。",
                "按 Esc / ? / F1 / Enter 或任意打字即可关闭；直接按 / 可立即转入斜杠命令提示屏。"
            ],
            ["/help"],
            Shortcut: "空输入框按 ? 或任意时刻按 F1"),

        ["tab"] = new(
            "管理 FUI 多会话标签页：新建、克隆、切换或关闭标签页。",
            "/tab [clone|new|close|next|prev|1..9|ID]",
            [
                "不带参数：打开标签页选择器，浏览并切换所有已打开的标签页。",
                "new：打开一个新标签页并创建空白会话。",
                "clone：以当前会话状态/项目克隆一个新标签页。",
                "close：关闭当前标签页（若仅剩一个标签页则按退出策略处理）。",
                "next / prev：切换到下一个或上一个标签页。",
                "1..9 或 ID：按序号或标签 ID 直接跳转到目标标签页。"
            ],
            ["/tab", "/tab new", "/tab clone", "/tab 2", "/tab close"],
            Aliases: "/tabs"),

        ["panel"] = new(
            "开关、聚焦、缩放或切换左右侧栏页签与会话刻度布局。",
            "/panel [l|r] [toggle|focus|zoom|timeline|layout|页签名称]",
            [
                "不带参数：打开侧栏与布局选择器。",
                "l / r：指定操作左侧栏或右侧栏（省略时默认操作当前活动侧栏或左侧栏）。",
                "toggle / focus / zoom：开关侧栏、移动键盘焦点到侧栏、或最大化/还原侧栏宽度。",
                "timeline：切换侧栏中的 1:1 会话时间刻度预览。",
                "页签名称：直接切到 信息(info) / 计划(plan) / 代理(agents) / 作业(jobs) / 上下文(context) / 变更(diff) 等页签。"
            ],
            ["/panel", "/panel l toggle", "/panel r info", "/panel l timeline", "/panel zoom"],
            Shortcut: "Ctrl+Alt+L（左侧栏）· Ctrl+Alt+R（右侧栏）· Ctrl+L（聚焦）"),

        ["quit"] = new(
            "退出当前 FUI 会话界面（若有运行中任务则遵循退出策略）。",
            "/quit",
            [
                "如果当前没有运行中的模型回合或后台作业，立即干净退出并恢复终端屏幕。",
                "若存在运行中任务，会按 settings 中的 exitWhileRunning 策略询问、转入后台或停止后退出。"
            ],
            ["/quit", "/exit", "/q"],
            Aliases: "/exit、/q",
            Shortcut: "空输入框按 Ctrl+C 或 Ctrl+D"),

        ["settings"] = new(
            "打开分组设置中心，或用命令行快速查询、修改、导出与重载配置。",
            "/settings [分类|关键词|render <预设>|show|path|set <键> <值>|reload|export|reset [confirm]|...]",
            [
                "不带参数：打开分级设置菜单（外观与主题、渲染与能力、阅读与侧栏、编辑与输入、通知与提示音、终端与状态栏、快捷键）。",
                "分类或关键词：直接进入对应二级菜单或筛选设置项（如 /settings rendering、/settings notifications）。",
                "render [max|balanced|minimal]：一键切换渲染能力预设（全部解锁 / 平衡推荐 / 纯文本轻量）。",
                "set <键> <值>：直接写入单项设置（支持 FUI 设置、FUMO 安全策略与引擎配置）。",
                "show / path / reload / export / reset confirm：查看生效配置、配置文件路径、热重载、导出或重置默认值。",
                "快捷子命令：theme、border-color、keys、title-model、vim、thoughts、math-syntax、math-size。"
            ],
            [
                "/settings",
                "/settings rendering",
                "/settings render max",
                "/settings set border-color yellow",
                "/settings keys"
            ],
            Aliases: "/config",
            Shortcut: "Ctrl+Alt+S"),

        ["math-syntax"] = new(
            "切换行内与块级数学公式的默认解析语法（LaTeX 或 Typst）。",
            "/math-syntax [latex|typst]",
            [
                "不带参数：打开公式语法选择器。",
                "latex：按标准 LaTeX ($...$ / $$...$$ / \\(...\\) / \\[...\\]) 解析公式。",
                "typst：将 $...$ 与 ```math 代码块按 Typst 数学语法渲染。"
            ],
            ["/math-syntax", "/math-syntax latex", "/math-syntax typst"],
            Aliases: "/math"),

        ["math-size"] = new(
            "调节终端内渲染数学公式与 TikZ/Typst 图形的缩放倍率。",
            "/math-size [0.4..2.5|40%..250%|xs|sm|md|lg|xl|+|-|reset]",
            [
                "不带参数：打开公式字号档位选择器。",
                "数字或百分比：如 1.25 或 125%，范围 0.4–2.5（40%–250%）。",
                "预设档位：xs (0.7) / sm (0.85) / md (1.0) / lg (1.25) / xl (1.5)。",
                "+ / - / reset：步进放大、步进缩小或恢复默认倍率 1.0。"
            ],
            ["/math-size lg", "/math-size 120%", "/math-size +", "/math-size reset"],
            Aliases: "/math-scale"),

        ["extensions"] = new(
            "浏览、启用、禁用、诊断或重载已安装的 Fufucode 扩展。",
            "/extensions [关键词|enable|disable|reset|retry|rescan|info] [id]",
            [
                "不带参数：打开扩展管理面板，查看每个扩展的状态、能力与报错。",
                "enable <id> / disable <id>：启用或禁用指定扩展（如 diagram.plantuml、diagram.drawio）。",
                "info <id>：查看单个扩展的详细信息与工具列表。",
                "retry / rescan / reset：重试失败的扩展、重新扫描磁盘扩展目录或重置状态。"
            ],
            ["/extensions", "/extensions enable diagram.plantuml", "/extensions rescan", "/ext info"],
            Aliases: "/ext"),

        ["doctor"] = new(
            "运行终端能力与本地运行环境诊断报告。",
            "/doctor [terminal]",
            [
                "不带参数：检查终端协议、颜色深度、Sixel 图形握手、本机工具链（Typst/TeX/图表扩展）与会话宿主状态。",
                "terminal：聚焦输出当前终端的实时探针结果（键盘协议、鼠标、TrueColor、Sixel、超链接、通知）。"
            ],
            ["/doctor", "/doctor terminal"]),

        ["host"] = new(
            "查看 FumoHost 宿主权限状态（普通用户 / 管理员）并支持一键重启对齐当前终端权限。",
            "/host [status|restart [force]]",
            [
                "不带参数或 status：弹出宿主权限面板，对比当前终端权限与后台 FumoHost 权限、PID 与活跃回合数。",
                "restart：平滑重启 FumoHost，使新拉起的宿主继承当前终端权限（运行中有活跃回合时拒绝平滑重启）。",
                "restart force：强制重启 FumoHost（会中断所有正在运行的回合，随后所有打开的标签页自动重连）。",
                "提示：AI 工具执行继承 FumoHost 权限；输入框手敲 ! / !! 命令继承当前终端权限。"
            ],
            ["/host", "/host status", "/host restart", "/host restart force"],
            Tip: "当顶栏出现「⚠ 宿主普通权限」或「⚠ 宿主管理员」徽章时，直接鼠标点击即可打开本面板。"),

        ["update"] = new(
            "检查 GitHub 新版本、原地热切换安装目录，并在当前终端原地重附着到新版 FUI。",
            "/update [check|apply|relaunch] [--from <归档>] [--sha256 <hex>] [--component <all|fui|host|cli|app>] [--repo <owner/repo>] [--force]",
            [
                "不带参数：若磁盘上的 fui/current.txt 已经指向新版本，直接原地重附着切换；否则自动检查 GitHub Release、校验下载、热切换版本目录并原地重启 FUI。",
                "check：只检查当前构建渠道、已就绪热切换状态与远端最新版本，不做修改。",
                "relaunch：立即以当前项目与会话 ID 原地重附着到磁盘最新版 FUI（若后台连接 FumoHost，正在运行的回合不会中断）。",
                "--from <路径|URL>：从本地 zip / tar.gz 或指定地址原地热更新（支持本机离线测试）。"
            ],
            ["/update", "/update check", "/update relaunch", "/update --from out/FufucodeNative.zip"],
            Tip: "外部终端执行 fufucode update 或本机部署脚本更新 FUI 后，直接在已有 FUI 窗口输入 /update relaunch 即可无缝切到新版。"),

        ["new"] = new(
            "在当前项目目录开启一条全新的空白对话会话。",
            "/new",
            [
                "立即创建并切换到新会话，保留当前项目目录、模型与偏好设置。",
                "原会话记录自动保留在历史中，随时可用 /resume 恢复。"
            ],
            ["/new", "/clear"],
            Aliases: "/clear",
            Shortcut: "Ctrl+Alt+N"),

        ["resume"] = new(
            "浏览并恢复历史会话，或查看当前会话的分支树。",
            "/resume [ID|all|tree]",
            [
                "不带参数：打开当前项目的历史会话选择器（按时间倒序，支持模糊搜索）。",
                "all：跨所有项目浏览与恢复历史会话（在选择器内也可按 Tab 切换当前项目/全部项目）。",
                "tree：以树状层级浏览当前会话的对话分支与分叉节点。",
                "ID：直接按会话 ID（或前缀）恢复目标会话。"
            ],
            ["/resume", "/resume all", "/resume tree"],
            Shortcut: "Ctrl+Alt+O"),

        ["fork"] = new(
            "从当前会话的某条历史消息分叉出一条新分支继续探索。",
            "/fork [节点]",
            [
                "不带参数：打开消息节点选择器，选定任意历史消息作为分叉起点。",
                "节点：按节点 ID 直接分叉。",
                "分叉后原分支保持不变，可随时用 /resume tree 在分支之间来回切换。"
            ],
            ["/fork"]),

        ["move"] = new(
            "把当前会话移动到另一个项目目录或新建文件夹。",
            "/move [项目或路径]",
            [
                "不带参数：打开项目与目录浏览器（支持 Tab 钻入子目录、模糊搜索）。",
                "项目或路径：直接切换到目标工作目录，后续文件操作与命令都在新目录执行。"
            ],
            ["/move", "/move C:\\Projects\\OtherRepo"],
            Aliases: "/mv",
            Shortcut: "Ctrl+Alt+G"),

        ["rename"] = new(
            "重命名当前会话标题，或让 AI 根据对话自动总结标题。",
            "/rename [名称|auto|manual]",
            [
                "不带参数：按当前设置的命名模式弹出操作菜单或重命名输入框。",
                "名称：直接把当前会话手动命名为指定标题（手动标题不会被自动命名覆盖）。",
                "auto / ai / 总结：立即调用标题模型总结当前对话并刷新会话标题与终端标题栏。",
                "manual：打开手动重命名输入框。"
            ],
            ["/rename", "/rename 重构附件卡片布局", "/rename auto"]),

        ["compact"] = new(
            "手动压缩当前会话的上下文历史，释放 token 窗口空间。",
            "/compact [force]",
            [
                "不带参数：将较早的对话轮次汇总为结构化上下文摘要，保留关键结论与计划快照。",
                "force：即使上下文占用尚未达到默认阈值，也强制执行一次压缩。"
            ],
            ["/compact", "/compact force"]),

        ["kernel"] = new(
            "热重载或回退底层 FUMO 内核运行代，无需关闭整个终端会话。",
            "/kernel [reload|rollback]",
            [
                "不带参数：查看当前内核代状态或弹出操作选项。",
                "reload：加载最新部署的 FUMO 内核版本并平滑接管会话。",
                "rollback：回退到上一个已验证可用的内核代。"
            ],
            ["/kernel", "/kernel reload", "/kernel rollback"]),

        ["model"] = new(
            "切换当前对话使用的模型，并可在右侧直接点选推理强度（Effort）。",
            "/model [模型 ID]",
            [
                "不带参数：打开模型选择器，支持模糊搜索模型名、查看上下文窗口与当前推理档位。",
                "在选择器内按 ← / → 或点击右侧 EFFORT 选项可直接预览并切换推理档位。",
                "模型 ID：直接切换到指定模型。"
            ],
            ["/model", "/model claude-sonnet-4-5"],
            Shortcut: "Ctrl+Alt+M"),

        ["connect"] = new(
            "向导式配置或切换模型 API 提供商、端点地址与凭据。",
            "/connect [magpie|preset|URL]",
            [
                "不带参数：打开提供商连接选择器，可选择内置预设、本地网关或自定义 OpenAI/Anthropic 兼容端点。",
                "magpie / preset / URL：快速跳转到对应提供商或直接输入接口基址。"
            ],
            ["/connect", "/connect https://api.openai.com/v1"]),

        ["thinking"] = new(
            "调整当前模型的思考 / 推理深度等级。",
            "/thinking [等级]",
            [
                "不带参数：打开当前模型支持的推理强度列表（如 off / low / medium / high / max）。",
                "等级：直接设置目标推理强度；可用等级取决于当前所选模型的能力声明。"
            ],
            ["/thinking", "/thinking high", "/thinking off"],
            Aliases: "/effort",
            Shortcut: "Alt+T"),

        ["capabilities"] = new(
            "查看能力目录并管理动态来源与项目信任。",
            "/capabilities [skills|mcp|关键词]",
            [
                "不带参数：打开能力总览，Tab 筛选来源，Shift+Tab 筛选类型。",
                "skills：查看技能，按 Enter 插入可调用技能。",
                "mcp：查看 MCP 服务器及其状态。",
                "支持管理的动态条目可按 F2 查看保存与移除操作。",
                "关键词：按名称或描述筛选能力条目。"
            ],
            ["/capabilities", "/capabilities skills", "/capabilities mcp"]),

        ["mode"] = new(
            "切换当前会话的工具执行与文件写入权限模式。",
            "/mode [模式]",
            [
                "不带参数：打开权限模式选择器，查看各档位说明后切换。",
                "常见三档：请求编辑（逐步审批）/ 自动批准（工作区内自动执行）/ 完全访问（免审批全权限）。",
                "也可随时按 Shift+Tab 在三档权限之间循环切换。"
            ],
            ["/mode"],
            Shortcut: "Shift+Tab"),

        ["steer"] = new(
            "在模型正在运行回合时实时插话，立即引导或修正当前执行方向。",
            "/steer [文本]",
            [
                "插话消息会在下一次工具调用边界立即注入正在进行的回合，无需等待整轮结束。",
                "适合及时纠正模型走偏的思路或补充遗漏约束。",
                "运行中直接按插队快捷键（默认 Ctrl+Enter）可免输入 /steer 直接插话。"
            ],
            ["/steer 先别改测试文件，只修复 Layout"]),

        ["queue"] = new(
            "查看当前待发队列，或追加一条将在本轮结束后自动发送的跟进消息。",
            "/queue [文本]",
            [
                "不带参数：查看当前待发队列中的消息列表。",
                "文本：把消息加入待发队列，等当前回合结束后按顺序自动发出。",
                "快捷语法：在输入框以 -> 或 => 开头也可直接排队；按 Alt+↑ 可取回排队消息重新编辑。"
            ],
            ["/queue 完成后顺便跑一下 Release 回归测试"],
            Shortcut: "运行中 Shift+Enter 加入 · Alt+↑ 取回"),

        ["stop"] = new(
            "立即中断当前正在生成的回复或正在执行的工具回合。",
            "/stop",
            [
                "向运行中的模型流与工具调用发出取消信号，保留已生成的部分内容。",
                "输入框中的草稿内容不会被清空。"
            ],
            ["/stop"],
            Shortcut: "Esc 或 Ctrl+C（运行中）"),

        ["retry"] = new(
            "重新发送上一条用户消息，让模型重新生成本轮回复。",
            "/retry",
            [
                "在遇到网络中断、限流、临时报错或对上一轮结果不满意时使用。",
                "仅在会话空闲时执行，自动复用上一条用户输入上下文。"
            ],
            ["/retry"]),

        ["jobs"] = new(
            "查看并管理当前会话派生的子代理与后台异步作业。",
            "/jobs [resume <jobId> [说明]|stop <jobId>]",
            [
                "不带参数：打开作业工作台，实时查看子代理与后台命令的运行状态与最近事件。",
                "在工作台中可按 F2 / Ctrl+R 恢复子代理，按 F3 / Ctrl+X 停止指定作业。",
                "resume / stop：按 jobId 直接恢复或终止对应作业。"
            ],
            ["/jobs", "/jobs stop bg-1"]),

        ["plan"] = new(
            "控制输入框上方的计划 / 待办清单底栏（Plan Dock）显示状态。",
            "/plan [expand|collapse|hide|show]",
            [
                "不带参数：打开或循环切换待办底栏状态。",
                "expand：展开显示全部计划步骤与完成进度。",
                "collapse / show：以紧凑单行/摘要形式显示当前进行中的步骤。",
                "hide：隐藏待办底栏以腾出更多对话阅读空间。"
            ],
            ["/plan expand", "/plan collapse", "/plan hide"],
            Shortcut: "Ctrl+Alt+P"),

        ["context"] = new(
            "检查当前会话的上下文 token 统计、缓存命中、已附加文件，或导出完整对话。",
            "/context [export [文件]|usage|stats|info]",
            [
                "不带参数 / info：打开上下文工作台，查看 token 占用、缓存命中率与全部附件。",
                "usage / stats：快速查看本会话的 token 与轮次统计。",
                "export [文件]：将当前会话导出为可读 Markdown 文件（省略文件名时自动生成路径）。"
            ],
            ["/context", "/context stats", "/context export notes.md"]),

        ["attach"] = new(
            "浏览并附加项目文件或图片到下一条消息，也可预览或移除现有附件。",
            "/attach [路径|preview [路径]|detach [路径]]",
            [
                "不带参数：打开项目文件浏览器（支持模糊搜索与目录钻入）。",
                "路径：直接附加指定文件、图片或目录切片（支持 :起始行-结束行）。",
                "preview [路径]：预览已附加文件内容或图片。",
                "detach [路径]：移除指定附件（不带路径时打开移除选择列表；也可直接点击卡片右上角 ×）。"
            ],
            ["/attach", "/attach src/Program.cs:1-50", "/attach detach"],
            Tip: "在输入框中直接输入 @ 也可快速触发文件附加补全。"),

        ["paste"] = new(
            "读取系统剪贴板中的图片并作为附件添加到当前消息。",
            "/paste",
            [
                "自动识别 Windows 剪贴板中的 PNG / DIB 位图并转为高质量 PNG 附件。",
                "在输入框中直接按 Alt+V 可立即粘贴图片；若在 Windows Terminal 中 Ctrl+V 被终端快捷键拦截，请使用 Alt+V 或 /paste（或在 WT 设置中取消 ctrl+v 的 Terminal.PasteFromClipboard 绑定）。"
            ],
            ["/paste"],
            Shortcut: "Alt+V（或在非拦截终端按 Ctrl+V）"),

        ["diff"] = new(
            "查看当前 Git 工作区的变更文件列表与详细代码差异。",
            "/diff [路径|review]",
            [
                "不带参数：打开工作区 Git 变更文件选择器，在右侧查看带语法高亮的差异内容。",
                "路径：直接查看指定文件或子目录的 Git diff。",
                "review：将工作区变更汇总整理为代码审查上下文视图。"
            ],
            ["/diff", "/diff src/Fufucode.Fui", "/diff review"]),

        ["transcript"] = new(
            "打开全文对话浏览器，按关键词或角色快速搜索并跳转到历史消息。",
            "/transcript [关键词]",
            [
                "不带参数：列出当前会话的所有消息条目，右侧显示完整正文。",
                "关键词：打开时自动按关键词过滤消息（支持搜索正文、工具输出与错误信息）。",
                "在浏览器中按 Tab / Shift+Tab 可在 全部 / 用户 / 助手 / 工具 / 错误 角色之间循环过滤，按 Enter 立即定位到对话对应位置。"
            ],
            ["/transcript", "/transcript NullReference"],
            Shortcut: "Ctrl+F"),

        ["copy"] = new(
            "打开复制选择器，一键复制历史消息、代码块或对话中的链接。",
            "/copy",
            [
                "自动索引当前对话中的所有消息正文、围栏代码块与 URL 链接。",
                "支持按内容模糊搜索，按 Enter 立即写入系统剪贴板（并兼容 OSC 52 终端复制）。"
            ],
            ["/copy"],
            Tip: "也可直接用鼠标在对话区拖选文字，再按 Ctrl+Shift+C 或右键复制。"),

        ["tools"] = new(
            "切换对话中工具调用卡片的默认展开粒度。",
            "/tools [collapsed|compact|detailed]",
            [
                "不带参数：在折叠与展开之间快速切换。",
                "collapsed：仅保留工具名称、状态与耗时摘要，阅读最清爽。",
                "compact：显示精简预览片段，兼顾信息量与屏幕空间。",
                "detailed：完整展开工具参数、输出与嵌入图片。"
            ],
            ["/tools", "/tools compact", "/tools detailed"],
            Shortcut: "Alt+H（紧凑视图）· Ctrl+O（详细视图）"),

        ["history"] = new(
            "搜索并找回跨会话保存的历史输入草稿（含折叠粘贴与附件结构）。",
            "/history [关键词]",
            [
                "不带参数：按最近使用顺序浏览历史输入，支持模糊搜索。",
                "关键词：打开时直接按关键词过滤历史记录。",
                "选中按 Enter 会将原草稿回填到输入框中继续编辑。"
            ],
            ["/history", "/history deploy"],
            Shortcut: "Ctrl+R")
    };

    internal static FuiChoice BuildSlashChoice(FuiCommand command) =>
        new(
            command.Id,
            "/" + command.Id + "  " + command.Label,
            BuildDetail(command),
            SearchText: BuildSearchText(command));

    internal static string BuildDetail(FuiCommand command)
    {
        var sb = new StringBuilder(384);
        if (Docs.TryGetValue(command.Id, out var doc))
        {
            sb.AppendLine("简介");
            sb.AppendLine(doc.Summary);
            sb.AppendLine();
            sb.AppendLine("用法");
            sb.AppendLine(doc.Usage);
            if (doc.Details.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("详细说明");
                foreach (var line in doc.Details)
                    sb.Append("· ").AppendLine(line);
            }
            if (doc.Examples.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("示例");
                foreach (var ex in doc.Examples)
                    sb.Append("  ").AppendLine(ex);
            }
            sb.AppendLine();
            sb.AppendLine("信息与提示");
            sb.Append("分类：").Append(command.Group);
            if (!string.IsNullOrEmpty(doc.Aliases))
                sb.Append(" · 别名：").Append(doc.Aliases);
            sb.AppendLine();
            if (!string.IsNullOrEmpty(doc.Shortcut))
                sb.Append("快捷键：").AppendLine(doc.Shortcut);
            if (!string.IsNullOrEmpty(doc.Tip))
                sb.Append("提示：").AppendLine(doc.Tip);
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine("简介");
        sb.AppendLine(command.Label);
        sb.AppendLine();
        sb.AppendLine("用法");
        sb.Append('/').Append(command.Id);
        if (command.Argument.Length > 0) sb.Append(' ').Append(command.Argument);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("信息与提示");
        sb.Append("分类：").Append(command.Group);
        return sb.ToString().TrimEnd();
    }

    private static string BuildSearchText(FuiCommand command)
    {
        if (!Docs.TryGetValue(command.Id, out var doc))
            return $"{command.Id} {command.Label} {command.Group} {command.Argument}";
        return $"{command.Id} {command.Label} {command.Group} {doc.Summary} {doc.Aliases ?? ""} {command.Argument}";
    }
}
