<#
Runs the solution's executable regression suites without live model probes.
Runs on Windows and Linux; requires .NET 11 and Git. Logs include explicit skipped probe projects.
Examples: pwsh scripts/test-offline.ps1
          pwsh scripts/test-offline.ps1 -NoBuild -Suite FuFuCode.Security.Tests
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string[]]$Suite = @(),
    [switch]$NoBuild,
    [ValidateRange(1, 3600)][int]$TimeoutSeconds = 300,
    [string]$OutputDirectory = '',
    [string]$ArtifactsPath = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('tmp/offline-tests-' + [guid]::NewGuid().ToString('N'))
}
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$fixtures = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('fufu-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName

# docs/ 只在本机存在（.git/info/exclude），CI 上没有；有就强制守卫，与离线回归同一道门。
$docsDir = Join-Path $root 'docs'
if ((Test-Path -LiteralPath $docsDir) -and (Test-Path -LiteralPath (Join-Path $docsDir '.docs-check-baseline.json'))) {
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-docs.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'docs 守卫失败：先修 docs 违规（scripts/check-docs.ps1），不要放宽基线。' }
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'generate-records-index.ps1') -Check
    if ($LASTEXITCODE -ne 0) { throw '记录索引过期：运行 pwsh scripts/generate-records-index.ps1' }
}
$projects = [regex]::Matches((Get-Content (Join-Path $root 'FuFuCode.sln') -Raw),
    '"(tests\\[^"\r\n]+\.csproj)"') | ForEach-Object { Join-Path $root $_.Groups[1].Value }
$excluded = @{
    'FuFuCode.App.Graph.Integration.Tests' = 'Live model/project integration requires explicit opt-in.'
    'FuFuCode.App.SelfTest' = 'Desktop self-test host with real-window suites; run on demand.'
}
if (!$IsWindows) {
    $excluded['FuFuCode.LayerFs.Tests'] = 'LayerFs is a Windows + WSL2 plugin.'
}
$known = @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
foreach ($name in $Suite) {
    if ($name -notin $known -or $excluded.ContainsKey($name)) { throw "Not an offline suite: $name" }
}
if (!$NoBuild) {
    $buildArgs = if ($ArtifactsPath) { @('--artifacts-path', $ArtifactsPath) } else { @() }
    & dotnet build (Join-Path $root 'FuFuCode.sln') -c $Configuration --nologo -m:1 @buildArgs *> (Join-Path $output 'build.log')
    if ($LASTEXITCODE -ne 0) { throw "Build failed; see $output/build.log" }
}

# A global.json SDK path is not used by a standalone apphost or by fixtures built outside the repo.
$dotnetRoot = & dotnet msbuild (Join-Path $root 'src/FuFuCode.Cli/FuFuCode.Cli.csproj') -nologo -getProperty:NetCoreRoot
if ($LASTEXITCODE -ne 0 -or !$dotnetRoot -or !(Test-Path -LiteralPath $dotnetRoot -PathType Container)) { throw 'Cannot locate the selected .NET SDK.' }
$arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()
$hostExeName = "FumoHost$(if ($IsWindows) { '.exe' })"
$hostExePath = if ($ArtifactsPath) {
    Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/FuFuCode.Daemon/$($Configuration.ToLowerInvariant())/$hostExeName"
} else {
    Join-Path $root "src/FuFuCode.Daemon/bin/$Configuration/net11.0/$hostExeName"
}
$results = [System.Collections.Generic.List[object]]::new()
foreach ($project in $projects) {
    $name = [IO.Path]::GetFileNameWithoutExtension($project)
    if ($Suite.Count -gt 0 -and $name -notin $Suite) { continue }
    if ($excluded.ContainsKey($name)) {
        $results.Add([pscustomobject]@{ Suite = $name; Status = 'Skipped'; Reason = $excluded[$name] })
        continue
    }
    [xml]$definition = Get-Content -LiteralPath $project -Raw
    $assembly = @($definition.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
    if (!$assembly) { $assembly = $name }
    $exe = Join-Path (Split-Path $project) "bin/$Configuration/net11.0/$assembly$(if ($IsWindows) { '.exe' })"
    if ($ArtifactsPath) {
        $exe = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/$name/$($Configuration.ToLowerInvariant())/$assembly$(if ($IsWindows) { '.exe' })"
    }
    $log = Join-Path $output "$name.log"
    $status = 'Failed'
    $exitCode = $null
    $process = $null
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        if (!(Test-Path -LiteralPath $exe)) { throw "Missing apphost: $exe; build before using -NoBuild." }
        $start = [Diagnostics.ProcessStartInfo]::new($exe)
        $start.WorkingDirectory = $root
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.Environment['DOTNET_ROOT'] = $dotnetRoot
        $start.Environment["DOTNET_ROOT_$arch"] = $dotnetRoot
        $start.Environment['PATH'] = $dotnetRoot + [IO.Path]::PathSeparator + $env:PATH
        if ($name -eq 'FuFuCode.Fui.Tests') {
            # These rendering fixtures exercise color terminals even when the CI runner is a dumb pipe.
            $start.Environment.Remove('NO_COLOR') | Out-Null
            $start.Environment['TERM'] = 'xterm-256color'
        }
        $start.Environment['FUFUCODE_DATA_ROOT'] = Join-Path $output "data/$name"
        if (Test-Path -LiteralPath $hostExePath -PathType Leaf) {
            $start.Environment['FUFUCODE_HOST_EXE'] = $hostExePath
        }
        $start.Environment['FUFUCODE_TEST_ROOT'] = $fixtures
        $start.Environment['FUFUCODE_GIT_TEST_ROOT'] = $fixtures
        $start.Environment['FUFUCODE_SKIP_UI_GROUP'] = '1'
        foreach ($key in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY')) {
            $start.Environment.Remove($key) | Out-Null
        }
        if ($name -eq 'FuFuCode.NativeCore.Tests') { $start.ArgumentList.Add('--all') }
        $process = [Diagnostics.Process]::Start($start)
        $process.StandardInput.Close()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $finished = $process.WaitForExit($TimeoutSeconds * 1000)
        if (!$finished) { $process.Kill($true); $process.WaitForExit(); $status = 'TimedOut' }
        $exitCode = $process.ExitCode
        [IO.File]::WriteAllText($log, $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult())
        if ($finished -and $exitCode -eq 0) { $status = 'Passed' }
    } catch {
        $_ | Out-String | Add-Content -LiteralPath $log
    } finally {
        if ($process) { $process.Dispose() }
    }
    $results.Add([pscustomobject]@{
        Suite = $name; Status = $status; ExitCode = $exitCode
        Seconds = [math]::Round($timer.Elapsed.TotalSeconds, 2); Log = $log; FixtureRoot = $fixtures
        SkippedChecks = @(Select-String -LiteralPath $log -Pattern '^\s*SKIP' | ForEach-Object { $_.Line })
    })
    Write-Host "$name : $status (exit $exitCode)"
    ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content (Join-Path $output 'results.json')
}
if ($Suite.Count -eq 0) {
    if ($IsWindows) {
        $wsExe = if ($ArtifactsPath) {
            Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/FuFuCode.GraphDevelopmentHost.Git.Tests/$($Configuration.ToLowerInvariant())/FuFuCode.GraphDevelopmentHost.Git.Tests.exe"
        } else {
            Join-Path $root "tests/FuFuCode.GraphDevelopmentHost.Git.Tests/bin/$Configuration/net11.0/FuFuCode.GraphDevelopmentHost.Git.Tests.exe"
        }
        $wsLog = Join-Path $output 'FuFuCode.GraphDevelopmentHost.Git.Tests.Workspace.log'
        $wsTimer = [Diagnostics.Stopwatch]::StartNew()
        $wsStatus = 'Failed'; $wsExit = $null; $wsProc = $null
        try {
            if (!(Test-Path -LiteralPath $wsExe)) { throw "Missing apphost: $wsExe" }
            $wsStart = [Diagnostics.ProcessStartInfo]::new($wsExe)
            $wsStart.WorkingDirectory = $root
            $wsStart.UseShellExecute = $false
            $wsStart.CreateNoWindow = $true
            $wsStart.RedirectStandardInput = $true
            $wsStart.RedirectStandardOutput = $true
            $wsStart.RedirectStandardError = $true
            $wsStart.Environment['DOTNET_ROOT'] = $dotnetRoot
            $wsStart.Environment["DOTNET_ROOT_$arch"] = $dotnetRoot
            $wsStart.Environment['PATH'] = $dotnetRoot + [IO.Path]::PathSeparator + $env:PATH
            $wsStart.Environment['FUFUCODE_DATA_ROOT'] = Join-Path $output 'data/FuFuCode.Workspace.Offline'
            $wsStart.Environment['FUFUCODE_TEST_ROOT'] = $fixtures
            $wsStart.Environment['FUFUCODE_GIT_TEST_ROOT'] = $fixtures
            $wsStart.ArgumentList.Add('--workspace')
            $wsProc = [Diagnostics.Process]::Start($wsStart)
            $wsProc.StandardInput.Close()
            $wsOut = $wsProc.StandardOutput.ReadToEndAsync()
            $wsErr = $wsProc.StandardError.ReadToEndAsync()
            $wsDone = $wsProc.WaitForExit($TimeoutSeconds * 1000)
            if (!$wsDone) { $wsProc.Kill($true); $wsProc.WaitForExit(); $wsStatus = 'TimedOut' }
            $wsExit = $wsProc.ExitCode
            [IO.File]::WriteAllText($wsLog, $wsOut.GetAwaiter().GetResult() + $wsErr.GetAwaiter().GetResult())
            if ($wsDone -and $wsExit -eq 0) { $wsStatus = 'Passed' }
        } catch {
            $_ | Out-String | Add-Content -LiteralPath $wsLog
        } finally {
            if ($wsProc) { $wsProc.Dispose() }
        }
        $results.Add([pscustomobject]@{
            Suite = 'FuFuCode.GraphDevelopmentHost.Git.Tests (--workspace)'; Status = $wsStatus; ExitCode = $wsExit
            Seconds = [math]::Round($wsTimer.Elapsed.TotalSeconds, 2); Log = $wsLog; FixtureRoot = $fixtures
        })
        Write-Host "FuFuCode.GraphDevelopmentHost.Git.Tests (--workspace) : $wsStatus (exit $wsExit)"
    }
    $scriptSuites = @(
        @{ Name = 'ext.fufu-magpie'; Tool = 'node'; Args = @('--test', 'ext/fufu-magpie/tests/fufucode.agent.test.js'); WorkDir = $root; Probe = (Join-Path $root 'ext/fufu-magpie/tests/fufucode.agent.test.js') },
        @{ Name = 'ext.browser-extension-src'; Tool = 'bun'; Args = @('test'); WorkDir = (Join-Path $root 'ext/browser-extension-src'); Probe = (Join-Path $root 'ext/browser-extension-src/package.json') },
        @{ Name = 'packaging.archive'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-archive.ps1'); WorkDir = $root; Probe = (Join-Path $root 'scripts/packaging/test-archive.ps1') },
        @{ Name = 'packaging.collect-notices'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-collect-notices.ps1'); WorkDir = $root; Probe = (Join-Path $root 'scripts/packaging/test-collect-notices.ps1') }
    )
    foreach ($entry in $scriptSuites) {
        if (!(Test-Path -LiteralPath $entry.Probe)) { continue }
        $cmd = Get-Command $entry.Tool -ErrorAction SilentlyContinue
        if (!$cmd) {
            $results.Add([pscustomobject]@{ Suite = $entry.Name; Status = 'Skipped'; Reason = "$($entry.Tool) not installed on PATH." })
            Write-Host "$($entry.Name) : Skipped ($($entry.Tool) not installed)"
            continue
        }
        $log = Join-Path $output "$($entry.Name).log"
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $status = 'Failed'
        $exitCode = $null
        $process = $null
        try {
            $start = [Diagnostics.ProcessStartInfo]::new($cmd.Source)
            $start.WorkingDirectory = $entry.WorkDir
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            foreach ($a in $entry.Args) { $start.ArgumentList.Add($a) }
            $process = [Diagnostics.Process]::Start($start)
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            $finished = $process.WaitForExit($TimeoutSeconds * 1000)
            if (!$finished) { $process.Kill($true); $process.WaitForExit(); $status = 'TimedOut' }
            $exitCode = $process.ExitCode
            [IO.File]::WriteAllText($log, $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult())
            if ($finished -and $exitCode -eq 0) { $status = 'Passed' }
        } catch {
            $_ | Out-String | Add-Content -LiteralPath $log
        } finally {
            if ($process) { $process.Dispose() }
        }
        $results.Add([pscustomobject]@{
            Suite = $entry.Name; Status = $status; ExitCode = $exitCode
            Seconds = [math]::Round($timer.Elapsed.TotalSeconds, 2); Log = $log
        })
        Write-Host "$($entry.Name) : $status (exit $exitCode)"
    }
}
ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content (Join-Path $output 'results.json')
$results | Group-Object Status | Format-Table Name, Count
Write-Host "Evidence: $output"
if (@($results | Where-Object { $_.Status -in @('Failed', 'TimedOut') }).Count -gt 0) { exit 1 }
