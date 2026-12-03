<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/icon/icon-light.svg" />
  <img src="assets/icon/icon-128.png" alt="Fufucode" width="88" height="88" />
</picture>

# Fufucode

**Local-first AI coding & multi-agent workbench built in C# on .NET 10**

Powered by **FUMO** — a pure C#, zero-dependency native agent kernel — spanning **Desktop GUI**, **Full-Screen TUI (`FUI`)**, and **Headless CLI**, backed by a unified cross-host **`ext/`** plugin & browser-extension ecosystem.

[![Offline Tests](https://github.com/iron-water/Fufucode/actions/workflows/offline-tests.yml/badge.svg)](https://github.com/iron-water/Fufucode/actions/workflows/offline-tests.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Avalonia 12](https://img.shields.io/badge/Avalonia-12-8B44AC)](https://avaloniaui.net/)
[![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0078D4)](#quick-start)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

**English** · [简体中文](README.zh-CN.md)

</div>

---

## Why Fufucode

**Security:** FUMO runs with your operating-system account's full permissions by default. Approvals are not a sandbox. Only open projects and enable plugins you trust; you are responsible for commands and their effects. Local session history may contain plaintext credentials.

Most AI coding tools either bundle heavy Node/Electron stacks or lock you into a single interface and provider protocol. **Fufucode** takes a different approach:

- **Managed .NET 10 kernel (`FUMO`)** — FUMO runs in-process. Jint, Lua-CSharp and Roslyn provide the dynamic tool runtimes; Node.js and Python are not required. Workspace checkpoints require a local `git` executable. On NTFS, forks use Git worktrees; block-clone forks require a ReFS Dev Drive.
- **Three Native Wire Protocols** — Built-in streaming clients for **OpenAI Chat Completions** (`openai-completions`), **OpenAI Responses** (`openai-responses`), and **Anthropic Messages** (`anthropic-messages`), with 6 thinking/reasoning effort levels (`off`, `low`, `medium`, `high`, `xhigh`, `max`).
- **Three Peer Surfaces, One Shared Core** — Use the **Desktop App** (Avalonia 12 Fluent 2 GUI), **FUI** (full-screen interactive terminal workbench), or **Headless CLI** (`fufucode`). Packaged builds share a single `.NET 10` runtime (`cli/dotnet`), sessions stay synchronized across surfaces via SQLite WAL and cooperative leases, and cross-host plugins plus the Chrome/Edge MV3 browser extension live together under [`ext/`](ext).
- **AutoDev transition** — The existing Graph/Mail domain is retained, but native Graph execution and independent verification are unavailable until Graph is rewritten against the new host contract.
- **Security Center & Unified Approvals** — Path rules, per-session command directory grants, content scanning, and audit logging. Workspace history is independent of security settings.
- **Small Core, Unified `ext/` Plugins** — Optional third-party backends (**Pi**, **OMP**, **Claude Code**, **Codex**, **DeepSeek Harness**), browser/desktop automation, micro-VM/Docker sandboxes, tools, skins, and the Chrome/Edge MV3 browser extension live under `ext/` outside `app`, `cli`, and `fui`, shipping as on-demand packages with SHA-256 verification. Missing plugins fail honestly instead of silently falling back to another engine.

---

## Architecture

```mermaid
flowchart TB
    subgraph Surfaces["Peer Product Surfaces"]
        APP["Desktop App<br/>(Avalonia 12 · Fluent 2 GUI)"]
        FUI["FUI (fui)<br/>(Full-Screen Interactive TUI)"]
        CLI["Headless CLI (fufucode)<br/>(One-Shot · REPL · --json · Shared cli/dotnet)"]
    end

    subgraph Platform["Shared Application Platform"]
        CORE["Fufucode.Core<br/>Sessions (SQLite WAL) · Approvals · Plugin Host · Toolchain · Updates"]
        AUTO["Fufucode.AutoDev<br/>Graph Orchestration · Mail Negotiation · Gates & Verification"]
    end

    subgraph Engines["Agent Kernel & Unified Extensions (ext/)"]
        FUMO["FUMO (Default · Built-in)<br/>Pure C# (.NET 10 BCL only)<br/>OpenAI Completions / Responses · Anthropic Messages<br/>Tools · Shell · MCP · Skills · Security · Live Async Steer"]
        EXT["Unified Extensions (ext/)<br/>Cross-Host .NET Plugins · Optional Backends (Pi / OMP / Claude / Codex / DSH)<br/>browser-extension-mv3 · magpie-agent-fui · Sandboxes & Skins"]
    end

    APP & FUI & CLI --> CORE
    APP & CLI --> AUTO
    CORE --> FUMO
    CORE -.->|on-demand| EXT
```

---

## Three Product Surfaces & Unified Extensions

| Layer | Entry Point | Designed For |
| --- | --- | --- |
| **Desktop App** | `Fufucode.App` | Daily GUI workbench: streaming timeline, auto-collapsing thinking & tool cards, approval gate, Graph/Mail AutoDev, file preview, Git diff, plugin marketplace, skins, and performance/memory controls. |
| **FUI** | `fui` | Standalone full-screen terminal workbench with GUI-grade controls, 60 slash commands, rich Markdown/Mermaid/LaTeX/image rendering, dual sidebars, and shared sessions with the Desktop App. See [FUI docs](src/Fufucode.Fui/README.md). |
| **Headless CLI** | `fufucode` | Scriptable one-shot execution, stdin piping, line REPL, `--json` structured output, deterministic exit codes (`0`/`2`/`3`/`130`), session export/import, and runtime/plugin management. |
| **Unified Extensions** | `ext/` | Dedicated plugin & extension home outside `app`, `cli`, and `fui` — housing shared `.NET` plugins across App & FUI, optional backend adapters, [Chrome/Edge MV3 Browser Extension](ext/browser-extension-mv3/README.md), and external host integrations. |

### Inside FUMO (Default Agent Kernel)

- **Built-in Workspace Tools**: `read_file`, `write_file`, `edit_file`, `list_dir`, `grep_search` (with pagination & `.gitignore`-aware cached workspace index), `glob_files`, `run_command`, and `update_plan`.
- **Cross-Platform Shell Engine**: Defaults to **PowerShell 7 (`pwsh`)** on Windows (falling back to Windows PowerShell 5.1 → `cmd.exe`, plus optional Git Bash), and `sh` / `bash` / `pwsh` on Linux.
- **Live Async Steer & Context Control**: Steering mid-turn detaches long-running commands to the background and resumes conversation immediately; supports manual & automatic context compaction.
- **MCP & Markdown Skills**: Native Model Context Protocol (`McpClient` / `McpGateway` / `McpOAuth`) and Markdown skill discovery.

### Highlights of FUI (`fui`)

- **GUI-Grade Terminal Controls**: Interactive dialogs (`select`, `input`, `editor`, `confirm`), inline toggles, draggable sliders, segmented chips, multi-select batch removal, draggable transcript/picker scrollbars, and resizable composer divider.
- **Rich Terminal Rendering**: GFM tables with CJK/emoji display-width alignment, multi-language syntax highlighting, 2D Unicode Mermaid diagrams (`flowchart`, `sequenceDiagram`, `stateDiagram`, `classDiagram`, `erDiagram`, `xychart`), inline SIXEL image rendering (with TrueColor half-block fallback across PNG, JPEG, WebP, GIF, SVG, QOI, TGA, HDR, WIC formats), and transparent-background LaTeX math typesetting.
- **Productivity & Parity**: 60 slash commands + 16 customizable safe keybindings, dual resizable sidebars with 1:1 timeline preview, Vim mode, `@path` / clipboard image attachments, `!<cmd>` / `!!<cmd>` inline shell, `/move` cross-project session relocation synced with the Desktop App's `Section → Project → Session` hierarchy, and JSONC settings with hot reload.
- **Magpie Integration**: Includes a self-contained Magpie agent plugin under [`ext/magpie-agent-fui/`](ext/magpie-agent-fui/README.md).

---

## Quick Start

### Option 1: Prebuilt Releases (Windows x64)

Download an installer from [GitHub Releases](https://github.com/iron-water/Fufucode/releases):

| Installer | Download | Installed | Requirements | Channel |
| --- | ---: | ---: | --- | --- |
| `Fufucode-Native-Setup.exe` | ~50 MB | ~154 MB | None (self-contained) | Release |
| `Fufucode-Native-Slim-Setup.exe` | ~12 MB | ~38 MB | [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) | Release (Slim) |
| `Fufucode-Test-Setup.exe` | ~50 MB | ~154 MB | None (self-contained) | Experimental Test |

> **Side-by-side Test Channel**: `Fufucode-Test-Setup.exe` installs with an isolated AppId, install directory (`%LocalAppData%\Programs\Fufucode Test`), data root (`%LocalAppData%\FufucodeTest`), URL schemes (`fufucode-test:`), and single-instance lock so it runs alongside the Release build without conflict. Packaged installers are intentionally **untrimmed** so on-demand .NET plugins load reliably.

### Option 2: Build & Run from Source (Windows & Linux)

#### Prerequisites

- **OS**: Windows 10+ (x64) or Linux (x64)
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** and **Git**
- **Optional**: PowerShell 7 (`pwsh`) for running offline regression suites and packaging scripts; Node.js, Bun, Python, Git Bash, or third-party backend CLIs only if you enable optional backend/tool plugins.

#### Build

```bash
git clone https://github.com/iron-water/Fufucode.git
cd Fufucode

# Build the Desktop App (fast iteration)
dotnet build src/Fufucode.App/Fufucode.App.csproj -c Debug

# Or build the full solution
dotnet build Fufucode.sln -c Release
```

#### Run Any Surface

```bash
# 1. Desktop App (Avalonia GUI)
dotnet run --project src/Fufucode.App

# 2. FUI (Standalone Full-Screen Terminal Workbench)
dotnet run --project src/Fufucode.Fui -- --project /path/to/repo

# 3. Headless CLI
dotnet run --project src/Fufucode.Cli -- "Summarize the architecture of this repo"
```

### Option 3: Linux User-Level Package & Install

On Linux (or WSL2), build a self-contained `.tar.gz` archive containing `cli/` (with shared .NET 10 runtime), `app/`, `fui/`, and an unprivileged user installer:

```bash
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.3 -RuntimeIdentifier linux-x64

tar -xzf out/Fufucode-1.4.3-linux-x64.tar.gz
cd fufucode-linux-x64
./install.sh                  # installs to ~/.local/lib/fufucode, links fufucode & fui into ~/.local/bin
# ./install.sh --uninstall    # cleanly removes binaries without touching user data (~/.local/share/Fufucode)
```

---

## CLI Quick Reference

`fufucode` is script-friendly: `--json` writes structured data strictly to `stdout` and diagnostics to `stderr`. Exit codes are deterministic: `0` (success), `2` (usage error), `3` (runtime error), `130` (interrupted).

```bash
# Chat & interactive line REPL
fufucode "Explain the session persistence layer"
fufucode -c                                      # continue latest session in current directory
fufucode --backend claude --new "Review diff"    # explicit optional backend plugin
git diff | fufucode "Review these changes"       # pipe stdin into prompt

# Sessions, models & settings
fufucode sessions list --json
fufucode sessions show <id>                      # offline read by default (--live for active state)
fufucode sessions export <id> --format md -o session.md
fufucode sessions import-claude --all            # import local Claude Code history
fufucode models list
fufucode settings get --json

# Backends, runtimes, plugins & diagnostics
fufucode backends list
fufucode runtime status                          # node / bun / python / git-bash / nvx / backends
fufucode plugins status                          # installed plugin payloads
fufucode changes list --scope workspace
fufucode diag export                             # redacted diagnostics archive

# SHA-256 verified runtime & plugin installation
fufucode runtime install pi --from Fufucode-Pi-Runtime.zip --sha256 <hex>
fufucode plugins install backend.claude --from backend.claude-1.0.0.zip --sha256 <hex>
```

---

## Backends & Plugin Ecosystem

Fufucode keeps its core lean and gathers optional capabilities under [`ext/`](ext) (cataloged in [`scripts/packaging/plugins-catalog.psd1`](scripts/packaging/plugins-catalog.psd1)):

| Category | Plugin IDs | Shipped by Default | Highlights |
| --- | --- | --- | --- |
| **Core Built-in** | `core.csharp` (FUMO), `AutoDev` | Built-in | Pure C# agent kernel + built-in Graph/Mail multi-agent AutoDev |
| **Bundled Default** | `chat.interactive-ui`, `performance.monitor` | Yes | Native ` ```ui ` interactive chat widgets ([README](ext/Fufucode.Plugins.InteractiveUI/README.md)) & per-turn waterfall performance monitor |
| **Optional Backends** | `backend.pi`, `backend.omp`, `backend.claude`, `backend.codex`, `backend.dsh` | On demand | Protocol adapters for Pi RPC, Oh My Pi, Claude Code (`stream-json`), Codex (`exec --json`), and DeepSeek Harness |
| **Agent & Sandboxes** | `workspace.subagents`, `agent.browser-use`, `agent.computer-use`, `sandbox.nvx`, `workspace.layerfs` | On demand | Subagent evidence handoffs, WebView2 CDP control, Windows desktop automation, WHP/OpenVMM micro-VM (`nvx`), and WSL2+Docker workspaces ([LayerFS README](ext/Fufucode.Plugins.LayerFs/README.md)) |
| **Workspace & Tools** | `workspace.browser`, `workspace.terminal`, `workspace.library`, `workspace.local-review`, `tool.memory`, `tool.sketch`, `tool.seep-reverse-lab` | On demand | WebView2 browser, ConPTY terminal, Library, read-only Git review, Markdown cross-session memory, inline sketch pad, and Seep Reverse Lab |
| **Browser Extension** | `browser-extension-mv3` | Unpacked / Ext | Chrome & Edge Manifest V3 companion ([README](ext/browser-extension-mv3/README.md)) for page citation, DOM element picking, and authenticated browser control |
| **Services & Automation** | `automation.cron`, `service.speech-synthesis` | On demand | Scheduled Heartbeat/Cron tasks and system TTS playback |
| **Visual Skins** | `skin.aero`, `skin.metro`, `skin.material3`, `skin.luna`, `skin.liquidglass` | On demand | Built-in default is **Fluent 2**; optional skins include Vista/7 Aero, Metro, Material 3, XP Luna, and Skia SKSL Liquid Glass |

---

## Performance, Memory & Background Mode

### Performance & Memory Controls

Default mode prioritizes responsiveness. Opt-in low-memory switches are available in **Settings → Performance & Memory** (`performance`):

| Switch | Effect | Applies |
| --- | --- | --- |
| **Software Rendering** | Skips ANGLE/D3D and the GPU driver stack (~130–140 MB lower working set on measured Windows builds) | After restart |
| **Disable Visual Effects** | Disables glass/blur luminance sampling and heavy transitions | Immediately |
| **Reduce Terminal Scrollback** | Limits ConPTY terminal scrollback from 1500 to 500 lines | New terminals |
| **Background Browser Low Memory** | Defers WebView2 initialization for background tabs and uses `MemoryUsageTargetLevel.Low` | Next tab switch |

Long sessions render only the **20 most recent timeline entries** (with older entries loaded on demand via **Load Earlier**). Collapsed tool groups do not instantiate their cards, and collapsed tool outputs lay out only their first 20 and last 10 lines until expanded.

### Background & Tray Mode

Closing the window exits Fufucode by default. Enable **Settings → Other → Background and tray** to keep the process, active sessions, and backend subprocesses running in the system tray. Only one instance runs per data root; launching Fufucode again brings the existing window forward (including from the tray).

---

## Testing & Packaging

### Offline Regression Suites

Most test projects under `tests/` are standalone executable harnesses (not `dotnet test`). Run all offline suites on Windows or Linux with:

```bash
pwsh scripts/test-offline.ps1                                # full offline regression run
pwsh scripts/test-offline.ps1 -NoBuild -Suite Fufucode.Security.Tests   # targeted suite
```

Live model/project probes are excluded automatically; fake child processes, temporary Git repositories, and loopback HTTP fixtures run fully offline. Linux CI executes this suite continuously via [`.github/workflows/offline-tests.yml`](.github/workflows/offline-tests.yml).

### Packaging & Verification

```bash
# Release installers (Windows x64, requires Inno Setup 6 + MinGW for native launchers)
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.3
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.3 -FrameworkDependent

# Side-by-side experimental test channel (also triggered in CI by git tags matching v*-test.*)
pwsh scripts/packaging/package-test.ps1 -AppVersion 1.4.3-test.1

# Standalone portable single-file FUI binary
pwsh scripts/packaging/publish-fui.ps1 -RuntimeIdentifier win-x64

# Optional external toolchain bundle (pi / node / bun / python / git-bash)
pwsh scripts/packaging/package-toolchain.ps1 -Id pi

# Package smoke verification
out/build-native/app/Fufucode.App.exe --selftest
pwsh scripts/packaging/native-start-smoke.ps1 -PackageRoot out/build-native
pwsh scripts/packaging/test-native-channel.ps1
```

---

## Repository Layout

| Path | Contents |
| --- | --- |
| `src/Fufucode.Fumo` | Pure C# native agent kernel (BCL-only): model clients, tools, shell, MCP, skills, security |
| `src/Fufucode.Core` | Sessions (SQLite WAL), approvals, diffs, plugin host/catalog, toolchain catalog, updates |
| `src/Fufucode.App` | Avalonia 12 Desktop GUI shell (Fluent 2 default theme, views, ViewModels, self-tests) |
| `src/Fufucode.Fui` | Standalone full-screen terminal workbench ([`src/Fufucode.Fui/README.md`](src/Fufucode.Fui/README.md)) |
| `src/Fufucode.Cli` | Scriptable headless CLI & shared `.NET 10` runtime host layer |
| `src/Fufucode.AutoDev` | Built-in multi-agent automated development domain & Graph/Mail orchestration |
| `ext/` | Unified plugin & extension directory shared across App & FUI: `.NET` backend/workspace/agent/sandbox/tool/service/skin plugins, [Chrome/Edge MV3 browser extension](ext/browser-extension-mv3/README.md), [Magpie FUI agent plugin](ext/magpie-agent-fui/README.md), and widget extensions |
| `tools/` | Native C launcher, CLI forwarder, in-process `hostfxr` host, and harness host |
| `scripts/` | Offline test runner (`test-offline.ps1`) and Windows/Linux packaging scripts (`scripts/packaging/`) |
| `tests/` | Executable offline regression suites and protocol/security/UI harnesses |
| `assets/` | Brand icons, titlebar/action glyphs, and installer artwork |
| `build/` | Single-source version properties (`Version.props`) |

---

## Status, Community & License

- **Status**: Actively developed. FUMO is the default kernel; optional backends and cross-host extensions live under `ext/` and are delivered through the plugin system. Windows x64 is the primary target with active same-codebase Linux x64 support verified in CI.
- **Community & Links**: [GitHub Issues](https://github.com/iron-water/Fufucode/issues) · [GitHub Releases](https://github.com/iron-water/Fufucode/releases) · [LINUX DO](https://linux.do)
- **License**: Released under the [MIT License](LICENSE). Third-party dependency notices are recorded in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
