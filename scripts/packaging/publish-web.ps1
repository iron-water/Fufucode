[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$AppVersion,
    [string]$ArtifactsPath,
    [switch]$FrameworkDependent,
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../../src/Fufucode.Web/Fufucode.Web.csproj'
$publish = @('publish', $project, '-r', $RuntimeIdentifier, '-c', $Configuration, '--self-contained', 'false',
    '-o', (Join-Path $PackageRoot 'web'), '-warnaserror')
if ($AppVersion) { $publish += "-p:Version=$AppVersion" }
if ($ArtifactsPath) { $publish += @('--artifacts-path', $ArtifactsPath) }
if ($NoRestore) { $publish += '--no-restore' }
if (!$FrameworkDependent) {
    $hostRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    if ($hostRid -ne $RuntimeIdentifier) { throw "Web 共享运行时需在目标平台 $RuntimeIdentifier 发布，当前为 $hostRid。" }
    & (Join-Path $PSScriptRoot 'copy-shared-runtime.ps1') -Destination (Join-Path $PackageRoot 'cli/dotnet') `
        -RuntimeIdentifier $RuntimeIdentifier -MajorVersion 10 | Out-Null
    $versions = foreach ($line in (& dotnet --list-runtimes)) {
        if ($line -match '^Microsoft\.AspNetCore\.App (10\.\d+\.\d+) \[(.+)\]') {
            [pscustomobject]@{ Version = [version]$Matches[1]; Source = Join-Path $Matches[2] $Matches[1] }
        }
    }
    $framework = $versions | Sort-Object Version -Descending | Select-Object -First 1
    if (!$framework) { throw '发布 Web 需要 ASP.NET Core 10 运行时。' }
    $shared = Join-Path $PackageRoot 'cli/dotnet/shared/Microsoft.AspNetCore.App'
    New-Item -ItemType Directory -Force -Path $shared | Out-Null
    Copy-Item -LiteralPath $framework.Source -Destination $shared -Recurse -Force
}
& dotnet @publish
if ($LASTEXITCODE -ne 0) { throw 'Fufucode.Web publish failed.' }
