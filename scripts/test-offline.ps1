<#
Runs the solution's executable regression suites without live model probes.
Runs on Windows and Linux; requires .NET 11 and Git. Logs include explicit skipped probe projects.
Examples: pwsh scripts/test-offline.ps1
          pwsh scripts/test-offline.ps1 -NoBuild -Suite Fufucode.Security.Tests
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
$projects = [regex]::Matches((Get-Content (Join-Path $root 'Fufucode.sln') -Raw),
    '"(tests\\[^"\r\n]+\.csproj)"') | ForEach-Object { Join-Path $root $_.Groups[1].Value }
$excluded = @{
    'Fufucode.FakePi' = 'Child-process fixture, not a test entrypoint.'
    'Fufucode.FakeClaude' = 'Child-process fixture, not a test entrypoint.'
    'Fufucode.App.Graph.Integration.Tests' = 'Live model/project integration requires explicit opt-in.'
}
if (!$IsWindows) {
    $excluded['Fufucode.LayerFs.Tests'] = 'LayerFs is a Windows + WSL2 plugin.'
}
$known = @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
foreach ($name in $Suite) {
    if ($name -notin $known -or $excluded.ContainsKey($name)) { throw "Not an offline suite: $name" }
}
if (!$NoBuild) {
    $buildArgs = if ($ArtifactsPath) { @('--artifacts-path', $ArtifactsPath) } else { @() }
    & dotnet build (Join-Path $root 'Fufucode.sln') -c $Configuration --nologo -m:1 @buildArgs *> (Join-Path $output 'build.log')
    if ($LASTEXITCODE -ne 0) { throw "Build failed; see $output/build.log" }
}

# A global.json SDK path is not used by a standalone apphost or by fixtures built outside the repo.
$dotnetRoot = & dotnet msbuild (Join-Path $root 'src/Fufucode.Cli/Fufucode.Cli.csproj') -nologo -getProperty:NetCoreRoot
if ($LASTEXITCODE -ne 0 -or !$dotnetRoot -or !(Test-Path -LiteralPath $dotnetRoot -PathType Container)) { throw 'Cannot locate the selected .NET SDK.' }
$arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()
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
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.Environment['DOTNET_ROOT'] = $dotnetRoot
        $start.Environment["DOTNET_ROOT_$arch"] = $dotnetRoot
        $start.Environment['PATH'] = $dotnetRoot + [IO.Path]::PathSeparator + $env:PATH
        if ($name -eq 'Fufucode.Fui.Tests') {
            # These rendering fixtures exercise color terminals even when the CI runner is a dumb pipe.
            $start.Environment.Remove('NO_COLOR') | Out-Null
            $start.Environment['TERM'] = 'xterm-256color'
        }
        $start.Environment['FUFUCODE_DATA_ROOT'] = Join-Path $output "data/$name"
        $start.Environment['FUFUCODE_TEST_ROOT'] = $fixtures
        $start.Environment['FUFUCODE_GIT_TEST_ROOT'] = $fixtures
        $start.Environment['FUFUCODE_SKIP_UI_GROUP'] = '1'
        foreach ($key in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY')) {
            $start.Environment.Remove($key) | Out-Null
        }
        if ($name -in @('Fufucode.Core.Tests', 'Fufucode.Pi.Tests')) { $start.ArgumentList.Add('--offline') }
        if ($name -eq 'Fufucode.NativeCore.Tests') { $start.ArgumentList.Add('--all') }
        if ($name -eq 'Fufucode.ManagedWorkspace.Tests') { $start.ArgumentList.Add($fixtures) }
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
        Suite = $name; Status = $status; ExitCode = $exitCode
        Seconds = [math]::Round($timer.Elapsed.TotalSeconds, 2); Log = $log; FixtureRoot = $fixtures
        SkippedChecks = @(Select-String -LiteralPath $log -Pattern '^\s*SKIP' | ForEach-Object { $_.Line })
    })
    Write-Host "$name : $status (exit $exitCode)"
    ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content (Join-Path $output 'results.json')
}
ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content (Join-Path $output 'results.json')
$results | Group-Object Status | Format-Table Name, Count
Write-Host "Evidence: $output"
if (@($results | Where-Object { $_.Status -in @('Failed', 'TimedOut') }).Count -gt 0) { exit 1 }
