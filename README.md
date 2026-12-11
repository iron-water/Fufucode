<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <img src="assets/icon/icon-light.svg" width="72" height="72" alt="Fufucode" />
</picture>

# Fufucode

**A local-first coding agent for your own repositories.** Give Fufucode a project and a model endpoint. It can trace a code path, edit files and run tests on your machine. Start a conversation in the terminal, then open the same FUMO session in a window to review the changes. No need to introduce your repo twice.

**English** · [简体中文](README.zh-CN.md) · [Download v2.0.0](https://github.com/iron-water/Fufucode/releases/tag/v2.0.0)

| Pick an interface | Open it | What it's good for |
| --- | --- | --- |
| Desktop App | Fufucode from the app menu | Follow a streaming conversation, inspect file diffs and respond to tool approvals side by side. |
| FUI | `fui` in a project directory | Work without leaving the terminal. Attach a file, steer a running turn or use `/resume` to pick up a previous chat. [FUI guide (中文)](src/Fufucode.Fui/README.md) |
| CLI | `fufucode` with a command or prompt | Pipe in a diff, request a one-shot review or read a session as JSON from a script. |

## Install

[**Windows x64**](https://github.com/iron-water/Fufucode/releases/download/v2.0.0/Fufucode-Native-Setup.exe) — Run `Fufucode-Native-Setup.exe`, then open a **new** terminal for `fui` and `fufucode`. Prefer not to install? Extract `FufucodeNative.zip` from the [release](https://github.com/iron-water/Fufucode/releases/tag/v2.0.0) and run `Fufucode.exe`, `fui\fui.exe` or `cli\fufucode.exe` directly. The installer is unsigned; compare its SHA-256 with `SHA256SUMS.txt` on the release page.

[**Linux x64**](https://github.com/iron-water/Fufucode/releases/download/v2.0.0/Fufucode-2.0.0-linux-x64.tar.gz) — The archive includes a user installer; no `sudo` is needed:

```sh
tar -xzf Fufucode-2.0.0-linux-x64.tar.gz
./fufucode-linux-x64/install.sh
```

The Linux installer puts the launchers in `~/.local/bin` (add it to `PATH` if needed). The desktop app needs a graphical session; the CLI and FUI do not. The linked v2.0.0 packages include .NET 10. Packages built from this branch bundle .NET 11 and require an x86-64-v2 or newer CPU on x64. **Install Git** for workspace checkpoints and forks. FUMO itself does not require Node.js or Python.

**Coming from 1.x?** Back up your data directory before upgrading, or use a separate `FUFUCODE_DATA_ROOT` to try 2.x. The new kernel records events in JSONL; it does **not** migrate or resume old FUMO `.json` snapshots. Keep the old data and version if you need to revisit those conversations.

## Your first conversation

1. In a **trusted** project directory, run `fui`. Type `/connect`, select the protocol your provider offers, enter its base URL and choose a model ID. Supported protocols: **OpenAI Chat Completions**, **OpenAI Responses** and **Anthropic Messages**. A compatible local server works too; Fufucode does not supply the model.
2. When asked for a key, `env:MY_MODEL_KEY` references a variable you set before starting FUI. Windows can also store a key in Credential Manager. The desktop equivalent is **Settings → Network & endpoints** (网络与端点).
3. Try `/mode plan`, then ask: **“Trace one request from the entry point to the code that handles it. Show me the files; don't edit them.”** Use `/diff` to inspect changes, `/usage` for reported token counts and `/export` to save a Markdown transcript.

**CLI-only setup:** for a local OpenAI-compatible server, replace the URL and model ID below with yours. Run this in Bash or PowerShell 7; the JSON names an environment variable, not a secret.

```sh
fufucode settings set endpoint '{"providerName":"local","baseUrl":"http://127.0.0.1:8000/v1","api":"openai-completions","modelId":"your-model-id","apiKeyEnvironmentVariable":"MY_MODEL_KEY"}'
fufucode status --json
```

`status` checks local configuration without asking the model anything. If `fui` is not found after installation, use the direct launcher above (Windows) or check `~/.local/bin` (Linux).

## A few commands worth keeping

```sh
git diff | fufucode --new --plan "Review this diff for regressions."
fufucode --continue "Which test covers the case we just discussed?"
fufucode sessions list --json
fufucode sessions export SESSION_ID --format md -o review.md
fufucode update
```

Replace `SESSION_ID` with an ID from `sessions list`. `--project PATH` selects a different working directory. `fufucode update` checks GitHub Releases, verifies SHA-256, and atomically switches `fui/` and `host/` without interrupting running sessions (inside FUI, `/update` or `/update relaunch` switches in place while preserving your active session). `fufucode --help` lists CLI commands; **F1** opens help inside FUI.

## What FUMO remembers

FUMO is the built-in C# agent kernel. It keeps **two linked histories**:

- **What was said and done:** the append-only event log records messages, tool calls and results. `/compact` changes what the model sees, not what is stored; the `recall` tool can fetch the original events. Within a generation, new context is appended instead of rewriting the prompt prefix. `/reload` starts a new generation.
- **What happened to the files:** a separate Git repository in the data directory captures workspace checkpoints, including changes made by shell commands. It leaves your repository's `.git` alone and respects `.gitignore`. `workspace_diff` compares checkpoints; `workspace_restore` restores files, **not** running processes, databases or remote services. A session fork pairs conversation history with the corresponding workspace state.

Default data directories: `%LOCALAPPDATA%\Fufucode` on Windows and `~/.local/share/Fufucode` on Linux (or `$XDG_DATA_HOME/Fufucode`). **Local-first is not the same as offline:** prompts and tool results used in a request go to the endpoint you configured. Local event logs can contain source code, command output and plaintext credentials. Review transcripts before sharing them.

## Tools, extensions and limits

- **Built-in:** file reads and edits, directory listing, glob and regex search, shell commands and task plans. The default shell uses your OS account's permissions. **Approvals are not a sandbox.** Start in Plan mode for inspection; enable Windows write isolation separately if you need it. In that mode HTTPS-dependent tools may fail.
- **Extend a session:** load Markdown skills or MCP tools, or mount a JSON, JavaScript, Lua or restricted C# tool. FUMO uses Jint, Lua-CSharp and Roslyn in-process. The [tool-authoring skill](src/Fufucode.Fumo.Scripting/skills/fumo-plugin-author/SKILL.md) walks through testing and mounting a tool without changing the current prompt prefix.
- **Install a plugin:** [`ext/`](ext/) holds agent capabilities, workspace tools, terminal/preview surfaces, diagram renderers and headless host extensions (`sdk: 2` manifests). External backend prototypes are quarantined under `ext/future/` and are not built or loaded. The [browser extension](ext/browser-extension-mv3/README.md) is optional; desktop WebView2 features are Windows-specific.
- **Know the boundaries:** native Graph/AutoDev execution is unavailable pending its rewrite. Ordinary workspace forks use Git worktrees. ReFS block cloning requires a Dev Drive; it is not an NTFS feature. A checkpoint is useful undo, not a substitute for a backup.

## Build and test from source

You need [the .NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and Git. The test runner also needs PowerShell 7. The first restore downloads NuGet dependencies.

```sh
git clone https://github.com/iron-water/Fufucode.git
cd Fufucode
dotnet build Fufucode.sln
dotnet run --project src/Fufucode.Cli -- status --json
```

For an interactive host, run `dotnet run --project src/Fufucode.Fui -- --project .` or `dotnet run --project src/Fufucode.App`. Run the offline suites with `pwsh -NoProfile -File scripts/test-offline.ps1`; most suites are executables, not `dotnet test` projects. They use local fixtures rather than a paid model endpoint.

**Code map:** [microkernel](src/Fufucode.Fumo.Kernel/) · [protocols](src/Fufucode.Fumo.Protocols/) · [scripting](src/Fufucode.Fumo.Scripting/) · [harness](src/Fufucode.Fumo/) · [sessions and plugin hosting](src/Fufucode.Core/) · [Desktop](src/Fufucode.App/) · [FUI](src/Fufucode.Fui/) · [CLI](src/Fufucode.Cli/) · [packaging](scripts/packaging/)

**Project:** [Issues](https://github.com/iron-water/Fufucode/issues) · [Releases](https://github.com/iron-water/Fufucode/releases) · [MIT License](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
