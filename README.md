# Fufucode

Windows-first desktop client for AI coding agents, built in C# on [Avalonia](https://avaloniaui.net/). Default backend is **FUMO**, a pure C# agent kernel with zero external runtime dependencies. Pi, OMP, Claude Code, Codex and DeepSeek Harness are optional backend plugins.

Fufucode renders the session: streaming timeline, tool cards, approval gate, built-in browser, terminal, file preview and Git panel.

## Layout

| Path | Contents | Tracked? |
|---|---|---|
| `src/Fufucode.Core` | Sessions, persistence, trust, diffs, updates, plugin host, toolchain catalog | yes |
| `src/Fufucode.App` | Avalonia UI shell | yes |
| `src/Fufucode.Cli` | Headless CLI | yes |
| [FUI](src/Fufucode.Fui/README.md) | Standalone full-screen FUMO client (`fui`); the lower-level `fufucode` CLI stays scriptable | yes |
| `src/Fufucode.Web` | Web layer: local Fufucode workbench, Chrome/Edge extension, desktop browser implementation and `workspace.browser` plugin package | yes |
| `src/Fufucode.AutoDev` | Built-in automated development domain and execution services | yes |
| `src/Fufucode.Plugins.*` | Backend and feature plugins (Pi, OMP, Claude, Codex, DSH, computer, speech, cron, skins); legacy AutoDev compatibility UI | yes |
| Backend plugin projects | Protocol adapters compiled by their owning plugins; check the project files before moving shared sources | yes |
| `tools/` | Native launcher and CLI forwarder | yes |
| `scripts/packaging/` | Package, installer, toolchain and runtime packaging | yes |
| `tests/` | Executable verification suites | yes |
| `docs/` | Local development authority, design, tasks and evidence; start at `docs/README.md` when present | locally excluded |
| Mobile / desktop pet | Moved outside the active solution; historical paths are not build targets | no |
| `assets/` | Product visual assets | yes |
| `extensions/` | Historical optional extension location; active browser extension sources are under `src/Fufucode.Web/BrowserExtension` | yes |
| `labs/` | Historical packaging experiments and logs | yes |
| `out/` | Generated build/package output; not a source of truth | ignored |
| `output/` | Generated screenshot output; use `out/evidence` instead | ignored |
| `runtime/` | Local Node/Pi payload for optional backends; not shipped by default | ignored (provenance only) |
| `reference/` | Third-party read-only references | ignored |
| `tmp/` | Test artifacts; safe to clean | ignored |

## Requirements

### Offline regression checks

Most tests are executable harnesses, not `dotnet test` projects. Run the solution's
offline suites with `pwsh scripts/test-offline.ps1`; use `-NoBuild` only after a
matching Debug/Release build, or `-Suite Fufucode.Security.Tests` for one suite.
The runner records per-suite exit codes, timeouts and skipped checks under `tmp/`.
Live model/project probes are excluded; fake child processes, temporary Git
repositories and loopback HTTP servers still run. It does not validate native
desktop interaction or installed-package behavior.

### Build prerequisites

- Windows 10+ (x64)
- .NET 10 SDK to build. End users need nothing with the self-contained installer; the slim installer requires the **.NET 10 Runtime** (`Microsoft.NETCore.App 10.x`).
- Optional: Node, Bun, Python, Git Bash, or any backend CLI. Fufucode uses what is already installed and only offers a download for what is missing.

## Build and run

For a desktop change, build the app and its dependencies first:

```bash
dotnet build src/Fufucode.App/Fufucode.App.csproj -c Debug
```

Build the full solution when the change requires integration coverage:

```bash
dotnet build Fufucode.sln -c Release
```

On the local development machine, AI contributors should read `AGENTS.md`,
`docs/ai-development-guide.md` and `docs/README.md` before editing. These files and
`fucode/` are local development material excluded from public distribution; a clean
clone may not contain them. The guide maps bug symptoms to source code and targeted
executable tests, and explains how to preserve incremental builds.

On the local development machine, the publish script builds the app, CLI and plugin
payloads. Its default mode deploys and restarts `out/app`; use it when a deployment is
intended. Updating an existing self-contained installation requires the same layout:

```bash
pwsh fucode/publish-local.ps1 -SelfContained
```

### Optional local extensions

A clean checkout uses the minimal feature track unless local properties enable
additional components. Some enhancements (hot reload and richer previews) depend on
local configuration or implementation files excluded from version control.

They are gated behind two compile symbols:

| Symbol | Enables | Scope |
| --- | --- | --- |
| `ENHANCED_PREVIEW` | Extended component set (file preview, later chat widgets) | Any configuration |
| `DEV_TOOLING` | Developer Tools bridge + XAML hot reload | Debug only |

Both are always off unless a local configuration file exists, so you will see them in the
source but they never affect a clean clone:

```csharp
#if ENHANCED_PREVIEW
    plugins.Register(new PdfViewerPreviewPlugin());
#else
    plugins.Register(new PdfPreviewPlugin());   // fallback, always present
#endif
```

To enable them on your own machine, copy the template and set the corresponding flag in a
user-level `Directory.Build.props`:

```bash
cp local.dev.props.example local.dev.props
```

Local-only implementation files use the `.local.cs` suffix and are gitignored. To switch
between the two tracks explicitly:

```bash
pwsh scripts/switch-track.ps1 -Status
pwsh scripts/switch-track.ps1 -Track min     # simulate a clean clone
pwsh scripts/switch-track.ps1 -Track auto    # back to automatic
```

Re-run `dotnet restore` after switching. Full details: [docs/archive/dual-track-workflow.md](docs/archive/dual-track-workflow.md).

### Debugging tools

Debug builds can use XAML/C# hot reload when `EnableDevTooling` is enabled.
Avalonia Developer Tools was removed on 2026-10-27; do not reinstall it or use F12
as a verification step.

Use the isolated local watch entry when available:

```bash
pwsh fucode/watch-dev.ps1
```

The wrapper preserves `FUFUCODE_DATA_ROOT` across watch restarts. Its default
`tmp/watch-data` directory is shared, so coordinate concurrent use. Literal property
edits such as text, colour and spacing can update in place; layout structure,
compiled binding paths and event wiring require a rebuild. Inspect watch logs for
compilation failures before diagnosing a blank window. UI changes need actual
native UI verification; compilation alone is insufficient.

### Contribution rule

When adding code that depends on a locally maintained extension, keep it in a file ending
with `.local.cs` and wrap it in `#if ENHANCED_PREVIEW`. The calling site must always
provide a working `#else` fallback. `.local.cs` files are excluded from version control.

## Parallel feature review

The local workflow permits concurrent edits to different files in the main checkout.
Coordinate before editing the same file. Use a temporary feature worktree when overlap
would block progress; consult the current local `AGENTS.md` for ownership and merge rules.

The remaining command reference below describes the local review tooling.

Several models can work at once without sharing a worktree or overwriting `out/app`:

```bash
pwsh fucode/feature-worktree.ps1 -Name review-ui
```

Small fixes can stay on `main`; large or blocking features use a worktree. Publish either lane
with one command:

```bash
pwsh fucode/feature-publish.ps1          # feature worktree
pwsh fucode/feature-publish.ps1 -Main    # small change on main
```

Without `-Main`, the script refuses `main`; it checks that the worktree is clean, generates the
`branch@commit` label, builds into the main worktree's `out/review/<branch>`, verifies the
result, and **launches the new window immediately**. Re-publishing the same feature closes
its previous window first; other features and the user's main instance keep running.

Each build lands in `out/review/<branch>`, has a `branch@commit` label, and uses its own
`--data-root` and window title. The review board is only an inventory/fallback:

```bash
pwsh fucode/review-parallel.ps1 -NoBuild -Open
```

After the user approves a feature, merge it with a guard that only accepts a clean,
main-synchronized branch:

```bash
pwsh fucode/feature-merge.ps1 -Name review-ui
```

Cleanup is refused unless the worktree is clean and merged:

```bash
pwsh fucode/feature-worktree.ps1 -Name review-ui -Remove
```

See [docs/operations/parallel-review.md](docs/operations/parallel-review.md) for the workflow and
[docs/tasks/parallel-feature-brief.md](docs/tasks/parallel-feature-brief.md) for the model-facing rules.

## CLI

```bash
fufucode "<prompt>"                  # one-shot chat
fufucode sessions list
fufucode settings get --json
fufucode runtime status              # node / bun / python / git-bash / backends
fufucode plugins status              # installed plugin payloads
```

Runtime and plugin payloads install from a local zip or URL with SHA-256 verification:

```bash
fufucode runtime install pi --from Fufucode-Pi-Runtime.zip --sha256 <hex>
fufucode plugins install backend.claude --from backend.claude-1.0.0.zip
```

## Packaging

```bash
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.0                     # release channel, self-contained
pwsh scripts/packaging/package-native.ps1 -AppVersion 1.4.0 -FrameworkDependent # release, needs .NET 10
pwsh scripts/packaging/package-test.ps1   -AppVersion 0.1.0-test.1             # experimental test channel
pwsh scripts/packaging/package-toolchain.ps1 -Id pi
```

| Installer | Download | Installed | Requires |
|---|---:|---:|---|
| `Fufucode-Native-Setup.exe` | 50.5 MB | 154 MB | nothing |
| `Fufucode-Native-Slim-Setup.exe` | 12.2 MB | 37.60 MB | .NET 10 Runtime |
| `Fufucode-Test-Setup.exe` | ~50 MB | ~154 MB | nothing |

The test channel is a side-by-side experimental build: its own AppId, install directory
(`%LocalAppData%\Programs\Fufucode Test`), data root (`%LocalAppData%\FufucodeTest`), URL schemes
(`fufucode-test:`) and single-instance lock, so it can run next to the release build. It consumes
GitHub Releases marked pre-release, which the release channel never sees. It is **not trimmed**
(untrimmed payload loads optional plugins reliably; trimming has been observed to break plugin
activation). `.github/workflows/test-release.yml` builds it from a `v*-test.*` tag.

`plugins-dist/` and `runtimes/` are separate download assets. Build output is not committed.

## Performance and memory

Settings → 性能与内存 provides opt-in switches; the default is high performance.

| Switch | Effect | Applies |
|---|---|---|
| 软件渲染 | Skips ANGLE/D3D and the GPU driver stack; ~130–140 MB less working set | after restart |
| 关闭视觉特效 | Stops glass/blur luminance sampling | immediately |
| 减少终端回滚 | Terminal history 1500 → 500 lines | new terminals |
| 浏览器后台降内存 | Background tabs skip early WebView2 creation and use `MemoryUsageTargetLevel.Low`; background scripts keep running | next tab switch |

Measured idle build: 327 MB working set (default) vs 189 MB (low-memory preset).

Long sessions render only the most recent 20 timeline entries; older entries stay in memory and appear through **加载更早**. Collapsed tool groups do not instantiate their cards, and a collapsed tool output lays out only its first 20 and last 10 lines until expanded.

## Verify

```bash
out/build-native/app/Fufucode.App.exe --selftest
pwsh scripts/packaging/native-start-smoke.ps1 -PackageRoot out/build-native
pwsh scripts/packaging/test-native-channel.ps1
```

## Background mode

Closing the window exits Fufucode by default. Enable **Settings → Other → Background and tray** to keep the process, sessions and backend subprocesses running after the window closes: the tray icon restores the window, and its menu can show the window or exit. Only one Fufucode process runs per login session; launching it again brings the existing window forward (even from the tray) and the second process exits.

## Status

Actively developed. FUMO is the default kernel; backend plugins are installed on demand. The plugin marketplace is under active iteration. Mobile remote control is archived outside the active solution. `THIRD-PARTY-NOTICES.md` records the licence position; the application code has no licence file yet.

## LINK

https://linux.do
