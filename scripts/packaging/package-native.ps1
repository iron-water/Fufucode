<#
PKG-1 原生安装包渠道（零 Node / 零 Pi 运行时的极简 Setup 构建）。

范围与边界：
  - 只发布 Fufucode.App 与 Fufucode.Cli（win-x64 self-contained）；
  - 不打包 runtime/node、runtime/pi、extensions/fufucode-bridge、notices 与 Pi 启动脚本；
  - 产物：out/FufucodeNative.zip + out/Fufucode-Native-Setup.exe + integrity-native.sha256.json；
  - 全量渠道（scripts/packaging/package.ps1 + Fufucode.iss 的 Fufucode.zip / Fufucode-<版本>-setup.exe）
    保持独立，本脚本不删除也不依赖其产物。

设计理由（本机实测）：自有 FUMO 原生内核（纯 C# 实现）是默认后端；Pi/OMP/DSH/Codex 以后端插件形式
按需安装，Pi 插件的 Node/Pi 运行时由扩展包下发；原安装包在组合根把 runtime/pi 当硬依赖并在缺 Node/Pi 时
抛 FileNotFoundException，因此把两侧打进同一包会重新引入 Node 硬门槛。
#>
param(
    [Parameter(Mandatory = $true)][string]$AppVersion,
    [string]$OutName,
    # 打包目标平台。默认 Windows x64；同一源码可用 win-x64 / linux-x64 / osx-arm64 等
    # 分别产出独立安装包，不把其他平台的载荷塞进单一发布。
    [string]$RuntimeIdentifier = 'win-x64',
    # 框架依赖瘦身版：不携带 .NET 运行时，要求目标机已安装 .NET 10 Runtime。
    # 用户已有运行时（开发者/已装 .NET）时优先发这个版本；否则用默认自包含版。
    [switch]$FrameworkDependent
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$isWindowsTarget = $RuntimeIdentifier -like 'win-*'
# 非 Windows 包以 tar.gz 分发（zip 不保留可执行位），顶层目录名就是解压后看到的目录名。
$packageName = if ($isWindowsTarget) { if ($FrameworkDependent) { 'build-native-slim' } else { 'build-native' } }
    else { "fufucode-$RuntimeIdentifier" + $(if ($FrameworkDependent) { '-slim' } else { '' }) }
$packageRoot = Join-Path $root "out/$packageName"
$zipName = if ($FrameworkDependent) { 'FufucodeNative-Slim.zip' } else { 'FufucodeNative.zip' }
$zipPath = Join-Path $root "out/$zipName"
if ([string]::IsNullOrWhiteSpace($OutName)) {
    $OutName = if ($FrameworkDependent) { 'Fufucode-Native-Slim-Setup' } else { 'Fufucode-Native-Setup' }
}
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
# Windows 文件系统不记录 Unix 可执行位，在 Windows 上打出的 Linux 包解压后无法运行。
if (-not $isWindowsTarget -and $IsWindows) { throw "Build $RuntimeIdentifier packages on that platform (for example in WSL)." }

# 发布输出必须落在仓库内，避免误删仓库外目录。
if (-not [IO.Path]::GetFullPath($packageRoot).StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Native package output must stay inside the repository.'
}
if (Test-Path -LiteralPath $packageRoot) { Remove-Item -LiteralPath $packageRoot -Recurse -Force }
New-Item -ItemType Directory -Force $packageRoot | Out-Null

# --- 1. 分层发布：CLI 为最底层并托管唯一共享 .NET 10 运行时（cli/dotnet），App 与 FUI 独立且不再混入 CLI ---
$appDir = Join-Path $packageRoot 'app'
$cliDir = Join-Path $packageRoot 'cli'
New-Item -ItemType Directory -Force $appDir | Out-Null
New-Item -ItemType Directory -Force $cliDir | Out-Null

Write-Host "Publishing Fufucode.Cli $RuntimeIdentifier (shared-runtime, framework-dependent=$FrameworkDependent)..."
dotnet publish (Join-Path $root 'src/Fufucode.Cli/Fufucode.Cli.csproj') -c Release -r $RuntimeIdentifier --self-contained false "-p:Version=$AppVersion" -o $cliDir
if ($LASTEXITCODE -ne 0) { throw "Fufucode.Cli publish failed." }

if (-not $FrameworkDependent) {
    & (Join-Path $PSScriptRoot 'copy-shared-runtime.ps1') -Destination (Join-Path $cliDir 'dotnet') -RuntimeIdentifier $RuntimeIdentifier -MajorVersion 10 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to assemble shared .NET runtime under cli/dotnet.' }
}

Write-Host "Publishing Fufucode.App $RuntimeIdentifier (shared-runtime, decoupled from CLI)..."
dotnet publish (Join-Path $root 'src/Fufucode.App/Fufucode.App.csproj') -c Release -r $RuntimeIdentifier --self-contained false "-p:Version=$AppVersion" -o $appDir
if ($LASTEXITCODE -ne 0) { throw 'Fufucode.App publish failed.' }

& (Join-Path $PSScriptRoot 'publish-web.ps1') -PackageRoot $packageRoot -RuntimeIdentifier $RuntimeIdentifier `
    -AppVersion $AppVersion -FrameworkDependent:$FrameworkDependent

# 默认随包分发的对话增强插件：宿主首次启动从 app/plugins/<id> 播种到数据目录。
$interactiveUiDir = Join-Path $appDir 'plugins/chat.interactive-ui'
dotnet publish (Join-Path $root 'src/Fufucode.Plugins.InteractiveUI/Fufucode.Plugins.InteractiveUI.csproj') -c Release "-p:Version=$AppVersion" -o $interactiveUiDir
if ($LASTEXITCODE -ne 0) { throw 'Interactive UI plugin publish failed.' }
Get-ChildItem -LiteralPath $interactiveUiDir -Filter 'Fufucode.*.dll' |
    Where-Object { $_.Name -ne 'Fufucode.Plugins.InteractiveUI.dll' } |
    Remove-Item -Force
Get-ChildItem -LiteralPath $interactiveUiDir -Filter 'Avalonia*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force
if (Test-Path (Join-Path $interactiveUiDir 'runtimes')) { Remove-Item -LiteralPath (Join-Path $interactiveUiDir 'runtimes') -Recurse -Force }

# 默认随包的性能监控插件：PluginBootstrapper 只从 <程序目录>/plugins-dist/<id> 播种。
# 历史缺陷：本脚本只在第 7 段把它作为"可选 zip"发布到 out/plugins-dist，
# 从不放进包内，于是目录里标着"默认安装"、装机后却永远缺载荷。这里补上随包副本。
$performanceDir = Join-Path $appDir 'plugins-dist/performance.monitor'
New-Item -ItemType Directory -Force (Split-Path $performanceDir) | Out-Null
dotnet publish (Join-Path $root 'src/Fufucode.Plugins.PerformanceMonitor/Fufucode.Plugins.PerformanceMonitor.csproj') `
    -c Release "-p:Version=$AppVersion" -o $performanceDir
if ($LASTEXITCODE -ne 0) { throw 'Performance monitor plugin publish failed.' }
Get-ChildItem -LiteralPath $performanceDir -Filter 'Fufucode.*.dll' |
    Where-Object { $_.Name -ne 'Fufucode.Plugins.PerformanceMonitor.dll' } |
    Remove-Item -Force
foreach ($pattern in @('Avalonia*.dll', 'CommunityToolkit*.dll', '*.pdb')) {
    Get-ChildItem -LiteralPath $performanceDir -Filter $pattern -ErrorAction SilentlyContinue | Remove-Item -Force
}
if (Test-Path (Join-Path $performanceDir 'runtimes')) { Remove-Item -LiteralPath (Join-Path $performanceDir 'runtimes') -Recurse -Force }

# 平台守卫：非 Windows 的 Avalonia 平台后端按 RID 手工移除，Windows 包不带 X11 / Linux / macOS 后端。
$nonWindowsBackends = @('Avalonia.X11.dll', 'Avalonia.FreeDesktop.dll', 'Avalonia.FreeDesktop.AtSpi.dll',
    'Avalonia.Native.dll', 'Tmds.DBus.Protocol.dll')
if ($RuntimeIdentifier -like 'win-*') {
    foreach ($unused in $nonWindowsBackends) {
        $target = Join-Path $appDir $unused
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
    }
}

# Windows 专属入口：原生进程内 hostfxr 宿主（自动解析 cli\dotnet）+ 根目录 GUI 启动器。
if ($RuntimeIdentifier -like 'win-*') {
    & (Join-Path $PSScriptRoot 'build-native-host.ps1') -Role cli -Destination (Join-Path $cliDir 'Fufucode.Cli.exe') `
        -AppVersion $AppVersion -ProductName 'Fufucode CLI' -InternalName 'Fufucode.Cli.exe'
    if ($LASTEXITCODE -ne 0) { throw 'CLI native host build failed.' }
    Copy-Item -LiteralPath (Join-Path $cliDir 'Fufucode.Cli.exe') -Destination (Join-Path $cliDir 'fufucode.exe') -Force

    & (Join-Path $PSScriptRoot 'build-native-host.ps1') -Role app -Destination (Join-Path $appDir 'Fufucode.App.exe') `
        -AppVersion $AppVersion -ProductName 'Fufucode' -InternalName 'Fufucode.App.exe'
    if ($LASTEXITCODE -ne 0) { throw 'App native host build failed.' }

    # 部署根目录 GUI 启动器 Fufucode.exe：无参起 app\Fufucode.App.exe、有参转发 cli\Fufucode.Cli.exe。
    $launcherExe = Join-Path $packageRoot 'Fufucode.exe'
    & (Join-Path $PSScriptRoot 'build-launcher.ps1') -Destination $launcherExe -AppVersion $AppVersion
    if ($LASTEXITCODE -ne 0) { throw 'Fufucode launcher build failed.' }
}

# 解耦硬守卫：app/ 不得包含任何 CLI 入口或 Legacy 自动化程序集，cli/ 不得混入 App/Avalonia。
foreach ($forbiddenInApp in @('Fufucode.Cli.exe', 'Fufucode.Cli', 'Fufucode.Cli.dll', 'Fufucode.Cli.deps.json',
        'Fufucode.Cli.runtimeconfig.json', 'Fufucode.Automation.Legacy.dll', 'coreclr.dll', 'libcoreclr.so')) {
    if (Test-Path -LiteralPath (Join-Path $appDir $forbiddenInApp)) {
        throw "Decoupled app/ must not contain '$forbiddenInApp'."
    }
}
foreach ($forbiddenInCli in @('Fufucode.App.exe', 'Fufucode.App', 'Fufucode.App.dll', 'Avalonia.Base.dll')) {
    if (Test-Path -LiteralPath (Join-Path $cliDir $forbiddenInCli)) {
        throw "Decoupled cli/ must not contain '$forbiddenInCli'."
    }
}

# 共享运行时冒烟：CLI 必须通过 cli/dotnet（非系统 DOTNET_ROOT）正常启动。
$cliProbeData = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-cli-probe-' + [Guid]::NewGuid().ToString('N'))
try {
    $previousData = $env:FUFUCODE_DATA
    $previousDotnet = $env:DOTNET_ROOT
    $previousDotnetX64 = $env:DOTNET_ROOT_X64
    $env:FUFUCODE_DATA = $cliProbeData
    if (-not $FrameworkDependent) {
        if ($isWindowsTarget) {
            $env:DOTNET_ROOT = 'C:\fufucode-nonexistent-dotnet-probe'
            $env:DOTNET_ROOT_X64 = 'C:\fufucode-nonexistent-dotnet-probe'
        } else {
            $env:DOTNET_ROOT = Join-Path $cliDir 'dotnet'
        }
    }
    $cliExeName = if ($isWindowsTarget) { 'Fufucode.Cli.exe' } else { 'Fufucode.Cli' }
    $cliProbe = & (Join-Path $cliDir $cliExeName) --help 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Packaged CLI failed to start on shared cli/dotnet runtime: $($cliProbe -join [Environment]::NewLine)"
    }
} finally {
    $env:FUFUCODE_DATA = $previousData
    $env:DOTNET_ROOT = $previousDotnet
    $env:DOTNET_ROOT_X64 = $previousDotnetX64
    if (Test-Path -LiteralPath $cliProbeData) { Remove-Item -LiteralPath $cliProbeData -Recurse -Force -ErrorAction SilentlyContinue }
}

# 非 Windows 包：同一份 tar.gz 带 CLI（含共享运行时）、App、FUI、sh 入口与用户级安装脚本。
# Windows 的 FUI 由 fucode/publish-local.ps1 / deploy-install.ps1 独立安装。
if (-not $isWindowsTarget) {
    & (Join-Path $PSScriptRoot 'publish-fui.ps1') -RuntimeIdentifier $RuntimeIdentifier -Configuration Release `
        -OutputDirectory (Join-Path $packageRoot 'fui') -AppVersion $AppVersion -SharedRuntime
    $linux = Join-Path $PSScriptRoot 'linux'
    $binDir = Join-Path $packageRoot 'bin'
    $shareDir = Join-Path $packageRoot 'share'
    New-Item -ItemType Directory -Force $binDir, $shareDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $linux 'fufucode'), (Join-Path $linux 'fui') -Destination $binDir -Force
    Copy-Item -LiteralPath (Join-Path $linux 'install.sh') -Destination $packageRoot -Force
    Copy-Item -LiteralPath (Join-Path $root 'assets/icon/icon-256.png') -Destination (Join-Path $shareDir 'fufucode.png') -Force
    & chmod +x (Join-Path $binDir 'fufucode') (Join-Path $binDir 'fui') (Join-Path $packageRoot 'install.sh') `
        (Join-Path $appDir 'Fufucode.App') (Join-Path $cliDir 'Fufucode.Cli') (Join-Path $packageRoot 'fui/fui')
    if ($LASTEXITCODE -ne 0) { throw 'chmod failed.' }
}

# --- 分离符号文件（PDB）与 SDK 开发文档（XML），不随用户默认安装包发布 ---
$symbolsSuffix = if ($FrameworkDependent) { '-Slim' } else { '' }
$symbolsDir = Join-Path $root "out/symbols$symbolsSuffix"
if (Test-Path -LiteralPath $symbolsDir) { Remove-Item -LiteralPath $symbolsDir -Recurse -Force }
New-Item -ItemType Directory -Force $symbolsDir | Out-Null
$symbolsZip = Join-Path $root "out/FufucodeNative-Symbols$symbolsSuffix.zip"
if (Test-Path -LiteralPath $symbolsZip) { Remove-Item -LiteralPath $symbolsZip -Force }

$pdbFiles = Get-ChildItem -Path $packageRoot -Filter *.pdb -Recurse
Write-Host ("Found {0} PDB files ({1:N2} MB), separating to symbols archive..." -f $pdbFiles.Count, (($pdbFiles | Measure-Object -Property Length -Sum).Sum / 1MB))
foreach ($pdb in $pdbFiles) {
    $rel = $pdb.FullName.Substring($packageRoot.Length).TrimStart('\', '/')
    $dest = Join-Path $symbolsDir $rel
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Move-Item -LiteralPath $pdb.FullName -Destination $dest -Force
}
Compress-Archive -Path (Join-Path $symbolsDir '*') -DestinationPath $symbolsZip -Force
Write-Host "Symbols archive created: $symbolsZip ($([Math]::Round((Get-Item $symbolsZip).Length / 1MB, 2)) MB)"

# 移除 SDK 开发说明 XML（如 WebView2.Core.xml 0.584MB，非运行必需）
$docXmls = @('Microsoft.Web.WebView2.Core.xml')
foreach ($xml in $docXmls) {
    $targetXml = Join-Path $appDir $xml
    if (Test-Path -LiteralPath $targetXml) {
        Remove-Item -LiteralPath $targetXml -Force
    }
}

# 零代价清理（不改变任何运行时能力）：
# - PDB 已单独归档，DiaSymReader 只服务于 PDB 符号读取；
# - DesignerSupport 只服务于 XAML 设计器；
# - WebView2Loader 在 runtimes/<rid>/native 已有 deps.json 指向的唯一副本。
foreach ($name in @('Microsoft.DiaSymReader.Native.amd64.dll', 'Avalonia.DesignerSupport.dll')) {
    $target = Join-Path $appDir $name
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
}
$rootLoader = Join-Path $appDir 'WebView2Loader.dll'
$ridLoader = Join-Path $appDir "runtimes/$RuntimeIdentifier/native/WebView2Loader.dll"
if ((Test-Path -LiteralPath $rootLoader) -and (Test-Path -LiteralPath $ridLoader)) {
    Remove-Item -LiteralPath $rootLoader -Force
}

# --- 2. 原生包不得包含任何 Node/Pi 载荷 ---
# 这些路径一旦出现，说明发布把托管运行时又带了回来，必须在打包期失败而不是留到安装后。
$forbidden = @('runtime', 'extensions', 'notices')
foreach ($name in $forbidden) {
    if (Test-Path -LiteralPath (Join-Path $packageRoot $name)) {
        throw "Native package must not contain '$name' (managed runtime/extension payload)."
    }
}

# 验证：默认核心 App 包中严禁静态包含未安装插件的实现程序集（真实物理剥离）。
# performance.monitor 与 chat.interactive-ui 是唯一两个默认随包插件，不在此列：
# 它们在 app/plugins-dist 与 app/plugins 下作为独立载荷存在，不是 App 的静态依赖。
$forbiddenPluginDlls = @(
    # 后端插件：宿主不再静态依赖，插件载荷由 plugins-dist 下发。
    'Fufucode.Plugins.Pi.dll',
    'Fufucode.Plugins.Pi.dll',
    # 可选功能插件。
    'Fufucode.Plugins.BrowserUse.dll',
    'Fufucode.Plugins.Subagents.dll',
    'Fufucode.Plugins.ComputerUse.dll',
    'Fufucode.Plugins.Speech.dll',
    'Fufucode.Plugins.CronSchedules.dll',
    'Fufucode.Plugins.AeroSkin.dll',
    'Fufucode.Plugins.SkinMetro.dll',
    'Fufucode.Plugins.SkinMaterial3.dll',
    'Fufucode.Plugins.SkinLuna.dll',
    'Fufucode.Plugins.SkinLiquidGlass.dll',
    'Fufucode.Plugins.AutoDev.dll',
    'Fufucode.Plugins.Terminal.dll',
    'Fufucode.Plugins.LayerFs.dll',
    'Fufucode.Plugins.Browser.dll',
    'Fufucode.Plugins.Library.dll',
    'Fufucode.Plugins.LocalReview.dll'
)
foreach ($dll in $forbiddenPluginDlls) {
    if (Test-Path -LiteralPath (Join-Path $packageRoot "app/$dll")) {
        throw "Default app package must not contain uninstalled plugin assembly '$dll'."
    }
}
# 默认插件必须有真实载荷，否则"默认安装"是假的。
foreach ($required in @('app/plugins/chat.interactive-ui/manifest.json',
        'app/plugins-dist/performance.monitor/manifest.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageRoot $required))) {
        throw "Package is missing the bundled plugin payload '$required'."
    }
}

# --- 3. 原生启动器与说明（Windows 包才写 cmd/ps1 入口） ---
if ($RuntimeIdentifier -like 'win-*') {
Write-Host "Writing launchers..."
Set-Content -Path (Join-Path $packageRoot 'Fufucode.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
set "FUFUCODE_DATA=%LocalAppData%\Fufucode"
if not exist "%FUFUCODE_DATA%" mkdir "%FUFUCODE_DATA%"
set "APP_DIR=%~dp0app"
set "CLI_DIR=%~dp0cli"

if "%~1"=="" goto gui
if /i "%~1"=="--selftest" goto gui
if /i "%~1"=="--headless-ui" goto gui
"%CLI_DIR%\Fufucode.Cli.exe" %*
exit /b %ERRORLEVEL%
:gui
"%APP_DIR%\Fufucode.App.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'cli/fufucode.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
"%~dp0Fufucode.Cli.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'cli/Fufucode.Cli.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
"%~dp0Fufucode.Cli.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'Fufucode.ps1') -Value '$ErrorActionPreference = ''Stop''
$Env:FUFUCODE_DATA = Join-Path $Env:LocalAppData ''Fufucode''
$null = New-Item -ItemType Directory -Force $Env:FUFUCODE_DATA
$component = if ($args.Count -eq 0 -or $args[0] -eq ''--selftest'' -or $args[0] -eq ''--headless-ui'') { ''app\Fufucode.App.exe'' } else { ''cli\Fufucode.Cli.exe'' }
$exe = Join-Path $PSScriptRoot $component
& $exe @args
exit $LASTEXITCODE
' -Encoding Utf8
}

if (-not $isWindowsTarget) {
Set-Content -Path (Join-Path $packageRoot 'README.txt') -Value @"
Fufucode native package ($RuntimeIdentifier)

Install for the current user (no root needed):
  ./install.sh                  copies this folder to ~/.local/lib/fufucode, links fufucode and fui
                                into ~/.local/bin and adds a desktop menu entry
  ./install.sh --prefix DIR     install somewhere else
  ./install.sh --uninstall      remove the installation; user data is kept

Run:
  fufucode                  start the desktop app (detached from the terminal)
  fufucode --selftest       headless self-test
  fufucode <command>        run the CLI (for example: fufucode status)
  fufucode open [path]      open a project in the desktop app
  fui                       terminal UI

Layout:
  cli/              lowest layer: Fufucode.Cli$(if (-not $FrameworkDependent) { ' + shared .NET 10 runtime (cli/dotnet)' } else { ' (framework-dependent)' })
  app/              desktop GUI (Fufucode.App, decoupled from CLI, shares cli/dotnet)
  fui/              terminal UI (fui, shares cli/dotnet)
  bin/              sh entries used by the links in ~/.local/bin
  share/            desktop icon
  integrity-native.sha256.json   SHA256 manifest of every shipped file

Data is written to ~/.local/share/Fufucode (or `$XDG_DATA_HOME/Fufucode); set FUFUCODE_DATA_ROOT to use
another folder. The desktop app needs an X11 or Wayland (XWayland) session.
Windows-only features are reported as unavailable: LayerFS, Win32 screen capture and input,
and the embedded WebView2 browser.
"@
} else {
Set-Content -Path (Join-Path $packageRoot 'README.txt') -Value @"
Fufucode native package (PKG-1)

Run:
  Fufucode.exe              start the native app (GUI, no console)
  Fufucode.exe --selftest   headless self-test (no desktop session required)
  Fufucode.exe <command>    run the CLI (for example: settings get --json)
  Fufucode.cmd              legacy batch launcher (kept for scripting)
  Fufucode.ps1              PowerShell launcher, same arguments as Fufucode.cmd
  cli\fufucode.cmd          CLI REPL; installed cli/ is added to the user PATH
  cli\fufucode.exe          native CLI entry (preferred by PATH, direct Ctrl+C)
  fufucode <command>        installed CLI (open a new terminal after installation)

Layout:
  cli/              lowest layer: Fufucode.Cli + fufucode.exe$(if (-not $FrameworkDependent) { ' + shared .NET 10 runtime (cli/dotnet)' } else { ' (framework-dependent slim)' })
  app/              desktop GUI (Avalonia 12.1.3, decoupled from CLI, shares cli/dotnet)
  integrity-native.sha256.json   SHA256 manifest of every shipped file

This package ships ONLY the native core (CLI + App). It contains no Node
runtime, no Pi runtime and no bundled extensions, so the default FUMO native
backend (pure C#) starts and runs with zero Node/Python/external-agent processes.

Pi, OMP, DSH and Codex are optional backend plugins: install them from the marketplace,
which provisions each plugin's own runtime (Node, Pi bundle, OMP/Codex binary). FUMO
remains the default kernel. Never copy runtime/node or runtime/pi into this layout by hand.

Data is written to %LocalAppData%\Fufucode (agent, sessions, desktop.db, logs, exports;
the legacy pi-agent directory is still read for backward compatibility).

Unverified: code signing and automatic plugin upgrade.
The embedded browser requires Microsoft Edge WebView2 Runtime on the target machine.
If unavailable, the app reports the missing runtime and offers an external-browser fallback.
Installer validation evidence is maintained separately in docs/records/.
"@
}

# --- Build marker: local channel discovery; release builds write the github channel ---
$buildChannel = if ($env:FUFUCODE_BUILD_CHANNEL) { $env:FUFUCODE_BUILD_CHANNEL } else { 'local' }
$githubRepo = $env:FUFUCODE_GITHUB_REPOSITORY
$buildCommit = $null
try { $buildCommit = (& git -C $root rev-parse --short=12 HEAD 2>$null); if ($LASTEXITCODE -ne 0) { $buildCommit = $null } } catch { }
$buildInfo = [ordered]@{
    version = $AppVersion
    builtAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    channel = $buildChannel
}
if ($buildCommit) { $buildInfo.commit = $buildCommit.Trim() }
if (-not [string]::IsNullOrWhiteSpace($githubRepo)) { $buildInfo.githubRepository = $githubRepo }
$buildInfo | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $appDir 'build-info.json') -Encoding Utf8
if (Test-Path -LiteralPath $cliDir) { $buildInfo | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $cliDir 'build-info.json') -Encoding Utf8 }
Write-Host "Build marker: channel=$buildChannel version=$AppVersion"

# --- 4. 发布文件完整性清单 ---
& (Join-Path $PSScriptRoot 'integrity.ps1') -Mode Write -PackageRoot $packageRoot -ManifestName 'integrity-native.sha256.json'

# --- 5. 归档（归档校验器同样按 integrity-native.sha256.json 逐文件校验） ---
Write-Host "Archiving native package..."
New-Item -ItemType Directory -Force (Split-Path $zipPath) | Out-Null
if ($isWindowsTarget) {
    & (Join-Path $PSScriptRoot 'archive-package.ps1') -PackageRoot $packageRoot -Destination $zipPath -ManifestName 'integrity-native.sha256.json'
} else {
    # tar 保留可执行位；归档前按清单复核，避免把与清单不符的目录打进包。
    & (Join-Path $PSScriptRoot 'integrity.ps1') -Mode Verify -PackageRoot $packageRoot -ManifestName 'integrity-native.sha256.json' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Package tree does not match its integrity manifest.' }
    $zipPath = Join-Path $root ("out/Fufucode-$AppVersion-$RuntimeIdentifier" + $(if ($FrameworkDependent) { '-slim' } else { '' }) + '.tar.gz')
    & tar -czf $zipPath -C (Split-Path $packageRoot) $packageName
    if ($LASTEXITCODE -ne 0) { throw 'tar failed.' }
}
Write-Host "Package: $zipPath"
$zipSize = (Get-Item $zipPath).Length
Write-Host ("{0:N0} bytes ({1:N2} MB)" -f $zipSize, ($zipSize / 1MB))
Write-Host "Component sizes:"
Get-ChildItem -Directory $packageRoot | ForEach-Object {
    $size = (Get-ChildItem -Recurse -LiteralPath $_.FullName | Measure-Object -Property Length -Sum).Sum
    Write-Host ('  {0}: {1:N1} MB' -f $_.Name, ($size / 1MB))
}

# --- 6. Inno Setup 编译（仅 Windows；其它 RID 只产出 zip） ---
if ($RuntimeIdentifier -like 'win-*') {
    & (Join-Path $PSScriptRoot 'build-installer-version.ps1') -AppVersion $AppVersion -OutName $OutName `
        -IssName 'Fufucode-Native.iss' -PackageRoot $packageRoot -PayloadRoot $packageName -NoManifest
    if ($LASTEXITCODE -ne 0) { throw 'Native installer build failed.' }
} else {
    Write-Host "Skipping Inno Setup installer for $RuntimeIdentifier (zip only)."
}

# --- 7. 独立发布可选插件分发包（plugins-dist，按需瘦身与依赖池分离） ---
$distRoot = Join-Path $root 'out/plugins-dist'
if (Test-Path -LiteralPath $distRoot) { Remove-Item -LiteralPath $distRoot -Recurse -Force }
New-Item -ItemType Directory -Force $distRoot | Out-Null
$sharedDistPool = Join-Path $distRoot '.shared-packages'
New-Item -ItemType Directory -Force $sharedDistPool | Out-Null

$plugins = @(
    @{ Id = 'workspace.subagents'; Project = 'src/Fufucode.Plugins.Subagents/Fufucode.Plugins.Subagents.csproj' },
    @{ Id = 'agent.browser-use'; Project = 'src/Fufucode.Plugins.BrowserUse/Fufucode.Plugins.BrowserUse.csproj' },
    @{ Id = 'agent.computer-use'; Project = 'src/Fufucode.Plugins.ComputerUse/Fufucode.Plugins.ComputerUse.csproj' },
    @{ Id = 'service.speech-synthesis'; Project = 'src/Fufucode.Plugins.Speech/Fufucode.Plugins.Speech.csproj' },
    @{ Id = 'automation.cron'; Project = 'src/Fufucode.Plugins.CronSchedules/Fufucode.Plugins.CronSchedules.csproj' },
    @{ Id = 'skin.aero'; Project = 'src/Fufucode.Plugins.AeroSkin/Fufucode.Plugins.AeroSkin.csproj' },
    @{ Id = 'skin.metro'; Project = 'src/Fufucode.Plugins.SkinMetro/Fufucode.Plugins.SkinMetro.csproj' },
    @{ Id = 'skin.material3'; Project = 'src/Fufucode.Plugins.SkinMaterial3/Fufucode.Plugins.SkinMaterial3.csproj' },
    @{ Id = 'skin.luna'; Project = 'src/Fufucode.Plugins.SkinLuna/Fufucode.Plugins.SkinLuna.csproj' },
    @{ Id = 'skin.liquidglass'; Project = 'src/Fufucode.Plugins.SkinLiquidGlass/Fufucode.Plugins.SkinLiquidGlass.csproj' },
    @{ Id = 'workspace.terminal'; Project = 'src/Fufucode.Plugins.Terminal/Fufucode.Plugins.Terminal.csproj' },
    @{ Id = 'workspace.layerfs'; Project = 'src/Fufucode.Plugins.LayerFs/Fufucode.Plugins.LayerFs.csproj' },
    @{ Id = 'workspace.browser'; Project = 'src/Fufucode.Web/BrowserPlugin/Fufucode.Plugins.Browser.csproj' },
    @{ Id = 'workspace.library'; Project = 'src/Fufucode.Plugins.Library/Fufucode.Plugins.Library.csproj' },
    @{ Id = 'workspace.local-review'; Project = 'src/Fufucode.Plugins.LocalReview/Fufucode.Plugins.LocalReview.csproj' },
    # 性能监控插件：可选安装，默认包不含其程序集。
    @{ Id = 'performance.monitor'; Project = 'src/Fufucode.Plugins.PerformanceMonitor/Fufucode.Plugins.PerformanceMonitor.csproj' },
    # 草图绘制插件：默认不安装；用户从插件市场安装后才向输入栏贡献入口。
    @{ Id = 'tool.sketch'; Project = 'src/Fufucode.Plugins.Sketch/Fufucode.Plugins.Sketch.csproj' },
    @{ Id = 'tool.memory'; Project = 'src/Fufucode.Plugins.Memory/Fufucode.Plugins.Memory.csproj' },
    # 五类后端插件结构完全同级；各自携带协议适配器，运行时由用户安装或按需下发。
    @{ Id = 'backend.pi'; Project = 'src/Fufucode.Plugins.Pi/Fufucode.Plugins.Pi.csproj' },
    @{ Id = 'backend.omp'; Project = 'src/Fufucode.Plugins.Omp/Fufucode.Plugins.Omp.csproj' },
    @{ Id = 'backend.claude'; Project = 'src/Fufucode.Plugins.Claude/Fufucode.Plugins.Claude.csproj' },
    @{ Id = 'backend.codex'; Project = 'src/Fufucode.Plugins.Codex/Fufucode.Plugins.Codex.csproj' },
    @{ Id = 'backend.dsh'; Project = 'src/Fufucode.Plugins.Dsh/Fufucode.Plugins.Dsh.csproj' }
)

# 宿主已提供的共享核心与基础运行时程序集（严禁在插件包中重复打包第二份）
$hostAssemblies = @(
    'Fufucode.Core.*',
    'Fufucode.Fumo.*',
    # Fufucode.Pi.* 已迁出为后端插件载荷，宿主不再提供，无需剥离。
    'Fufucode.App.*',
    'Fufucode.App.Abstractions.*',
    'Avalonia.*',
    'Microsoft.Web.WebView2.*',
    'Microsoft.Data.Sqlite.*',
    'SQLitePCLRaw.*',
    'CommunityToolkit.Mvvm.*'
)

foreach ($p in $plugins) {
    $pluginId = $p.Id
    $proj = Join-Path $root $p.Project
    $targetDir = Join-Path $distRoot $pluginId
    Write-Host "Publishing independent plugin '$pluginId' to plugins-dist (lean package)..."
    dotnet publish $proj -c Release "-p:Version=$AppVersion" -o $targetDir
    if ($LASTEXITCODE -ne 0) { throw "Plugin $pluginId publish failed." }

    # 1. 物理剥离宿主已有的程序集
    foreach ($pattern in $hostAssemblies) {
        Get-ChildItem -Path $targetDir -Filter $pattern | Remove-Item -Force -Recurse
    }
    # 2. 剥离无用的跨平台非 win-x64 原生运行时
    $runtimesDir = Join-Path $targetDir 'runtimes'
    if (Test-Path -LiteralPath $runtimesDir) {
        Remove-Item -LiteralPath $runtimesDir -Recurse -Force
    }

    # 3. 复制 manifest.json
    $manifestSrc = Join-Path (Split-Path $proj) 'manifest.json'
    if (Test-Path -LiteralPath $manifestSrc) {
        Copy-Item -LiteralPath $manifestSrc -Destination $targetDir -Force
    }
    $pluginZip = Join-Path $distRoot "$pluginId-1.0.0.zip"
    Compress-Archive -Path (Join-Path $targetDir '*') -DestinationPath $pluginZip -Force
    $zipLen = (Get-Item $pluginZip).Length
    Write-Host ("  -> Slimmed package $pluginId-1.0.0.zip: {0:N0} bytes ({1:N2} KB)" -f $zipLen, ($zipLen / 1KB))
}

# --- 8. 生成官方主程序更新清单（仅默认自包含渠道） ---
$setupPath = Join-Path $root "out/$OutName.exe"
if (-not $FrameworkDependent -and (Test-Path -LiteralPath $setupPath)) {
    $setupBytes = (Get-Item $setupPath).Length
    $setupSha256 = (Get-FileHash -Path $setupPath -Algorithm SHA256).Hash
    $updateManifest = [ordered]@{
        version = $AppVersion
        releaseDate = (Get-Date).ToUniversalTime().ToString("o")
        releaseNotes = "Fufucode 原生生产包更新 (v$AppVersion)：FUMO 为默认内核（纯 C# 实现），Pi/OMP/DSH/Codex 为可选后端插件；包含物理插件市场、共享依赖池管理与完整自测链路。"
        packageUrl = "$OutName.exe"
        sha256 = $setupSha256
        packageSizeBytes = $setupBytes
        minCompatibleVersion = "1.0.0"
        signaturePolicy = "Unsigned"
    }
    $feedJson = ConvertTo-Json $updateManifest -Depth 5
    Set-Content -Path (Join-Path $root 'out/feed.json') -Value $feedJson -Encoding Utf8
    Write-Host "Generated update feed manifest: out\feed.json (v$AppVersion, SHA-256: $setupSha256)"
}

Write-Host "PKG-1 Native packaging complete with slimmed plugin packages and update feed manifest."
