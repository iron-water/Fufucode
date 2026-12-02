<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/icon/icon-light.svg" />
  <img src="assets/icon/icon-128.png" alt="Fufucode" width="88" height="88" />
</picture>

# Fufucode

**基于 .NET 10 与 C# 构建的本地优先 AI 编程与多智能体工作台**

以零外部运行时依赖的纯 C# 原生内核 **FUMO** 为核心，一套底座支撑 **桌面 GUI**、**全屏交互终端（`FUI`）** 与 **无头 CLI** 三大同级宿主，并通过独立的 **`ext/`** 统一承载跨端共享插件与浏览器扩展。

[![Offline Tests](https://github.com/iron-water/Fufucode/actions/workflows/offline-tests.yml/badge.svg)](https://github.com/iron-water/Fufucode/actions/workflows/offline-tests.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Avalonia 12](https://img.shields.io/badge/Avalonia-12-8B44AC)](https://avaloniaui.net/)
[![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0078D4)](#快速开始)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

[English](README.md) · **简体中文**

</div>

---

## 为什么选择 Fufucode

**安全立场：** FUMO 默认以你当前系统账号的完整权限运行，审批不是沙箱。请只打开可信项目、启用可信插件；命令及其后果由你负责。本机会话历史可能含有明文凭据。

主流 AI 编程工具往往捆绑沉重的 Node / Electron 运行时，或将体验绑定在单一界面与单一模型协议上。**Fufucode** 选择了一条更克制、可控的工程路线：

- **零外部依赖的纯 C# 原生内核（`FUMO`）** — [`src/Fufucode.Fumo`](src/Fufucode.Fumo) **仅依赖 .NET 10 BCL**，无需预装 Node.js、Python 或任何第三方 CLI 即可运行完整编程会话。
- **三套原生模型线协议** — 内置 **OpenAI Chat Completions**（`openai-completions`）、**OpenAI Responses**（`openai-responses`）与 **Anthropic Messages**（`anthropic-messages`）流式客户端，支持 6 档推理/思考强度（`off` / `low` / `medium` / `high` / `xhigh` / `max`）。
- **三大同级宿主，共享同一运行时与会话** — 同时提供 **桌面客户端（Avalonia 12 Fluent 2 GUI）**、**独立全屏终端（`FUI`）** 以及 **脚本化无头 CLI（`fufucode`）**。打包产物共享唯一的 `.NET 10` 运行时（`cli/dotnet`），通过 SQLite WAL 与合作式会话租约实现跨端共享会话，并将跨端插件与浏览器 MV3 扩展统一收拢在 [`ext/`](ext)。
- **宿主内建的多智能体 AutoDev** — 内建 Graph 与 Mail 协作式自动开发工作台（`src/Fufucode.AutoDev`），支持清晰的角色分工、可调监督分级、策略门控与可追溯的证据交接。
- **统一安全中心与审批门禁** — 提供路径规则、按会话授权命令起始目录、内容扫描与审计日志。工作区历史独立于安全设置。
- **小核心 + 统一 `ext/` 插件体系** — **Pi**、**OMP**、**Claude Code**、**Codex**、**DeepSeek Harness** 五大可选第三方后端、浏览器/桌面操控、微虚拟机/Docker 沙箱、工作区工具、5 套可选视觉皮肤以及 Chrome/Edge MV3 浏览器扩展统一归拢在独立于 `app`、`cli`、`fui` 的 `ext/` 目录中，支持 SHA-256 校验按需分发；缺失插件时如实报错，绝不静默回退到其他引擎。

---

## 整体架构

```mermaid
flowchart TB
    subgraph Surfaces["三大同级产品宿主"]
        APP["桌面端 App<br/>(Avalonia 12 · Fluent 2 GUI)"]
        FUI["独立终端 FUI (fui)<br/>(全屏交互式 TUI 工作台)"]
        CLI["无头 CLI (fufucode)<br/>(单次执行 · REPL · --json · 共享 cli/dotnet)"]
    end

    subgraph Platform["共享应用平台"]
        CORE["Fufucode.Core<br/>会话存储 (SQLite WAL) · 审批门禁 · 插件宿主 · 工具链 · 更新"]
        AUTO["Fufucode.AutoDev<br/>Graph 动态编排 · Mail 协商 · 门控与验证"]
    end

    subgraph Engines["智能体内核与统一扩展层 (ext/)"]
        FUMO["FUMO（默认 · 内置）<br/>纯 C#（仅依赖 .NET 10 BCL）<br/>OpenAI Completions / Responses · Anthropic Messages<br/>内置工具 · 跨平台 Shell · MCP · Skills · 安全中心 · 实时异步插话"]
        EXT["统一扩展层 (ext/)<br/>跨 App/FUI 共享 .NET 插件 · 可选后端 (Pi / OMP / Claude / Codex / DSH)<br/>browser-extension-mv3 · magpie-agent-fui · 沙箱与皮肤包"]
    end

    APP & FUI & CLI --> CORE
    APP & CLI --> AUTO
    CORE --> FUMO
    CORE -.->|按需加载| EXT
```

---

## 三大产品形态与统一扩展层（`ext/`）

| 层级 | 入口 | 核心定位 |
| --- | --- | --- |
| **桌面端 App** | `Fufucode.App` | 主力 GUI 工作台：流式时间线、回合结束自动收起的思考块与工具卡片、审批门禁、Graph / Mail 自动开发、文件预览、Git 差异审查、插件市场、多套皮肤以及性能与内存开关。 |
| **独立终端 FUI** | `fui` | 独立全屏终端工作台，具备 GUI 级交互控件、60 个 Slash 命令、富文本 Markdown / Mermaid / LaTeX / 图片直接渲染、双侧栏以及与桌面端互通的共享会话。详见 [FUI 文档](src/Fufucode.Fui/README.md)。 |
| **无头 CLI** | `fufucode` | 面向自动化与脚本的单次执行、stdin 管道输入、逐行 REPL、`--json` 结构化输出、确定性退出码（`0`/`2`/`3`/`130`）、会话导出/导入以及运行时与插件包管理。 |
| **统一扩展层** | `ext/` | 独立于 `app`、`cli`、`fui` 之外的插件聚拢层：集中承载对 App 与 FUI 平级复用的 `.NET` 插件、可选后端适配器、[Chrome/Edge MV3 浏览器扩展](ext/browser-extension-mv3/README.md) 以及外部宿主集成。 |

### 默认内核 FUMO 核心特性

- **内置工作区工具集**：`read_file`、`write_file`、`edit_file`、`list_dir`、`grep_search`（支持分页与遵循 `.gitignore` 的会话级文件索引）、`glob_files`、`run_command`、`update_plan`。
- **多解释器跨平台 Shell**：Windows 默认 **PowerShell 7（`pwsh`）**（自动顺延 Windows PowerShell 5.1 → `cmd.exe`，同时支持 Git Bash）；Linux 支持 `sh` / `bash` / `pwsh`。
- **实时异步插话与上下文压缩**：长耗时命令运行中插话可直接将命令转入后台并立即进入下一轮对话；支持手动与自动上下文压缩。
- **MCP 与 Markdown Skills**：原生内置 Model Context Protocol（`McpClient` / `McpGateway` / `McpOAuth`）与 Markdown 技能发现。

### 独立终端 FUI（`fui`）亮点

- **GUI 级终端控件**：完整交互弹窗（`select` / `input` / `editor` / `confirm`）、行内开关胶囊、可拖动滑条、分段芯片、复选批量移除、可拖动对话/选择器滚动条以及可拖动输入框高度分割线。
- **现代终端富媒体渲染**：CJK 与 Emoji 显示宽度精准对齐的 GFM 表格、多语言代码高亮、2D Unicode Mermaid 图表（`flowchart`、`sequenceDiagram`、`stateDiagram`、`classDiagram`、`erDiagram`、`xychart`）、SIXEL 内联图片渲染（无 SIXEL 时自动降级 TrueColor 半块渲染，覆盖 PNG / JPEG / WebP / GIF / SVG / QOI / TGA / HDR 及 Windows WIC 格式），以及透明背景的 LaTeX 数学公式排版。
- **高效交互与桌面协同**：60 个 Slash 命令 + 16 项可自定义安全快捷键、可调宽左右双侧栏与 1:1 会话刻度预览、Vim 模式、`@path` 与剪贴板贴图、`!<cmd>` / `!!<cmd>` 内联命令、遵循桌面端「分区 → 项目 → 会话」三级归属的 `/move` 跨项目会话迁移，以及支持热重载的 JSONC 配置。
- **Magpie 集成**：内置独立的 Magpie Agent 插件，位于 [`ext/magpie-agent-fui/`](ext/magpie-agent-fui/README.md)。

---

## 快速开始

### 方式一：下载预编译安装包（Windows x64）

前往 [GitHub Releases](https://github.com/iron-water/Fufucode/releases) 获取对应渠道的安装包：

| 安装包 | 下载体积 | 安装后占用 | 运行环境要求 | 渠道 |
| --- | ---: | ---: | --- | --- |
| `Fufucode-Native-Setup.exe` | ~50 MB | ~154 MB | 无（自包含） | 正式版 |
| `Fufucode-Native-Slim-Setup.exe` | ~12 MB | ~38 MB | [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) | 正式版（瘦身） |
| `Fufucode-Test-Setup.exe` | ~50 MB | ~154 MB | 无（自包含） | 实验性测试渠道 |

> **与正式版并存的测试渠道**：`Fufucode-Test-Setup.exe` 拥有独立的 AppId、安装目录（`%LocalAppData%\Programs\Fufucode Test`）、数据根目录（`%LocalAppData%\FufucodeTest`）、协议（`fufucode-test:`）与单实例锁，可与正式版同时安装运行、互不干扰。安装包默认**不进行 IL 裁剪**，以确保按需安装的 `.NET` 插件稳定加载。

### 方式二：从源码构建与运行（Windows / Linux）

#### 环境要求

- **系统**：Windows 10+（x64）或 Linux（x64）
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** 与 **Git**
- **可选**：PowerShell 7（`pwsh`，用于运行离线回归测试与打包脚本）；仅当启用对应可选后端或工具插件时，才需要 Node.js、Bun、Python、Git Bash 或第三方后端 CLI。

#### 构建

```bash
git clone https://github.com/iron-water/Fufucode.git
cd Fufucode

# 仅构建桌面端（日常快速迭代）
dotnet build src/Fufucode.App/Fufucode.App.csproj -c Debug

# 或构建完整解决方案
dotnet build Fufucode.sln -c Release
```

#### 启动任意产品宿主

```bash
# 1. 桌面端 App（Avalonia GUI）
dotnet run --project src/Fufucode.App

# 2. 独立全屏终端 FUI
dotnet run --project src/Fufucode.Fui -- --project /path/to/repo

# 3. 无头 CLI
dotnet run --project src/Fufucode.Cli -- "概述当前仓库的架构分层"
```

### 方式三：Linux 用户级打包与安装

在 Linux（或 WSL2）下，可直接打包包含 `cli/`（托管共享 .NET 10 运行时）、`app/`、`fui/` 与无 root 安装脚本的 `.tar.gz` 压缩包：

```bash
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.3 -RuntimeIdentifier linux-x64

tar -xzf out/Fufucode-1.4.3-linux-x64.tar.gz
cd fufucode-linux-x64
./install.sh                  # 安装至 ~/.local/lib/fufucode，并在 ~/.local/bin 链接 fufucode 与 fui
# ./install.sh --uninstall    # 卸载程序文件，绝不触碰用户数据（~/.local/share/Fufucode）
```

---

## CLI 速查

`fufucode` 面向脚本与流水线设计：传入 `--json` 时结构化数据严格输出至 `stdout`，提示与诊断信息写往 `stderr`；退出码固定为 `0`（成功）、`2`（参数错误）、`3`（运行错误）、`130`（中断）。

```bash
# 对话与逐行 REPL
fufucode "解释会话持久化与租约机制"
fufucode -c                                      # 继续当前目录最近一次会话
fufucode --backend claude --new "审查当前改动"     # 显式指定可选后端插件
git diff | fufucode "审查这份差异"                # 从 stdin 管道传入上下文

# 会话、模型与设置
fufucode sessions list --json
fufucode sessions show <id>                      # 默认离线读取，避免抢占活动租约（--live 读实时状态）
fufucode sessions export <id> --format md -o session.md
fufucode sessions import-claude --all            # 导入本机 Claude Code 历史会话
fufucode models list
fufucode settings get --json

# 后端、运行时、插件与诊断
fufucode backends list
fufucode runtime status                          # 查看 node / bun / python / git-bash / nvx / 各后端状态
fufucode plugins status                          # 查看已安装插件载荷
fufucode changes list --scope workspace
fufucode diag export                             # 导出脱敏诊断包

# 带 SHA-256 校验的运行时与插件安装
fufucode runtime install pi --from Fufucode-Pi-Runtime.zip --sha256 <hex>
fufucode plugins install backend.claude --from backend.claude-1.0.0.zip --sha256 <hex>
```

---

## 后端与插件生态（`ext/`）

Fufucode 坚持“小核心 + 真实插件包”，全部可选插件与扩展集中归拢于 [`ext/`](ext)（分发目录见 [`scripts/packaging/plugins-catalog.psd1`](scripts/packaging/plugins-catalog.psd1)）：

| 分类 | 插件 ID | 默认随包 | 能力说明 |
| --- | --- | --- | --- |
| **核心内建** | `core.csharp`（FUMO）、`AutoDev` | 内建 | 纯 C# 原生智能体内核 + 宿主内建 Graph / Mail 多智能体自动开发 |
| **随包默认启用** | `chat.interactive-ui`、`performance.monitor` | 是 | 将 ` ```ui ` 渲染为原生交互组件（[说明](ext/Fufucode.Plugins.InteractiveUI/README.md)）与逐回合性能瀑布图监控 |
| **可选第三方后端** | `backend.pi`、`backend.omp`、`backend.claude`、`backend.codex`、`backend.dsh` | 按需安装 | 分别对接 Pi RPC、Oh My Pi、Claude Code（`stream-json`）、Codex（`exec --json`）与 DeepSeek Harness |
| **智能体能力与沙箱** | `workspace.subagents`、`agent.browser-use`、`agent.computer-use`、`sandbox.nvx`、`workspace.layerfs` | 按需安装 | 子代理工作树证据交接、WebView2 CDP 网页操控、Windows 桌面操控、WHP/OpenVMM 微虚拟机（`nvx`）及 WSL2+Docker 沙箱副本（[LayerFS 说明](ext/Fufucode.Plugins.LayerFs/README.md)） |
| **工作区与工具扩展** | `workspace.browser`、`workspace.terminal`、`workspace.library`、`workspace.local-review`、`tool.memory`、`tool.sketch`、`tool.seep-reverse-lab` | 按需安装 | 内置 WebView2 浏览器、ConPTY 终端、资料库、只读 Git 审查、跨会话 Markdown 记忆、输入栏草图与 Seep 逆向工作台 |
| **浏览器扩展** | `browser-extension-mv3` | 扩展目录 | Chrome / Edge Manifest V3 协同插件（[说明](ext/browser-extension-mv3/README.md)），提供网页正文引用、DOM 元素拾取与真实登录态操控 |
| **后台服务与定时** | `automation.cron`、`service.speech-synthesis` | 按需安装 | 用户定时任务（Heartbeat / Cron）与系统 TTS 语音朗读 |
| **可选视觉皮肤** | `skin.aero`、`skin.metro`、`skin.material3`、`skin.luna`、`skin.liquidglass` | 按需安装 | 内置默认为 **Fluent 2**；市场提供 Vista/7 Aero、Metro、Material 3、XP Luna 与 Skia SKSL 液态玻璃皮肤 |

---

## 性能、内存与后台驻留

### 性能与内存开关

默认配置以高流畅度为优先。可在 **设置 → 性能与内存**（`performance`）按需开启低内存选项：

| 开关 | 效果 | 生效时机 |
| --- | --- | --- |
| **软件渲染** | 跳过 ANGLE / D3D 与 GPU 驱动栈（Windows 实测空闲工作集可降低约 130–140 MB） | 重启后生效 |
| **关闭视觉特效** | 停用毛玻璃/模糊亮度采样与重型过渡动效 | 立即生效 |
| **减少终端回滚** | ConPTY 终端历史缓冲由 1500 行降至 500 行 | 新建终端生效 |
| **浏览器后台降内存** | 后台标签页延迟创建 WebView2 并启用 `MemoryUsageTargetLevel.Low` | 下次切换标签生效 |

长会话时间线默认仅渲染**最近 20 条记录**，历史内容保留在内存中并通过 **加载更早** 按需展开；折叠状态的工具分组不会实例化内部卡片，折叠工具输出在展开前仅排版首 20 行与末 10 行。

### 后台运行与系统托盘

默认关闭窗口即退出程序。开启 **设置 → 其他 → 后台运行与托盘** 后，关闭窗口会保留主进程、活动会话与后端子进程在系统托盘持续运行。同一数据根目录仅运行单个实例；再次启动时会自动唤起已有窗口（含托盘隐藏状态）。

---

## 测试与打包

### 离线回归测试

`tests/` 下的测试项目大多为独立可执行测试套件（非 `dotnet test`）。在 Windows 与 Linux 下均可运行：

```bash
pwsh scripts/test-offline.ps1                                         # 运行全部离线回归套件
pwsh scripts/test-offline.ps1 -NoBuild -Suite Fufucode.Security.Tests # 定向运行单个套件
```

在线模型与真实项目探测会自动排除；假子进程、临时 Git 仓库与本机回环 HTTP 夹具均完全离线运行。GitHub Actions 通过 [`.github/workflows/offline-tests.yml`](.github/workflows/offline-tests.yml) 在 Ubuntu 上持续验证跨平台离线回归。

### 打包与冒烟验证

```bash
# Windows 正式渠道安装包（需安装 Inno Setup 6 与 MinGW 以编译原生启动器）
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.3
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.3 -FrameworkDependent

# 并存测试渠道安装包（推送匹配 v*-test.* 的标签也会自动触发 GitHub Actions 发布 prerelease）
pwsh scripts/packaging/package-test.ps1 -AppVersion 1.4.3-test.1

# 独立便携单文件 FUI
pwsh scripts/packaging/publish-fui.ps1 -RuntimeIdentifier win-x64

# 打包可选外部工具链（pi / node / bun / python / git-bash）
pwsh scripts/packaging/package-toolchain.ps1 -Id pi

# 打包产物冒烟与自检
out/build-native/app/Fufucode.App.exe --selftest
pwsh scripts/packaging/native-start-smoke.ps1 -PackageRoot out/build-native
pwsh scripts/packaging/test-native-channel.ps1
```

---

## 仓库目录结构

| 路径 | 说明 |
| --- | --- |
| `src/Fufucode.Fumo` | 纯 C# 原生智能体内核（仅依赖 BCL）：模型客户端、内置工具、Shell、MCP、Skills、安全中心 |
| `src/Fufucode.Core` | 会话（SQLite WAL）、审批、差异、插件宿主与市场目录、工具链目录、更新服务 |
| `src/Fufucode.App` | Avalonia 12 桌面端 GUI 壳（默认 Fluent 2 主题、视图、ViewModel 与自测） |
| `src/Fufucode.Fui` | 独立全屏终端工作台（[`src/Fufucode.Fui/README.md`](src/Fufucode.Fui/README.md)） |
| `src/Fufucode.Cli` | 脚本化无头 CLI 与共享 `.NET 10` 运行时托管层 |
| `src/Fufucode.AutoDev` | 宿主内建多智能体自动开发领域与 Graph / Mail 编排服务 |
| `ext/` | 独立于 `app`/`cli`/`fui` 的统一插件与扩展目录：跨 App / FUI 共享 `.NET` 插件、[Chrome / Edge MV3 浏览器扩展](ext/browser-extension-mv3/README.md)、[Magpie FUI Agent 插件](ext/magpie-agent-fui/README.md) 及脚本扩展 |
| `tools/` | 原生 C 启动器、CLI 转发器、进程内 `hostfxr` 宿主与 Harness Host |
| `scripts/` | 离线回归运行器（`test-offline.ps1`）与 Windows / Linux 打包脚本（`scripts/packaging/`） |
| `tests/` | 可执行离线回归套件与协议 / 安全 / UI 验证夹具 |
| `assets/` | 品牌图标、标题栏/操作图标与安装器素材 |
| `build/` | 单一事实源版本配置（`Version.props`） |

---

## 项目状态、社区与开源许可

- **开发状态**：持续活跃迭代中。FUMO 为默认内核，可选后端与跨端扩展统一收纳在 `ext/` 并通过插件体系按需交付；以 Windows x64 为主力平台，同源支持 Linux x64 并在 CI 持续回归验证。
- **社区与链接**：[GitHub Issues](https://github.com/iron-water/Fufucode/issues) · [GitHub Releases](https://github.com/iron-water/Fufucode/releases) · [LINUX DO](https://linux.do)
- **开源许可**：本项目采用 [MIT License](LICENSE) 开源；第三方组件许可声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
