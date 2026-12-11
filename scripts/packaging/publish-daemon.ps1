<#
Publish the FumoHost background daemon only (H8).
By default publishes a portable single-file executable; pass -SharedRuntime to publish a lean
framework-dependent FumoHost that shares the CLI layer's .NET 11 runtime (<InstallRoot>\cli\dotnet)
and supports atomic hot-staging via host\current.txt -> host\versions\<id>\FumoHost.dll.
#>
[CmdletBinding()]
param(
    [string]$RuntimeIdentifier = 'win-x64',
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [string]$OutputDirectory,
    [string]$ArtifactsPath,
    [string]$AppVersion = '',
    [switch]$SharedRuntime,
    [switch]$NoRestore,
    [switch]$NoReadyToRun
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root "out/host/$RuntimeIdentifier" }
$output = [IO.Path]::GetFullPath($OutputDirectory)
$isWindowsTarget = $RuntimeIdentifier -like 'win-*'

$publishArgs = @('publish', (Join-Path $root 'src/FuFuCode.Daemon/FuFuCode.Daemon.csproj'),
    '-c', $Configuration, '-r', $RuntimeIdentifier, '-p:PublishTrimmed=false',
    '-o', $output, '--nologo', '-warnaserror')
if ($NoReadyToRun) {
    $publishArgs += '-p:PublishReadyToRun=false'
} elseif ($Configuration -eq 'Release') {
    $publishArgs += '-p:PublishReadyToRun=true'
}
if ($SharedRuntime) {
    $publishArgs += @('--self-contained', 'false', '-p:PublishSingleFile=false')
} else {
    $publishArgs += @('--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
}
if (![string]::IsNullOrWhiteSpace($AppVersion)) {
    $publishArgs += "-p:Version=$AppVersion"
}
if ($ArtifactsPath) { $publishArgs += @('--artifacts-path', $ArtifactsPath) }
if ($NoRestore) { $publishArgs += '--no-restore' }
$channel = if ([string]::IsNullOrWhiteSpace($env:FUFUCODE_BUILD_CHANNEL)) { 'local' } else { $env:FUFUCODE_BUILD_CHANNEL }
if ($channel -eq 'local') {
    $publishArgs += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw 'FumoHost publish failed.' }

$name = if ($isWindowsTarget) { 'FumoHost.exe' } else { 'FumoHost' }
$exePath = Join-Path $output $name
if ($SharedRuntime -and $isWindowsTarget) {
    $resolvedVersion = if (![string]::IsNullOrWhiteSpace($AppVersion)) { $AppVersion } else {
        (Get-Item -LiteralPath (Join-Path $output 'FumoHost.dll')).VersionInfo.ProductVersion.Split('+')[0]
    }
    $buildHostArgs = @{
        Role = 'host'
        Destination = $exePath
        ProductName = 'FumoHost'
        InternalName = 'FumoHost.exe'
    }
    if (![string]::IsNullOrWhiteSpace($resolvedVersion)) { $buildHostArgs.AppVersion = $resolvedVersion }
    & (Join-Path $PSScriptRoot 'build-native-host.ps1') @buildHostArgs
    if ($LASTEXITCODE -ne 0) { throw 'FumoHost native host build failed.' }
}

# Remove third-party PDBs to keep the daemon payload lean.
Get-ChildItem -LiteralPath $output -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -notlike 'FuFuCode.*.pdb' -and $_.Name -ne 'FumoHost.pdb' } |
    Remove-Item -Force -ErrorAction SilentlyContinue

$exe = Get-Item -LiteralPath $exePath -ErrorAction Stop
Write-Host "FumoHost: candidate $($exe.FullName) (mode=$(if ($SharedRuntime) { 'shared-runtime' } else { 'single-file' }))"
Write-Host "FumoHost SHA-256: $((Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash)"
