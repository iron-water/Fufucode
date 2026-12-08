<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <img src="assets/icon/icon-light.svg" width="72" height="72" alt="Fufucode" />
</picture>

# Fufucode

**用你选的模型，在自己的代码仓库里工作。** Fufucode 可以沿调用链读源码、改文件、在本机跑测试。你可以在终端里开聊，再到桌面窗口打开同一个 FUMO 会话看差异。换个窗口，不用把项目重新介绍一遍。

[English](README.md) · **简体中文** · [下载 v2.0.0](https://github.com/iron-water/Fufucode/releases/tag/v2.0.0)

| 想怎么用 | 从哪里进 | 适合做什么 |
| --- | --- | --- |
| 桌面 App | 从应用菜单打开 Fufucode | 一边看流式回复，一边查看文件差异、处理工具审批。 |
| 全屏终端 FUI | 在项目目录运行 `fui` | 不离开终端就能附上文件、在运行中插话，或用 `/resume` 接着上次聊。[FUI 操作指南](src/Fufucode.Fui/README.md) |
| 命令行 CLI | `fufucode` 加命令或提示词 | 把 Git diff 送去审查、做一次性问答，或让脚本以 JSON 读取会话。 |

## 安装

[**Windows x64 安装包**](https://github.com/iron-water/Fufucode/releases/download/v2.0.0/Fufucode-Native-Setup.exe)：运行 `Fufucode-Native-Setup.exe`。安装后**新开一个终端**，即可使用 `fui` 和 `fufucode`。不想安装，也可以从[发布页](https://github.com/iron-water/Fufucode/releases/tag/v2.0.0)下载 `FufucodeNative.zip`，解压后直接运行 `Fufucode.exe`、`fui\fui.exe` 或 `cli\fufucode.exe`。安装包未签名，可用发布页的 `SHA256SUMS.txt` 核对下载文件。

[**Linux x64 压缩包**](https://github.com/iron-water/Fufucode/releases/download/v2.0.0/Fufucode-2.0.0-linux-x64.tar.gz)：解压后运行用户级安装脚本，不需要 `sudo`：

```sh
tar -xzf Fufucode-2.0.0-linux-x64.tar.gz
./fufucode-linux-x64/install.sh
```

Linux 启动命令放在 `~/.local/bin`，找不到时把它加入 `PATH`。桌面 App 需要图形会话，CLI 和 FUI 不需要。上方链接的 v2.0.0 包自带 .NET 10；从当前分支构建的标准包自带 .NET 11，x64 机器至少需要支持 x86-64-v2。**工作区检查点和分叉需要本机安装 Git**；默认内核 FUMO 不要求安装 Node.js 或 Python。

**从 1.x 升级？** 请先备份数据目录，或设置另一个 `FUFUCODE_DATA_ROOT` 试用 2.x。新内核用 JSONL 逐条记录事件，**不会迁移或恢复旧 FUMO 的 `.json` 会话快照**。要回看旧对话，请保留原数据和旧版程序。

## 跑通第一次对话

1. 在一个**可信的项目目录**运行 `fui`。输入 `/connect`，选择提供商支持的协议，填写端点 URL 和模型 ID。可选协议有 **OpenAI Chat Completions**、**OpenAI Responses** 和 **Anthropic Messages**。兼容的本地模型服务也可以；Fufucode 本身不附带模型。
2. 填写密钥时，可以输入 `env:MY_MODEL_KEY`，引用启动 FUI 前设置的环境变量。Windows 也可以把密钥保存在凭据管理器中。使用桌面端时，对应入口是**设置 → 网络与端点**。
3. 输入 `/mode plan` 进入只读规划模式，然后试试：**“挑一个请求，从入口追到处理函数，告诉我经过了哪些文件。先别改代码。”** 想看改动用 `/diff`，想看端点实际报告的用量用 `/usage`，想带走对话用 `/export`。

**只用 CLI 也可以。** 下面以本地 OpenAI 兼容服务为例，把 URL 和模型 ID 换成实际值。在 Bash 或 PowerShell 7 中执行；JSON 里填的是环境变量名，不是密钥本身。

```sh
fufucode settings set endpoint '{"providerName":"local","baseUrl":"http://127.0.0.1:8000/v1","api":"openai-completions","modelId":"your-model-id","apiKeyEnvironmentVariable":"MY_MODEL_KEY"}'
fufucode status --json
```

`status` 只查看本地配置，不会向模型提问。如果安装后找不到 `fui`，Windows 可先用上面的完整启动路径，Linux 则检查 `~/.local/bin`。

## 几条值得记住的命令

```sh
git diff | fufucode --new --plan "审查这份差异，指出可能的回归。"
fufucode --continue "刚才讨论的情况由哪个测试覆盖？"
fufucode sessions list --json
fufucode sessions export SESSION_ID --format md -o review.md
fufucode backends list
fufucode update
```

将 `SESSION_ID` 换成 `sessions list` 返回的 ID。用 `--project PATH` 指定其他项目目录。`fufucode update` 会校验 GitHub Release 归档的 SHA-256 并以 `current.txt` 原子热切换 `fui/` 与 `host/`，不打断运行中的会话（在 FUI 内输入 `/update` 或 `/update relaunch` 可原地无缝重附着到新版）。CLI 的完整帮助是 `fufucode --help`；在 FUI 里按 **F1**。

## FUMO 记得什么？

FUMO 是内置的 C# Agent 内核。它维护**两份互相关联的历史**：

- **说过什么、做过什么。** 消息、工具调用和结果写入只追加的事件日志。`/compact` 改变模型下一轮看到的内容，不删除原文；`recall` 工具能按事件取回原文。同一代内，新上下文追加在末尾，不重写提示前缀；`/reload` 则明确开始新一代。
- **文件当时是什么样。** 数据目录里有一个独立的影子 Git 仓库，能捕捉文件工具和 shell 命令造成的改动。它不改项目自己的 `.git`，也遵守 `.gitignore`。`workspace_diff` 比较检查点，`workspace_restore` 恢复文件，**不会倒转运行中的进程、数据库或远端服务**。分叉时，对话和对应的工作区状态一起分出去。

默认数据目录：Windows 为 `%LOCALAPPDATA%\Fufucode`，Linux 为 `~/.local/share/Fufucode`（设置了 `XDG_DATA_HOME` 时为 `$XDG_DATA_HOME/Fufucode`）。**本地优先不等于不联网**：进入模型请求的提示和工具结果会发给你配置的端点。本地事件日志可能包含源码、命令输出和明文凭据，分享记录前请先检查。

## 工具、扩展和边界

- **开箱即用：**读写和编辑文件、列目录、按通配符或正则搜索、运行命令、维护计划。FUMO 默认以当前系统账号的权限运行，**审批不是沙箱**。只想看代码可先用 Plan 模式；Windows 写入隔离需要单独开启，开启后依赖 HTTPS 的工具可能无法工作。
- **给当前会话加工具：**可以加载 Markdown 技能、调用 MCP，或挂载 JSON、JavaScript、Lua 和受限 C# 工具。Jint、Lua-CSharp 和 Roslyn 都运行在进程内。[工具编写指南](src/Fufucode.Fumo.Scripting/skills/fumo-plugin-author/SKILL.md)说明了如何先验证再挂载，不必为了试一个工具就重写本代提示。
- **安装插件：**[`ext/`](ext/) 集中放置可选后端（Pi、OMP、Claude Code、Codex、DeepSeek Harness）、工作区工具和宿主集成。外部后端需要对应插件、运行时和凭据。[浏览器扩展](ext/browser-extension-mv3/README.md)按需使用；桌面 WebView2 功能仅适用于 Windows。
- **现阶段的限制：**原生 Graph/AutoDev 执行器等待重写，目前不可用。普通分叉使用 Git worktree；ReFS 区块克隆需要 Dev Drive，不是 NTFS 的能力。检查点可以救场，但请别让它兼职当备份。

## 从源码构建与测试

需要 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) 和 Git；离线测试脚本还需要 PowerShell 7。首次还原会下载 NuGet 依赖。

```sh
git clone https://github.com/iron-water/Fufucode.git
cd Fufucode
dotnet build Fufucode.sln
dotnet run --project src/Fufucode.Cli -- status --json
```

运行全屏终端用 `dotnet run --project src/Fufucode.Fui -- --project .`；启动桌面端用 `dotnet run --project src/Fufucode.App`。运行离线回归用 `pwsh -NoProfile -File scripts/test-offline.ps1`。大部分套件是可执行程序，而不是 `dotnet test` 项目；它们使用本地夹具，不会消费模型额度。

**源码导航：**[微内核](src/Fufucode.Fumo.Kernel/) · [线协议](src/Fufucode.Fumo.Protocols/) · [动态脚本](src/Fufucode.Fumo.Scripting/) · [编码底座](src/Fufucode.Fumo/) · [会话与插件宿主](src/Fufucode.Core/) · [桌面 App](src/Fufucode.App/) · [FUI](src/Fufucode.Fui/) · [CLI](src/Fufucode.Cli/) · [打包脚本](scripts/packaging/)

**项目入口：**[问题反馈](https://github.com/iron-water/Fufucode/issues) · [版本发布](https://github.com/iron-water/Fufucode/releases) · [MIT 许可证](LICENSE) · [第三方许可](THIRD-PARTY-NOTICES.md)
