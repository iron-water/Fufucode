<#
Shared helpers for content-addressed native C binary caching and toolchain discovery
(used by build-native-host.ps1, build-launcher.ps1, and warm-native-hosts.ps1).
#>

function Resolve-MainRepoRoot {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)
    $full = [IO.Path]::GetFullPath($RepoRoot)
    try {
        $commonDir = & git -C $full rev-parse --path-format=absolute --git-common-dir 2>$null
        if ($LASTEXITCODE -eq 0 -and ![string]::IsNullOrWhiteSpace($commonDir)) {
            $candidate = Split-Path -Parent ([IO.Path]::GetFullPath($commonDir.Trim()))
            if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Container)) {
                return $candidate
            }
        }
    } catch { }
    return $full
}

function Get-NativeBinaryCacheDirectory {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)
    $mainRoot = Resolve-MainRepoRoot -RepoRoot $RepoRoot
    $cacheDir = Join-Path $mainRoot 'tmp\native-host-cache'
    New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
    return $cacheDir
}

function Find-MsvcVcvars64 {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if ($installPath) {
            $candidate = Join-Path $installPath.Trim() 'VC\Auxiliary\Build\vcvars64.bat'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }
    foreach ($base in @(
        'C:\Program Files (x86)\Microsoft Visual Studio',
        'C:\Program Files\Microsoft Visual Studio'
    )) {
        if (!(Test-Path -LiteralPath $base -PathType Container)) { continue }
        $found = Get-ChildItem -LiteralPath $base -Recurse -Filter 'vcvars64.bat' -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

function Resolve-NativeToolchain {
    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    $windres = Get-Command windres -ErrorAction SilentlyContinue
    if ($gcc -and $windres) {
        $gccInfo = Get-Item -LiteralPath $gcc.Source
        return [pscustomobject]@{
            Kind = 'gcc'
            GccPath = $gcc.Source
            WindresPath = $windres.Source
            VcvarsPath = $null
            Identity = "gcc|$($gcc.Source)|$($gccInfo.Length)|$($gccInfo.LastWriteTimeUtc.Ticks)"
        }
    }
    $vcvars = Find-MsvcVcvars64
    if (!$vcvars) { return $null }
    $vcInfo = Get-Item -LiteralPath $vcvars
    return [pscustomobject]@{
        Kind = 'msvc'
        GccPath = $null
        WindresPath = $null
        VcvarsPath = $vcvars
        Identity = "msvc|$vcvars|$($vcInfo.Length)|$($vcInfo.LastWriteTimeUtc.Ticks)"
    }
}

function Resolve-RepoDefaultVersion {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)
    $propsPath = Join-Path $RepoRoot 'build/Version.props'
    if (Test-Path -LiteralPath $propsPath -PathType Leaf) {
        try {
            [xml]$vpXml = Get-Content -LiteralPath $propsPath -Raw
            $ver = @($vpXml.SelectNodes('//Version') | ForEach-Object { $_.InnerText.Trim() } | Where-Object { $_ }) | Select-Object -First 1
            if ($ver) { return $ver }
        } catch { }
    }
    return '2.2.0'
}

function ConvertTo-VersionParts {
    param([Parameter(Mandatory = $true)][string]$AppVersion)
    $numericParts = @($AppVersion.Split('-')[0].Split('.')) | ForEach-Object {
        $value = 0
        if ([int]::TryParse($_, [ref]$value)) { $value } else { 0 }
    }
    $padded = ($numericParts + @(0, 0, 0, 0))[0..3]
    [pscustomobject]@{
        Csv = $padded -join ','
        Text = $padded -join '.'
    }
}

function Get-NativeBinaryCacheKey {
    param(
        [Parameter(Mandatory = $true)][string]$TargetKind,
        [Parameter(Mandatory = $true)][string]$Role,
        [Parameter(Mandatory = $true)][string]$NumericVersion,
        [Parameter(Mandatory = $true)][string]$ProductName,
        [Parameter(Mandatory = $true)][string]$InternalName,
        [Parameter(Mandatory = $true)][string]$ToolchainIdentity,
        [Parameter(Mandatory = $true)][string[]]$InputFiles
    )
    $sb = [Text.StringBuilder]::new()
    [void]$sb.AppendLine("kind=$TargetKind")
    [void]$sb.AppendLine("role=$Role")
    [void]$sb.AppendLine("ver=$NumericVersion")
    [void]$sb.AppendLine("prod=$ProductName")
    [void]$sb.AppendLine("int=$InternalName")
    [void]$sb.AppendLine("tc=$ToolchainIdentity")
    foreach ($file in $InputFiles) {
        $bytes = [IO.File]::ReadAllBytes($file)
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        [void]$sb.AppendLine("file=$([IO.Path]::GetFileName($file))|$hash")
    }
    $payload = [Text.Encoding]::UTF8.GetBytes($sb.ToString())
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($payload)).ToLowerInvariant()
}

function Save-NativeBinaryCache {
    param(
        [Parameter(Mandatory = $true)][string]$BinaryPath,
        [Parameter(Mandatory = $true)][string]$CacheFile
    )
    $cacheDir = Split-Path -Parent $CacheFile
    New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
    $temp = Join-Path $cacheDir ('.' + [IO.Path]::GetFileName($CacheFile) + '.' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        Copy-Item -LiteralPath $BinaryPath -Destination $temp -Force -ErrorAction Stop
        [IO.File]::Move($temp, $CacheFile, $true)
    } catch {
        if (!(Test-Path -LiteralPath $CacheFile -PathType Leaf)) { throw }
    } finally {
        if (Test-Path -LiteralPath $temp -PathType Leaf) {
            Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
        }
    }
}
