<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <img src="assets/icon/icon-light.svg" width="72" height="72" alt="FuFuCode" />
</picture>

# FuFuCode

**基于纯 C# FUMO 微内核的本地优先编码 Agent、全屏终端工作台与可扩展桌面应用。**

只需提供代码仓库与任意 OpenAI 兼容、Anthropic Messages 或 Google Gemini 模型端点，FuFuCode 即可沿调用链深入源码、改写文件并执行本机测试。你可以先在 **CLI** 管道中完成一次 Diff 审查，无缝切入全屏终端 **FUI**（原生支持 SIXEL 图像、KaTeX 公式、TikZ 矢量图、15 种 Mermaid 图表与实时 Diff），或在基于 **Avalonia** 的**桌面 App** 中打开完全同步的共享 **`FumoHost`** 会话，使用多区停靠、浮动窗口、内嵌 WebView2 与 Browser-Use 自动化、Chrome MV3 伴随扩展、AutoDev 持久化任务图以及影子 Git / ReFS 检查点。

[English](README.md) · **简体中文** · [最新版本发布](https://github.com/iron-water/FuFuCode/releases) · [第三方许可说明](THIRD-PARTY-NOTICES.md)

---

## 目录

- [整体架构与工程拓扑](#整体架构与工程拓扑)
- [安装与运行环境](#安装与运行环境)
- [快速上手](#快速上手)
- [FUMO 微内核机制深度解析](#fumo-微内核机制深度解析)
- [安全模型、三方授权与写入隔离沙箱](#安全模型三方授权与写入隔离沙箱)
- [内核动态扩展：脚本工具、技能与 MCP](#内核动态扩展脚本工具技能与-mcp)
- [模型协议适配、思考强度与凭据链路](#模型协议适配思考强度与凭据链路)
- [共享后台宿主守护进程（`FumoHost`）](#共享后台宿主守护进程fumohost)
- [三大前端宿主详解：桌面 App、FUI 与 CLI](#三大前端宿主详解桌面-appfui-与-cli)
- [AutoDev 任务图、`FuFuReFS` 与盲审系统](#autodev-任务图fufurefs-与盲审系统)
- [`sdk: 2` 插件与扩展生态（`ext/`）](#sdk-2-插件与扩展生态ext)
- [解耦安装拓扑与用户数据目录（`AppDataLayout`）](#解耦安装拓扑与用户数据目录appdatalayout)
- [源码构建、打包、离线测试与 CI](#源码构建打包离线测试与-ci)
- [隐私语义与使用边界](#隐私语义与使用边界)
- [开源许可](#开源许可)

---

## 整体架构与工程拓扑

FuFuCode 基于 **`.NET 11`（`net11.0`）** 构建，以严格的下三角单向依赖将 Agent 内核、扩展宿主、后台守护进程与多端界面彻底解耦：

```mermaid
flowchart TB
    subgraph Heads["多端入口与后台宿主进程"]
        APP["FuFuCode.App<br/>Avalonia 12.1.3 + WebView2"]
        FUI["FuFuCode.Fui (fui)<br/>SIXEL + CSharpMath + TUI 工作台"]
        CLI["FuFuCode.Cli (fufucode / ffc)<br/>命令行与脚本自动化入口"]
        DAEMON["FuFuCode.Daemon (FumoHost)<br/>127.0.0.1 WebSocket IPC v2"]
    end

    subgraph FeatureHosts["特性编排与扩展 UI 契约"]
        EXTUI["FuFuCode.App.ExtensionUi<br/>Avalonia 扩展面板/预览契约"]
        AUTODEV["FuFuCode.AutoDev<br/>SQLite Graph DAG + Worktree/ReFS"]
        REVIEW["FuFuCode.LocalReview<br/>定额只读代码盲审"]
    end

    CORE["FuFuCode.Core<br/>会话持久化、SQLite 元数据、RemoteHostClient、ToolchainCatalog"]
    IMG["FuFuCode.Imaging<br/>SkiaSharp + 纯 C# 多格式解码 + SIXEL"]
    FUMO["FuFuCode.Fumo<br/>Agent 底座、9 大基础工具、安全评估、影子 Git、MCP、Skill"]

    subgraph Microkernel["纯 C# 零冗余基础层"]
        PROTO["FuFuCode.Fumo.Protocols<br/>OpenAI / Responses / Anthropic / Gemini"]
        SCRIPT["FuFuCode.Fumo.Scripting<br/>Jint + LuaCSharp + Roslyn 预算重写器"]
        KERNEL["FuFuCode.Fumo.Kernel<br/>零依赖能力总线、调度池、事件存储、服务总线"]
        ABST["FuFuCode.App.Abstractions<br/>零依赖 UI 会话与 Graph 契约"]
        REFS["vendor/FuFuReFS (net8.0)<br/>ReFS 零拷贝克隆与 POSIX 删除"]
    end

    APP --> EXTUI & AUTODEV & REVIEW & ABST
    FUI --> CORE & IMG
    CLI --> CORE & AUTODEV
    DAEMON --> CORE & IMG
    EXTUI --> CORE
    AUTODEV --> CORE & ABST
    REVIEW --> CORE & ABST
    CORE --> FUMO & ABST
    IMG --> FUMO
    FUMO --> KERNEL & PROTO & SCRIPT & REFS
    PROTO --> KERNEL
    SCRIPT --> KERNEL
```

### 源码目录索引

| 目录 / 工程 | 职责说明 | 核心依赖 |
| --- | --- | --- |
| [`src/FuFuCode.Fumo.Kernel/`](src/FuFuCode.Fumo.Kernel/) | 零外部依赖微内核：能力描述符、效应标志位、并发池调度器、事件存储接口、服务注册表与事件总线 | 纯 .NET BCL |
| [`src/FuFuCode.Fumo.Protocols/`](src/FuFuCode.Fumo.Protocols/) | `openai-completions`、`openai-responses`、`anthropic-messages`、`google-generative-ai` 流式驱动与 `/models` 目录发现 | `Fumo.Kernel` |
| [`src/FuFuCode.Fumo.Scripting/`](src/FuFuCode.Fumo.Scripting/) | 限额进程内动态工具执行引擎（JSON、JS `Jint`、Lua `LuaCSharp`、Roslyn C# AST 预算注入）及内置技能 | `Fumo.Kernel`、`Jint` `4.18.2`、`LuaCSharp` `0.5.8`、`Microsoft.CodeAnalysis.CSharp` `5.12.0` |
| [`src/FuFuCode.Fumo/`](src/FuFuCode.Fumo/) | 完整编码 Agent 底座：9 个内置基础工具、元工具、代际前缀缓存、摘要压缩与 `recall`、影子 Git、安全规则评估、Windows 写入沙箱、MCP 客户端与子代理 | `Fumo.Kernel`、`Fumo.Protocols`、`Fumo.Scripting`、`FuFuReFS` |
| [`src/FuFuCode.Imaging/`](src/FuFuCode.Imaging/) | 跨平台图像编解码（`PNG`、`JPEG`、`WebP`、`GIF`、`BMP`、`ICO`、`SVG`、`QOI`、`TGA`、`Netpbm`、`Farbfeld`、`HDR` 及 Windows WIC）、模型图片归一化、SIXEL 量化 | `Fumo`、`SkiaSharp` `2.88.9`、`Svg.Skia` `4.0.0` |
| [`src/FuFuCode.App.Abstractions/`](src/FuFuCode.App.Abstractions/) | UI 无关抽象契约：`IChatSession`、消息重建器、时间线模型、Harness 契约与 Graph 门禁策略 | 纯 .NET BCL |
| [`src/FuFuCode.Core/`](src/FuFuCode.Core/) | `AppDataLayout`、SQLite 元数据（`desktop.db`）、`FumoHostClient`、`sdk: 2` 扩展扫描与生命周期宿主、`ToolchainCatalog`、`BuildInfo` 与浏览器桥 | `Fumo`、`App.Abstractions`、`Microsoft.Data.Sqlite` `11.0.0` |
| [`src/FuFuCode.App.ExtensionUi/`](src/FuFuCode.App.ExtensionUi/) | 桌面端扩展 UI 契约层（`UiExtensionRegistry`、`IWorkspacePage`、文件预览、导出格式与自定义消息组件） | `Core`、`Avalonia` `12.1.3`、`CommunityToolkit.Mvvm` `8.4.2` |
| [`src/FuFuCode.AutoDev/`](src/FuFuCode.AutoDev/) | 持久化 Graph DAG 权威（`kernel.db`）、按角色裁剪的 Graph 工具、ReFS / Git 隔离工作区池、受管验证与 Git 自动集成、独立盲审 | `Core`、`App.Abstractions`、`Microsoft.Data.Sqlite` `11.0.0` |
| [`src/FuFuCode.LocalReview/`](src/FuFuCode.LocalReview/) | 只读 Git Diff 快照捕获、字节预算受控盲审载荷构建、新鲜度复验、基于快照行号的发现校验与 `v1` 导出 | `Core`、`App.Abstractions` |
| [`src/FuFuCode.Daemon/`](src/FuFuCode.Daemon/) | `FumoHost` 单实例本机守护进程，托管在线会话、全局并发/Token 池、后台扩展计划任务、浏览器中继与自启服务 | `Core`、`Imaging` |
| [`src/FuFuCode.Cli/`](src/FuFuCode.Cli/) | 无头命令行宿主（`fufucode`，简写 `ffc`），覆盖对话、会话、跨进程审批、设置、工具链、扩展、Graph、浏览器中继、宿主控制与更新 | `Core`、`AutoDev` |
| [`src/FuFuCode.Fui/`](src/FuFuCode.Fui/) | 全屏终端工作台（`fui`），差异渲染器、37 条斜杠命令、Vim 子集、LaTeX/Typst/TikZ/Mermaid/Skia 图表与 SIXEL 图像 | `Core`、`Imaging`、`CSharpMath.SkiaSharp` `0.5.1` |
| [`src/FuFuCode.App/`](src/FuFuCode.App/) | 基于 Avalonia `12.1.3` 的桌面端（Fluent v2 Token、自定义标题栏与 Mica、三停靠区与浮动窗、内嵌 WebView2 + Browser-Use、托盘与单实例守卫） | `App.Abstractions`、`App.ExtensionUi`、`Core`、`AutoDev`、`LocalReview`、`WebView2` `1.0.4258.31` |
| [`vendor/FuFuReFS/`](vendor/FuFuReFS/) | ReFS 区块克隆（`FSCTL_DUPLICATE_EXTENTS_TO_FILE`）与自底向上并行删除库（`net8.0`） | 纯 BCL + Win32 P/Invoke |
| [`ext/`](ext/) | `sdk: 2` 官方扩展集合与伴随扩展（无头宿主模块、Avalonia 面板、无头 UI 自动化、Chrome/Edge MV3 扩展、Magpie 插件） | `Private="false"` 共享宿主程序集 |
| [`tools/`](tools/) | Windows 原生 C 宿主：`hostfxr` 进程内加载器（`host.c`，支持 `current.txt` 原子切换）与 GUI/控制台子系统分发启动器（`fufucode.c`） | MinGW / MSVC + `windows.h` |

---

## 安装与运行环境

| 平台 | 发布包 / 下载入口 | 内置运行时 | 说明与前置条件 |
| --- | --- | --- | --- |
| **Windows x64（最新）** | [`v2.3.0` 发布页](https://github.com/iron-water/FuFuCode/releases/tag/v2.3.0) — `FuFuCode-Native-Setup.exe` / `FuFuCodeNative.zip` | **`.NET 11`**（共享于 `cli\dotnet\`） | 默认随包内置 `chat.interactive-ui` 与 `performance.monitor`；其余扩展位于 `FuFuCode-2.3.0-win-x64-plugins.zip`。安装器未签名，请结合 `SHA256SUMS.txt` 校验；安装后需**新开一个终端**方可直接调用 `fui`、`fufucode` 与 `ffc`。 |
| **Linux x64（最新大版本）** | [`v2.0.0` 发布页](https://github.com/iron-water/FuFuCode/releases/tag/v2.0.0) — `FuFuCode-2.0.0-linux-x64.tar.gz` | **`.NET 10`**（v2.0.0 包）/ 基于 `main` 自编译为 **`.NET 11`** | 运行 `./fufucode-linux-x64/install.sh` 免 `sudo` 安装到 `~/.local/lib/fufucode` 并软链至 `~/.local/bin/{fufucode,fui}`。桌面端需要图形会话，CLI 与 FUI 可在纯终端运行；x64 需支持 x86-64-v2+。 |

- **外部依赖说明**：
  - **Git** 必须位于 `PATH`（供影子工作区检查点与 worktree 分叉使用）。
  - FUMO 默认核心**不依赖 Node.js、Bun 或 Python**；仅当启用特定扩展或用户构建链路需要时，才可通过 `fufucode runtime` 按需管理 `node`/`bun`/`python`/`git-bash`。
  - 桌面端内置浏览器需要 Windows **Edge WebView2 Evergreen Runtime**。
- **从 1.x 迁移提示**：升级 2.x 前请先备份数据目录或通过 `FUFUCODE_DATA_ROOT` 隔离试用。FUMO 2.x 改为只追加 `.jsonl` 事件日志，**不迁移或恢复 1.x 的 `.json` 会话快照**。

---

## 快速上手

### 1. 配置模型端点（FUI、桌面端或 CLI）

支持 **OpenAI Chat Completions**（`openai-completions`）、**OpenAI Responses**（`openai-responses`）、**Anthropic Messages**（`anthropic-messages`）与 **Google Gemini**（`google-generative-ai`）四种协议；兼容本地推理服务。FuFuCode 本身不提供模型。

**使用 FUI 交互配置**：
```sh
cd /path/to/trusted-repo
fui
```
输入 `/connect`，选择提供商协议或 Magpie 本地网关，填入端点地址和模型 ID；密钥可直接写入 Windows Credential Manager 或填环境变量间接引用（如 `env:MY_MODEL_KEY`）。探索未知仓库可先切到只读模式 `/mode plan`。

**使用 CLI 命令行配置**：
```sh
fufucode settings set endpoint '{"providerName":"local","baseUrl":"http://127.0.0.1:8000/v1","api":"openai-completions","modelId":"your-model-id","apiKeyEnvironmentVariable":"MY_MODEL_KEY"}'
fufucode status --json
```

CLI 命令同时响应简写 **`ffc`**（如 `ffc status --json`、`ffc chat`），同一二进制，少敲一点字。

**使用桌面端配置**：启动 `FuFuCode.exe` -> **设置 → 模型与端点（Models / Network）**。

### 2. 日常核心工作流

```sh
# 通过管道将当前 Git 差异交给只读 Plan 模式审查
git diff | fufucode --new --plan "审查这份差异，指出潜在回归风险。"

# 从 CLI 或 FUI 续接同一项目最近一次 FUMO 会话
fufucode --continue "刚才讨论的问题由哪个测试覆盖？"
fui --continue

# 跨宿主查看会话列表与导出 Markdown 纪要
fufucode sessions list --json
fufucode sessions export <SESSION_ID> --format md -o review.md

# 检查 GitHub 新版本、校验 SHA-256 并以 current.txt 原子热切换 fui/ 与 host/
fufucode update
```

---

## FUMO 微内核机制深度解析

### 双轴联动历史：事件日志 + 影子 Git 工作区检查点

FUMO 同步维护两条通过 `CheckpointId` 相互索引的独立历史：

1. **只追加事件日志（`KernelEventLog`）**：每条用户/助手消息、工具调用、裁剪后的工具输出、检查点编号、代际切点以及增量注记按严格递增 `Sequence` 写入 `sessions/<projectId>/fumo/<sessionId>.jsonl`；内联工具图片自动外置到 `<session>.jsonl.assets/`。
2. **影子 Git 工作区检查点（`ShadowGitHistory`）**：在 `<dataRoot>/workspace-history/<sha256(key)>` 中维护独立 Git 裸对象/分支（`refs/heads/history`，加 `fumo.lock` 跨进程互斥），**从不污染项目自身的 `.git`**，且遵守 `.gitignore`。自动屏蔽系统/用户全局 gitconfig、钩子、GPG 签名、`core.autocrlf` 和 `gc.auto`，并拒绝嵌套 gitlink（`160000`）与目录重解析点。
   - 开关优先级：命令行参数（`--checkpoints=auto|on|off`、`--no-checkpoints`）> 项目 `.fumo/workspace.json` > 全局设置（默认 `auto`）。
   - `auto` 模式下默认保护上限为 Git 仓库 `350,000` 文件 / `2 GiB`（非 Git 目录 `10,000` 文件 / `512 MiB`）。
   - 支持 `baseline`、`before`、`checkpoint`、`round-checkpoint`、`restore-point`、`restored`、`replayed` 七类锚点；会话分叉时会同步将工作区恢复或克隆至对应分叉点的代码状态。

### 「代（Generation）」与前缀缓存铁律（推小拉大）

FUMO 将长对话 KV-Cache 命中率视为架构一等公民：
- **单代固定前缀（`BuildGenerationPrompt`）**：每代（Generation）仅在换代边界构建一次 `_stablePrompt`——由基础系统提示词、`APPEND_SYSTEM.md`、项目指令链（`AGENTS.override.md` > `AGENTS.md` > `CLAUDE.md` > `GEMINI.md`，默认上限 `32,000` 字符）、规则文件（`RULES.md` / `rules/*.md`，`alwaysApply: true` 上限 `8,000` 字符，`globs:` 按索引列出）以及常驻能力目录（技能、MCP、子代理、扩展提示段）组成。
- **多端与多 Worktree 字节级一致**：诸如工作区物理路径等易变环境上下文**绝不写入系统提示前缀**。同一项目的桌面 App、FUI、CLI 与并行 worktree 拥有完全一致的前缀字节，最大化命中服务端前缀缓存。
- **代内只追加尾部（Append-Only Tail Deltas）**：同代运行期间工作路径切换、`update_plan` 更新、工具/MCP/技能/子代理变动全部作为轻量 `User` 角色 `【…】` 注记追加在消息列表末尾，绝不回溯改写历史前缀。
- **无损事件日志 + 有界压缩与 `recall`**：当上下文接近 `CompactionThreshold`（默认 `0.85`，未知窗口时按 `PhysicalHistoryChars = 2,000,000` 字符触发）、发生上下文溢出重试或手动执行 `/compact` 时，引擎按完整轮次归纳旧历史，生成确定性 `[压缩时保留的状态台账]`（涉及文件、最近 8 条 `run_command` 退出码、失败计数、当前计划与置顶用户约束），超长工具结果按头 `48 KB` / 尾 `16 KB` 裁剪，并在摘要中留下 `\n[原文：recall from=X to=Y]` 坐标，供模型用 `recall` 工具随时拉回原始记录。
- **`/reload` 与 `/kernel rollback`**：`/reload` 开启新一代并固化新挂载工具或候选渲染策略；`/kernel rollback` 在一切 Hook 前触发，可将激活试跑的 `IContextRenderer`（3 轮观察期内自动故障退回）或当前 Generation 回滚至上一代，不破坏已落盘事件日志。

### 内置基础工具与核心元工具清单

所有工具均通过 `CapabilityDescriptor` 声明精确效应（`ToolEffect`）、资源读写/屏障锁（`ResourceClaim`）、并发容量池、可分离标志与只读属性：

| 类别 | 工具名 | 声明效应 | 核心行为与硬边界 |
| --- | --- | --- | --- |
| **基础工具** | `read_file` | `Read` | 支持行选器（`path:N`、`:A-B`、`:A+C`、`:-N`、`:1-3,8`）、`offset`/`limit`（默认 `2000` 上限 `5000`），单次文本上限 `48 KB` / 读取 `10 MB` / 单行 `8 KB`；支持 PDF 页码范围与图片（最大 `20 MiB` / `16384 px` / `64M px`，经 `FuFuCode.Imaging` 归一化） |
| **基础工具** | `write_file` | `Write` | 支持单文件覆写/追加或原子多文件 `files[]`（按序申请写锁）；保留原编码 BOM 与 `CRLF`/`LF`；通过 `File.Replace` 保留符号链接目标；拦截 DOS 保留设备名（`CON`/`NUL`/`COM1-9` 等） |
| **基础工具** | `edit_file` | `Write` | 精确字符串替换、`edits[]` 多段批量、`start_line`/`end_line` 行段、`regex: true`、`replace_all` 及多文件原子 `files[]`；结果上限 `100 KB` |
| **基础工具** | `list_dir` | `Read` | 排序目录列表，单次上限 `500` 项，受安全读规则过滤 |
| **基础工具** | `grep_search` | `Read` | Ripgrep 完整语义（正则、字面、多行、`glob`、`type`、大小写、整词、反转、`output_mode`、上下文 `0–20` 行、`max_filesize` 默认 `5M`、分页 `cursor`）；自适应并行度 `32–1024`，带 30 秒 TTL 文件索引且自动剔除 `.git`/`bin`/`obj`/`node_modules`/`out` |
| **基础工具** | `glob_files` | `Read` | 遵守 `.gitignore` 的通配查找（默认 `100`、上限 `1000` 条） |
| **基础工具** | `run_command` | `Execute` | 支持 `pwsh\|powershell\|cmd\|git-bash\|sh\|bash`，超时 `1–3600s`（默认 `300s`），`40 KB` 头尾预算截断，支持 `Detachable` 后台脱离与 `escalate`/`prefix_rule`，默认挂载 Windows Job Object（`KILL_ON_JOB_CLOSE`）或受限写入沙箱 |
| **基础工具** | `update_plan` | `Session` | 维护最多 `50` 步结构化计划（`pending`、唯一 `in_progress`、`completed`）与 `2000` 字备注 |
| **基础工具** | `ask_user` | `Session` | 结构化交互提问（`1–4` 题，每题最多 `8` 选项，支持多选与自定义输入） |
| **元工具** | `kernel` | `Session` | `inspect`、`context`、`configure`（受 `ModelGrant` 门控的参数调优）与只紧不松的 `tighten_approval` |
| **元工具** | `script` | `Unknown` | 动态 JSON / JS / Lua / C# 工具的 `scaffold`、`test`、`mount`、`unmount`、`call` 全生命周期入口 |
| **元工具** | `workspace` | `Write` | 影子 Git 检查点对比 `diff(from, to)` 与回退 `restore(id)`（强制祖先关系校验并先做安全 `"before"` 检查点） |
| **元工具** | `recall` | `Read` | 按事件序列号区间 `[from, to]` 拉回未压缩原文（`limit` 上限 `32,000` 字符） |
| **元工具** | `skill` | `External` | 分层 Markdown 技能 `list`、`get`、`upsert`、`delete`、`reload` |
| **元工具** | `mcp` | `External` | MCP 服务/工具 `list_servers`、`list_tools`、`call`、`upsert_server`、`remove_server`、`toggle_server`、`reload`（并发池 `4`） |
| **元工具** | `subagent` | `Read \| Write` | 派生前后台子代理（读写共享父工作区时施加 `Barrier("*")` 屏障，支持独立 worktree 隔离） |

---

## 安全模型、三方授权与写入隔离沙箱

FuFuCode 定位为具备完全主机能力的工程工具，同时通过结构化权限栈实现细粒度防御：

- **5 种会话模式与 4 档审批阶梯（`ApprovalLevel`）**：
  - `plan`：只读模式（`PermissionMode.Plan`），调度器拦截全部非 `PlanSafe` 工具。
  - `manual`（`Human`）：需人工逐一确认工具执行（FUI 按 `F2` 允许、`F3`/`Esc` 拒绝、`F4` 本会话目录授权；桌面端弹出审批框/通知；CLI 使用 `fufucode approve`）。
  - `rules`（`Rules`）：自动放行只读、会话与安全规则允许的调用，其余询问人工。
  - `auto`（`Automatic`）：自动放行工作区内部读写，仅对外部效应（命令、网络、设备、未知扩展效应）询问确认。
  - `full`（`Full`）：全自动放行（仍遵守显式拒绝规则与私有数据根不可写铁律）。
- **单向收紧铁律（`ModelGrant` & `KernelPermissions`）**：
  - 模型可调用 `kernel(action="tighten_approval")` **向上收紧**要求，但永远无权放宽审批阈值、降低 `KernelPermissions.Minimum`、篡改 `<dataRoot>` 安全策略或关闭写入沙箱。
  - 所有模型动态赋能项由 `<dataRoot>/security.json` 的 `ModelGrant` 掩码（`SessionScripts`、`SessionCSharp`、`SaveProject`、`SaveGlobal`、`Parameters`、`Scheduling`、`Timeout`、`Renderer`、`Model`）与宿主上限取交集管控。
- **策略评估与 TOCTOU 二次核验（`SecurityPolicyEvaluator`、`SecurityToolDispatcher`）**：
  - 内置文件规则（含 10 组高敏预设：`~/.ssh`、`~/.aws`、`~/.azure`、`~/.gnupg`、`~/.kube`、`.env*`、`secrets`、`*credentials*`、`.config`、`.fumo`）、命令前缀/正则规则、本地与远端 HTTP 规则、禁用程序列表与 5 条密钥泄露正则检查。
  - 人工批准窗口（超时 5 分钟）返回执行前，分发器会重新对照最新安全快照，防止审批等待期间策略收紧导致 TOCTOU 绕过。
- **可选 Windows 受限写入沙箱（`WindowsWriteSandbox`）**：
  - 通过 `fumo.write-isolation` 开启。每次执行生成全新合成 `SecurityIdentifier`（SID），调用 `CreateRestrictedToken` 构建受限令牌、绑定隔离桌面（`Winsta0\Fumo-<guid>`）、仅向当前工作区与显式校验通过的 `WritableRoots`（拒绝盘符根、用户主目录、`%TEMP%`、`<dataRoot>` 与重解析点）授予临时 `Modify | Synchronize` ACL，并在进程退出后立即回收权限。

---

## 内核动态扩展：脚本工具、技能与 MCP

### 1. 四合一进程内动态工具引擎（`FuFuCode.Fumo.Scripting`）

覆盖顺序遵循 `session` > `<project>/.fumo/tools/*.json`（需可信项目）> `<dataRoot>/tools/*.json`。所有脚本严格限定 JSON 输入输出（仅当清单声明 `requires`/`optional` 时暴露 `service("kernel"|"events")` 与 `emit(topic, json)`）；单代内连续失败 3 次自动熔断禁用：

| 语言 | 底层引擎 | 执行资源硬上限 | 安全约束与开发者支持 |
| --- | --- | --- | --- |
| **`json`** | 纯声明式投影 | 清单 `<= 128 KB` | 常量与字段投影转换（需 `ModelGrant.SessionScripts`） |
| **`js`** | `Jint` `4.18.2` | `100,000` 语句、深度 `48`、`8 MiB` 堆、`1000 ms`、源码 `32 KB` | 严格模式，可调用 `script(action="scaffold", language="js")` 自动生成精确宿主 `.d.ts` |
| **`lua`** | `LuaCSharp` `0.5.8` | 同步指令、内存、调用深度与时钟钩子 | 剥离全部标准库（禁 `io`/`os`/`package`/`debug`/`load`/协程），自动生成 EmmyLua 注解 |
| **`csharp`** | Roslyn `5.12.0`（C# 15） | 由 `BudgetRewriter` 在循环与方法入口织入步数/时间检查 | `ICSharpTool` 语义白名单（`string`、数值、`Math`、`JsonDocument`、`IScriptServices`），禁用 `unsafe`/`lock`/`try`/`goto`/Lambda/`dynamic`/自定义类型；直接加载于默认 ALC（`fumo.dyn.<name>.g<gen>.v<attempt>`，累计 >=64 次建议重启）；需 `ModelGrant.SessionCSharp` |

完整开发规范见内置技能 [`fumo-plugin-author`](src/FuFuCode.Fumo.Scripting/skills/fumo-plugin-author/SKILL.md)（`scaffold` -> `test` -> `mount` -> `call`）。

### 2. 分层 Markdown 技能（`SkillRegistry`）

- **查找覆盖顺序**：`session` > 项目 `.fumo/skills` > `.agents/skills` / `.claude/skills`（需可信项目及祖先目录）> 用户目录 `~/.fumo/skills` / `~/.agents/skills` / `~/.claude/skills` > 程序内建 `skills/`。可通过 `/skill:<名称>` 或 `skill` 元工具按需拉取，不占常驻前缀。
- **内建技能**：
  - [`fumo-plugin-author`](src/FuFuCode.Fumo.Scripting/skills/fumo-plugin-author/SKILL.md)：动态工具脚手架、沙箱限制与热卸载指南。
  - [`rich-rendering`](src/FuFuCode.Fumo.Scripting/skills/rich-rendering/SKILL.md)：FUI 富文本、LaTeX/化学/Typst、TikZ、15 种 Mermaid 与全系列图表语法速查。

### 3. MCP 客户端与认证（`McpGateway`）

- 配置源于 `<project>/.fumo/mcp.json`（需同时满足项目可信与全局 `trustProjectConfig: true`）及 `~/.fumo/mcp.json`。
- 支持 **`stdio`**（按行分隔 JSON-RPC 2.0 子进程）与 **`http`**（Streamable HTTP POST + SSE，兼容 `Mcp-Session-Id` 与 `MCP-Protocol-Version: 2025-06-18`）。
- 认证支持静态 Bearer / `tokenEnv` 及完整 **OAuth 2.0**（含本机回环 `http://127.0.0.1:<port>/callback` + S256 PKCE 或 `client_credentials`，令牌缓存于 `~/.fumo/mcp-tokens/`）；支持热差异重载、懒连接、5 分钟空闲断连与 `4` 并发池控制。

---

## 模型协议适配、思考强度与凭据链路

| `ModelApi` 协议标识 | 请求端点 | 流式、缓存与检索增强特性 | 思考 / 推理强度映射 |
| --- | --- | --- | --- |
| `openai-completions` | `{baseUrl}/chat/completions` | `stream_options.include_usage`、DeepSeek `reasoning_content` 回传、`deepseek_web_search` / `web_search` 回退 | `reasoning_effort`（`off`–`max`） |
| `openai-responses` | `{baseUrl}/responses` | `store=false`、`reasoning.encrypted_content` 与网络来源解析、`strict=false` 工具模式 | `reasoning.effort`（`max->xhigh`，不支持 `xhigh` 自动回落 `high`） |
| `anthropic-messages` | `{baseUrl}/v1/messages` | `anthropic-version: 2023-06-01`、顶层 `cache_control: {type:"ephemeral"}`、流式输入加速、思考块 `ProviderState` 原样回放 | Claude 4.6+/5/Fable/Mythos 走自适应 `output_config.effort`；旧版走 `thinking.budget_tokens`（`4k`–`48k`） |
| `google-generative-ai` | `{root}/models/{model}:streamGenerateContent?alt=sse` | 默认 `/v1beta`、`google_search` 联网检索、`thoughtSignature` `ProviderState` 回放 | `thinkingConfig.includeThoughts` + `thinkingBudget`（`2048`–`32768`） |

- **凭据查找顺序**：Windows 凭据管理器（`FuFuCode.CompatibleEndpoint.<ENV>`）-> 进程环境变量 -> 本机 Magpie 回环网关（仅限 `providerName == "Magpie"` + 回环地址 + `MAGPIE_API_KEY`，配套维护于 [`ext/fufu-magpie`](ext/fufu-magpie/README.md)）。模型目录自动探测 `GET /models`。

---

## 共享后台宿主守护进程（`FumoHost`）

桌面 App、FUI、CLI 与 AutoDev 执行器共同连接每数据根单实例的 **`FumoHost.exe`**（`src/FuFuCode.Daemon`）：

- **安全本机 IPC v2**：基于独占锁 `host/host.lock` 与 `<dataRoot>/host/endpoint.json`（含 `Pid`, `Port`, `Token`, `Protocol=2`, `Epoch`），仅监听 `127.0.0.1` 的 `/fumohost/v1` WebSocket 端点，使用常量时间 Bearer Token 校验并拒绝带 `Origin` 头的浏览器跨站请求（`403`）。
- **不断流无缝重连**：为每个活跃会话维护 `4096` 帧环形缓冲（`4–32 MiB` 自适应字节上限）；FUI 执行 `/update relaunch`、CLI 二次接入或桌面端重启均可按 `Epoch` 与游标增量重放恢复。
- **后台全时能力**：无 UI 连接时照常运行无头 `IExtension`、2 秒精度的定时计划任务（`HostScheduleRunner`）、Chrome MV3 外部浏览器中继（`HostBrowserRelayService`）、共享工作区克隆池（`HostResourcePool`）以及按需启用的自启配置（Windows `HKCU\...\Run` 或 Linux `systemd --user`）。

---

## 三大前端宿主详解：桌面 App、FUI 与 CLI

### 1. 桌面端 App（`src/FuFuCode.App`）

- **界面引擎与原生窗体**：基于 **Avalonia `12.1.3`** + **`SkiaSharp` `3.119.4`** + **`LiveMarkdown.Avalonia` `2.4.3`**，采用 WinUI Fluent v2 语义 Token、48 px 自定义标题栏（居中 `SessionIsland` 会话胶囊）、Windows Mica 半透明材质，支持软件渲染回退与 GPU 缓存限制（`MemoryProfile`）。
- **高度自由的工作区布局**：左 / 右 / 下三个可折叠带动画停靠区（窄窗 `< 1100 DIP` 自动切为抽屉浮层）、标签页任意跨区拖拽或拖出成独立**浮动窗口**（支持整栏浮动、独立置顶与窗口坐标持久化）、同会话多开同步窗口（`window.new` / `window.session`）、边栏独立**侧聊**（支持一键升为主会话）以及临时 Scratch 工作区（"不在项目中工作"）。
- **核心工作面板**：`overview`（跨项目会话树）、`files`（文件树 + 多格式只读预览，支持 Markdown/Mermaid/JSON/YAML/CSV/图文/SVG/十六进制/PDF 文本与图表扩展）、`changes`（工作区 Git 或单会话口径代码 Diff）、`notifications`（通知中心与 Windows Toast 审批回调）、`local-review`、内置浏览器 `browser`（Windows）及 Graph 辅助面板。
- **21 个设置大类（23 个子页）与全局命令面板（`Ctrl+K` / `Ctrl+Shift+P`）**：统一索引全部功能动作、打开中会话与设置项；支持单实例激活互斥与系统托盘常驻（`CloseToTray`、最近/置顶会话切换、主题色调色盘）。
- **内置 WebView2 浏览器与 Browser-Use 防护**：各标签页独占隔离 `CoreWebView2Controller` + HWND 容器，受 `BrowserMemoryGovernor`（默认热页签上限 `3`、WebView2 总内存配额 `500 MB`、2 分钟休眠 / 5 分钟回收）管控；站点规则（允许/询问/拒绝）、`EnableFullCdpAccess` 与 `browser_evaluate` 二次门禁、敏感点击（提交/支付/删除）与回车输入强制人工确认。

### 2. 全屏终端工作台 FUI（`src/FuFuCode.Fui`）

独立轻量终端工作台，完整按键与功能手册见 [`src/FuFuCode.Fui/README.md`](src/FuFuCode.Fui/README.md)：
- **全能终端富呈现**：80 ms 刷新周期的差异终端画布；严格按 CJK 显示宽度对齐的 GFM 增强表格（支持 `||`/`^^` 合并与格内公式）、警告块/脚注/目录/`<details>`；**2x SSAA LaTeX**（`CSharpMath.SkiaSharp` + mhchem `\ce{...}` + 有界宏展开）、**Typst**、**纯 C# TikZ**、**15 种 Mermaid 图型**、内建 **Graphviz DOT / Vega-Lite / Plot / Mindmap / WaveDrom / Relation / Decision Tree / Venn / UpSet** 矢量图表；基于 240 色中位切分 + Floyd-Steinberg 抖动的 **SIXEL / 真彩半块图像直接渲染**（覆盖 `PNG`/`JPEG`/`WebP`/`GIF`/`SVG`/`QOI`/`TGA`/`HDR`/`DDS` 及 Windows WIC `HEIC`/`AVIF`/`JXL`/`RAW`）及 `<audio>`/`.wav` 卡片。
- **效率工作流**：多页签并发会话与后台唤醒指示；**37 条斜杠命令**（`/connect`、`/mode`、`/model`、`/thinking`、`/resume [tree]`、`/fork`、`/move`、`/compact`、`/kernel [reload|rollback]`、`/capabilities`、`/extensions`、`/steer`、`/queue`、`/jobs`、`/diff`、`/attach`、`/paste`、`/transcript`、`/copy`、`/retry`、`/history`、`/tools`、`/plan`、`/context`、`/panel`、`/settings`、`/doctor [terminal]`、`/update` 等）；双套 Enter 方案（Enter 换行 / Enter 发送）；17 个可重绑安全快捷键与 **Vim 子集模式**；`@路径` 补全、`Ctrl+Space` 词补全、`:emoji:` 短码、kill ring、OSC 8 超链接与 OSC 52/777/9 集成。

### 3. 命令行客户端 CLI（`src/FuFuCode.Cli`）

适用交互式终端会话、CI 管道集成、JSON 结构化读写与跨进程控制（退出码：`0` 成功、`2` 参数错误、`3` 运行错误、`130` 中断）：

```text
fufucode [chat] [PROMPT]             单轮问答/管道读取或交互式 REPL（--new, -c, -r, -m, -y, --plan, --permission-mode, --max-turns, --thinking, --checkpoints, --project, --session, --app-data, --json）
fufucode status [--json]             查看当前端点、会话、工具链与扩展只读状态
fufucode commands [--json]           输出命令与能力目录
fufucode open [PATH] [--session ID]  拉起桌面端并直达目标项目/会话
fufucode sessions <subcommand>       list | show [--live|--offline] | fork | export (--format md|json) | rename | delete | import-claude
fufucode approve <subcommand>        list | accept <id> [value] | reject <id>（跨进程处理 FumoHost 待审批请求）
fufucode models <subcommand>         list | set <provider/modelId> | thinking [level]
fufucode settings <get|set> [k] [v]  配置模型、思考等级、主题、代理、端点凭据、fumo.* 与 security.* 策略
fufucode runtime <subcommand>        status | install <node|bun|python|git-bash> --from <zip|url> [--sha256] | remove
fufucode extensions <subcommand>     status | enable | disable | reset <id>（别名 ext）
fufucode changes <list|diff>         查看工作区或当前会话口径代码差异
fufucode usage show                  显示端点报告的真实 Token 用量统计
fufucode graph <subcommand>          AutoDev 任务图操作（init, input, scan, status, organization, metrics, gates, run, advance, deliver, verify-goal, veto, mcp ...）
fufucode browser-relay <subcommand>  install | sync | status | pair | devices [list|revoke] | serve | native-host
fufucode host <subcommand>           status | start | stop | restart | log | autostart [status|enable|disable]
fufucode update [check|apply]        校验 SHA-256 并原子升级组件（--component all|fui|host|cli|app）
fufucode diag export [PATH]          导出脱敏诊断数据包
fufucode ui <subcommand>             snapshot | screenshot | invoke | click | focus | toggle | set（经可选插件 tool.headless-ui）
```

---

## AutoDev 任务图、`FuFuReFS` 与盲审系统

### 持久化 Graph DAG 编排与工作区池（`src/FuFuCode.AutoDev` + `vendor/FuFuReFS`）

- **状态权威与分工**：以 SQLite schema v3（`<dataRoot>/auto-dev/rebirth/<sha12>/kernel.db`）管理 `ProjectLead`、`ScopeLead`、`Executor` 三级组织角色与 **27 个宿主侧 Graph 工具**（支持 `GraphMcpServer` stdio JSON-RPC 及 `FumoHost` 工具桥，按角色裁剪暴露），提供通知/请求邮箱、监督门禁、参数微调与受测结构重组。
- **零拷贝隔离工作区池**：每个工单运行通过 `WorkspaceService` 独占隔离副本：
  - 若宿主位于 Windows **ReFS Dev Drive**，`DevDriveHistory` + `WorkspacePool` 调用 **`FuFuReFS.ReFS.CloneDirectory`** 实现同卷写时复制区块克隆、满 `4000` 次自动基线轮转、预热池复用与 POSIX 自底向上并行快速删库。
  - 普通 NTFS 与 Linux 环境下无感回退到游离 `git worktree`。
- **受管验证、集成与独立盲审**：
  1. 执行端通过 `graph_propose_validation` 申报命令（禁止自行运行伪造通过），经用户授权后由 `ManagedValidation` 在严格指纹保护下实测校验。
  2. `ManagedGitIntegration` 持全局 `autodev-integration.lock`，在仓外临时目录（`auto-dev/integration/integration-<txId>`）对 `refs/heads/autodev/integrated` 执行三路合并与合并后二次验证，冲突自动转为修复工单；正式并入当前分支需单独 `publicationGate` 人工放行。
  3. **独立模型盲审**：满足 `gates.independentReview` 策略时，系统新开完全隔离的**无工具盲审 `FumoHost` 会话**（`ToolEffect.None`、`ModelGrant.None`、`BlockAllTools: true`、单轮次且支持强制异构模型），仅注入不可变目标、验收条文、`ContractHash` 与完整 `git diff`。

### 局部只读盲审（`src/FuFuCode.LocalReview`）

面向 `Workspace`、`Staged`、`Commit`、`Range` 四种作用域的确定性 Diff 审查管线：
- 在严格 UTF-8 预算（单文件 `64 KiB`、总量 `512 KiB`、预留 `8 KiB`）下捕获不可变 `GitDiffSnapshot`，被裁切遗漏文件如实记入 `UnreviewedPaths`（未全覆审绝不谎报 `NoFindings`）。
- 审查完成前再次校验工作区新鲜度（`IsFreshAsync`），逐条核对发现的 `path` 与 `1-based` 行号是否落入原始快照，并导出 `fufucode.local-review.v1` JSON 与 Markdown 报告。

---

## `sdk: 2` 插件与扩展生态（`ext/`）

FuFuCode 通过统一的 **`sdk: 2`** 清单（`manifest.json`）+ 可逆 `IExtensionScope`（LIFO 自动回收）管理扩展：无头核心组件运行在 `FumoHost` 侧（严格禁止引用 `Avalonia`），跨端配置/面板走纯数据契约，仅桌面画布通过 `faces.app` 接入 `FuFuCode.App.ExtensionUi`；构建与打包阶段由 `plugins-catalog.psd1` 剥离全部宿主共享 DLL，彻底杜绝程序集版本漂移。

| 目录 | 扩展 ID | 版本 | 入口形态 | 功能概述 |
| --- | --- | --- | --- | --- |
| [`ext/browser-use`](ext/browser-use/) | `agent.browser-use` | `1.0.0` | `fumo` | 注入 13 个内嵌 WebView2 自动化工具 + 3 个 Chrome/Edge 外部桥工具与状态面板 |
| [`ext/computer-use`](ext/computer-use/) | `agent.computer-use` | `1.3.0` | `fumo` | 6 个 Windows 桌面操控工具（截屏、键鼠、观察、等待、能力查询）与可选虚拟光标 |
| [`ext/cron`](ext/cron/) | `automation.cron` | `1.0.0` | `fumo` | 为 `FumoHost` 提供基于 `scheduled-tasks.json` 的定时/巡检任务存储与管理面板 |
| [`ext/diagram-drawio`](ext/diagram-drawio/) | `diagram.drawio` | `1.0.0` | `fumo` | 纯 C# 解析并渲染 `drawio`/`mxgraph` 围栏及 `.drawio*` 文件（[说明](ext/diagram-drawio/README.md)） |
| [`ext/diagram-plantuml`](ext/diagram-plantuml/) | `diagram.plantuml` | `1.0.0` | `fumo` | 纯 C# 离线 PlantUML 矢量渲染器 + 可选本机 CLI 回退（[说明](ext/diagram-plantuml/README.md)） |
| [`ext/headless-ui`](ext/headless-ui/) | `tool.headless-ui` | `1.0.0` | `bin` (`ui`) | 基于 `Avalonia.Headless` 的独立可执行程序，支撑 `fufucode ui` 无头截图与控件驱动 |
| [`ext/interactive-ui`](ext/interactive-ui/) | `chat.interactive-ui` | `1.0.0` | `faces.app` *(随包)* | 将消息中的 ```` ```ui ```` JSONL 围栏渲染为原生滑块、选择器、开关、评分、表格等交互控件（[说明](ext/interactive-ui/README.md)） |
| [`ext/layerfs`](ext/layerfs/) | `workspace.layerfs` | `1.0.0` | `fumo` + `faces.app` | 基于 WSL2 + Linux Docker Engine 的 LayerFS v1.1.0 隔离沙箱工作区集成（[说明](ext/layerfs/Core/README.md)） |
| [`ext/memory`](ext/memory/) | `tool.memory` | `1.0.0` | `fumo` | 会话记忆笔记本（`memory/MEMORY.md`），提供 `memory_save`（带敏感信息扫描）与 `memory_forget` |
| [`ext/performance-monitor`](ext/performance-monitor/) | `performance.monitor` | `1.0.0` | `fumo` + `faces.app` *(随包)* | 全链路性能剖析：Span 追踪、JSONL 采样、时间线/矩形树图/异常规则面板（`perf` 页） |
| [`ext/reverse-lab`](ext/reverse-lab/) | `tool.seep-reverse-lab` | `1.0.0` | `fumo` | 对接 Seep Reverse Lab（radare2 / JADX / Apktool / Frida）Python MCP 与本地中继（`127.0.0.1:17890`） |
| [`ext/sketch`](ext/sketch/) | `tool.sketch` | `1.0.0` | `faces.app` | 在输入栏添加“绘制草图”手绘画板（`SketchCanvas`），导出 PNG 作为图片附件发送模型 |
| [`ext/speech`](ext/speech/) | `service.speech-synthesis` | `1.0.0` | `fumo` | 基于 Windows `SAPI.SpVoice` 的语音朗读服务（支持语速、音量调节与暂停/恢复） |
| [`ext/terminal`](ext/terminal/) | `workspace.terminal` | `2.0.1` | `faces.app` | 集成 ConPTY 伪终端工作区面板（支持全屏 TUI、IME 输入法、滚动检索与剪贴板） |
| [`ext/browser-extension-src`](ext/browser-extension-src/) -> [`ext/browser-extension-mv3`](ext/browser-extension-mv3/) | `FuFuCode Browser Assistant` | `2.1.0` | Chrome/Edge MV3 | 零静态注入浏览器伴随扩展：Side Panel + 三栏控制台、Native Messaging 免密直连与配对码中继、Inspect Pro、F12 HAR/报错脱敏抓包、Teach 录制与 GIF 导出（[说明](ext/browser-extension-mv3/README.md)） |
| [`ext/fufu-magpie`](ext/fufu-magpie/) | `fufu-magpie` | `0.2.0` | Magpie Agent | 将 Magpie 选择的模型、思考等级与本地网关同步写入 FuFuCode 根 `settings.json`（[说明](ext/fufu-magpie/README.md)） |

*(其余历史/实验性第三方后端适配代码及皮肤试验已统一隔离在 `ext/future/`，默认不加入解决方案、不构建也不打包。)*

---

## 解耦安装拓扑与用户数据目录（`AppDataLayout`）

### 安装根目录布局与原生 C 宿主（`tools/`）

标准安装与发行归档采用 `cli\dotnet\` 共享唯一 `.NET 11` 运行时，其中 `fui\` 与 `host\` 支持会话运行期间不停机热切换：

```text
<InstallRoot>/
├── FuFuCode.exe                  # GUI/控制台自适应根启动器 (tools/fufucode-launcher/fufucode.c)
├── FuFuCode.cmd / .ps1           # Shell 启动包装
├── cli/
│   ├── FuFuCode.Cli.exe          # 进程内 hostfxr 原生加载器 (tools/fufucode-dotnet-host/host.c)
│   ├── fufucode.exe              # 同一二进制，完整命令名
│   ├── ffc.exe / ffc.cmd         # 同一二进制，CLI 简写
│   └── dotnet/                   # 全端共享的唯一 .NET 11 运行时
├── fui/
│   ├── fui.exe                   # 原子读取 current.txt 跳转目标版本
│   ├── current.txt               # -> versions\<id>\fui.dll
│   └── versions/<id>/            # 版本化载荷目录
├── host/
│   ├── FumoHost.exe              # 原子读取 current.txt
│   ├── current.txt               # -> versions\<id>\FumoHost.dll
│   └── versions/<id>/
├── app/
│   ├── FuFuCode.App.exe + dlls   # ReadyToRun，禁用裁剪保障运行期插件兼容性
│   ├── build-info.json
│   └── extensions/browser-extension-mv3/
├── ext/<plugin-id>/              # 顶层共享扩展目录，App / FUI / CLI 平级加载
├── licenses/                     # 运行时与第三方许可清单
└── integrity-native.sha256.json
```

`host.c` 与 `fufucode.c` 均支持在 `<InstallRoot>\data-root.txt` 指定自定义数据根以构建绿色便携版；默认 Windows 位于 `%LOCALAPPDATA%\FuFuCode`，Linux 位于 `$XDG_DATA_HOME/FuFuCode`（或 `~/.local/share/FuFuCode`），也可经环境变量 `FUFUCODE_DATA_ROOT` 随时覆盖。

### 运行期用户数据根目录（`<dataRoot>`）

```text
<dataRoot>/
├── settings.json                 # 全局设置、模型端点（不存明文密钥）与安全开关
├── security.json                 # 文件/命令/网络规则、ModelGrants、写入隔离配置
├── mcp.json                      # 全局 MCP 服务声明
├── desktop.db                    # SQLite 项目信任决策、工作区与会话索引
├── sessions/<projectId>/fumo/    # 只追加 *.jsonl 日志 + .jsonl.assets/ + .subagents.json + .locks/
├── workspace-history/            # 各工作区对应的影子 Git 检查点仓库
├── extensions/<id>/              # 扩展持久化数据（启用状态于 agent/extensions.json）
├── runtime/<id>/                 # 按需托管的外部工具链（node / bun / python / git-bash）
├── host/                         # endpoint.json、host.lock、host.log
├── fui/settings.json             # FUI 独立外观与按键设置
├── auto-dev/                     # rebirth/<sha12>/kernel.db、workspaces/、validation/、integration/
├── tools/ & skills/              # 全局动态工具与自定义技能
├── webview/                      # WebView2 用户数据目录
├── exports/ & logs/ & updates/   # 导出报告、日志与待生效更新包暂存
└── workspace/                    # “不在项目中工作”的 Scratch 临时工作区
```

---

## 源码构建、打包、离线测试与 CI

### 前置依赖

- **核心编译**：[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)（`11.0.100+`，见 [`global.json`](global.json)）与 **Git**。
- **测试与打包可选**：**PowerShell 7（`pwsh`）**；构建原生 C 宿主需 **MinGW（`gcc` + `windres`）** 或 **MSVC（`cl` + `rc`）**；生成 Windows 安装器需 **Inno Setup 6**；编译浏览器 MV3 扩展或运行 JS 测试需 **Bun** / **Node.js**。

### 常用构建与运行命令

```sh
git clone https://github.com/iron-water/FuFuCode.git
cd FuFuCode

# 全量构建核心、多端宿主、全部扩展与测试套件
dotnet build FuFuCode.sln -c Release

# CLI 无模型冒烟
dotnet run --project src/FuFuCode.Cli -- status --json

# 从源码直接启动 FUI 或桌面 App
dotnet run --project src/FuFuCode.Fui -- --project .
dotnet run --project src/FuFuCode.App

# 并行编译扩展，或打包 Windows/Linux 解耦发行版
dotnet build build/Plugins.Build.csproj -c Release
pwsh -NoProfile -File scripts/packaging/package-native.ps1 -RuntimeIdentifier win-x64
```

### 离线回归测试（`scripts/test-offline.ps1`）

仓库测试套件主要为自带夹具与 `FUFUCODE_DATA_ROOT` 隔离的独立可执行测试程序，**全程不依赖联网或付费模型额度**：

```sh
# 一键全量离线回归（27 个 .NET 套件 + 工作区 10,000 次压测 + JS/Bun + 打包自检）
pwsh -NoProfile -File scripts/test-offline.ps1

# 跳过构建定向单跑某个套件
pwsh -NoProfile -File scripts/test-offline.ps1 -NoBuild -Suite FuFuCode.Security.Tests

# 运行桌面端 Avalonia 无头自测集
dotnet run --project tests/FuFuCode.App.SelfTest -c Release -- --selftest

# 构建与测试 Chrome MV3 扩展及 Magpie 插件
(cd ext/browser-extension-src && bun run typecheck && bun run build && bun test)
node --test ext/fufu-magpie/tests/fufucode.agent.test.js
```

### GitHub Actions 自动化流水线

- **[`.github/workflows/privacy-guard.yml`](.github/workflows/privacy-guard.yml)**：确定性正则与路径防漏守卫（`scripts/ci/privacy-guard.ps1`）+ SHA-256 校验的 **Gitleaks `8.30.1`** 全历史扫描。
- **[`.github/workflows/release.yml`](.github/workflows/release.yml)**：依据 [`build/Version.props`](build/Version.props) 的 `X.Y.Z` 版本号自动决策：
  - **Patch（第 3 位变更）**：仅提交补丁，不触发 Release。
  - **Minor（第 2 位变更）**：构建并发布 **Windows x64** 资产（Setup 安装包、绿色 Zip、PDB 符号、可选插件集、`feed.json`、`SHA256SUMS.txt`）并回读 GitHub API SHA-256 核验后转正公开。
  - **Major（第 1 位变更）**：先运行 Linux 离线回归检查，通过后双端构建并发布 **Windows x64 + Linux x64** 资产。

---

## 隐私语义与使用边界

- **本地优先 ≠ 离线隔离**：进入模型对话的提示词、选定代码片段与工具执行输出会发送到你自行配置的模型端点及启用的 MCP 服务。
- **未脱敏原文日志**：为了保证 `recall` 精确回溯与重放一致性，FUMO 本机 `.jsonl` 事件日志记录原文（可能包含源码片段、命令结果或标准输出中出现的敏感字符），外发或导出诊断时请使用 `fufucode diag export` 或先自行核对记录。
- **检查点与审批边界**：`workspace_restore` 仅还原工作区文件，**无法回滚已启动进程、数据库写盘或外部网络副作用**。**交互式工具审批不等于安全沙箱**，面对不可信仓库请启用 Windows 写入隔离或系统级容器边界。

---

## 开源许可

本项目以 [MIT License](LICENSE) 开源；上游第三方组件与运行时声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
