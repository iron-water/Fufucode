[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$AppVersion,
    [string]$ArtifactsPath,
    [string]$Commit = '',
    [switch]$FrameworkDependent,
    [switch]$SkipRuntimeStaging,
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $root 'src/Fufucode.Web/Fufucode.Web.csproj'
$webDir = Join-Path $PackageRoot 'web'
$publish = @('publish', $project, '-r', $RuntimeIdentifier, '-c', $Configuration, '--self-contained', 'false',
    '-o', $webDir, '-warnaserror', '--nologo', '-v', 'q')
if ($AppVersion) { $publish += "-p:Version=$AppVersion" }
if ($ArtifactsPath) { $publish += @('--artifacts-path', $ArtifactsPath) }
if ($NoRestore) { $publish += '--no-restore' }
$channel = if ([string]::IsNullOrWhiteSpace($env:FUFUCODE_BUILD_CHANNEL)) { 'local' } else { $env:FUFUCODE_BUILD_CHANNEL }
if ($channel -eq 'local') {
    $publish += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
}
if (!$FrameworkDependent -and !$SkipRuntimeStaging) {
    $hostRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    if ($hostRid -ne $RuntimeIdentifier) { throw "Web 共享运行时需在目标平台 $RuntimeIdentifier 发布，当前为 $hostRid。" }
    & (Join-Path $PSScriptRoot 'copy-shared-runtime.ps1') -Destination (Join-Path $PackageRoot 'cli/dotnet') `
        -RuntimeIdentifier $RuntimeIdentifier -MajorVersion 10 -IncludeAspNetCore | Out-Null
    if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw 'Web 共享运行时装配失败。' }
}
& dotnet @publish
if ($LASTEXITCODE -ne 0) { throw 'Fufucode.Web publish failed.' }

$webDll = Join-Path $webDir 'Fufucode.Web.dll'
$resolvedVersion = if (![string]::IsNullOrWhiteSpace($AppVersion)) { $AppVersion } else {
    (Get-Item -LiteralPath $webDll).VersionInfo.ProductVersion.Split('+')[0]
}
if ([string]::IsNullOrWhiteSpace($resolvedVersion)) { $resolvedVersion = '1.4.3' }
$resolvedCommit = $Commit
if ([string]::IsNullOrWhiteSpace($resolvedCommit)) {
    try {
        $c = & git -C $root rev-parse --short=12 HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and $c) { $resolvedCommit = $c.Trim() }
    } catch { }
}
$buildInfo = [ordered]@{
    version = $resolvedVersion
    builtAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    channel = $channel
}
if (![string]::IsNullOrWhiteSpace($resolvedCommit)) { $buildInfo.commit = $resolvedCommit }
if (![string]::IsNullOrWhiteSpace($env:FUFUCODE_GITHUB_REPOSITORY)) {
    $buildInfo.githubRepository = $env:FUFUCODE_GITHUB_REPOSITORY
}
$buildInfo | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $webDir 'build-info.json') -Encoding Utf8
