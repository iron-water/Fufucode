<#
Assembles or verifies the single shared .NET runtime directory hosted at the CLI layer
(<InstallRoot>\cli\dotnet). App and FUI load this runtime instead of shipping duplicate copies.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$RuntimeIdentifier = 'win-x64',
    [int]$MajorVersion = 11,
    [switch]$VerifyOnly
)
$ErrorActionPreference = 'Stop'

function Compare-SemVerText {
    param([string]$Left, [string]$Right)
    $lParts = @($Left.Split('-')[0].Split('.') | ForEach-Object { [int]$_ })
    $rParts = @($Right.Split('-')[0].Split('.') | ForEach-Object { [int]$_ })
    for ($i = 0; $i -lt 4; $i++) {
        $lv = if ($i -lt $lParts.Count) { $lParts[$i] } else { 0 }
        $rv = if ($i -lt $rParts.Count) { $rParts[$i] } else { 0 }
        if ($lv -ne $rv) { return $lv.CompareTo($rv) }
    }
    $lPre = $Left.Contains('-')
    $rPre = $Right.Contains('-')
    if ($lPre -ne $rPre) { return $(if ($lPre) { -1 } else { 1 }) }
    return [string]::CompareOrdinal($Left, $Right)
}

function Get-HighestVersionDirectory {
    param([string]$Root, [int]$Major, [string]$RequiredFile)
    if (!(Test-Path -LiteralPath $Root -PathType Container)) { return $null }
    $best = $null
    foreach ($dir in Get-ChildItem -LiteralPath $Root -Directory) {
        if ($dir.Name -notmatch "^$Major\.\d+\.\d+") { continue }
        if ($RequiredFile -and !(Test-Path -LiteralPath (Join-Path $dir.FullName $RequiredFile) -PathType Leaf)) { continue }
        if ($null -eq $best -or (Compare-SemVerText $dir.Name $best.Name) -gt 0) {
            $best = $dir
        }
    }
    return $best
}

function Get-HostFxrFileName {
    param([string]$Rid)
    if ($Rid -like 'win-*') { return 'hostfxr.dll' }
    if ($Rid -like 'osx-*') { return 'libhostfxr.dylib' }
    return 'libhostfxr.so'
}

function Get-CoreClrFileName {
    param([string]$Rid)
    if ($Rid -like 'win-*') { return 'coreclr.dll' }
    if ($Rid -like 'osx-*') { return 'libcoreclr.dylib' }
    return 'libcoreclr.so'
}

function Sync-DirectoryFilesIfNeeded {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$DestinationDir
    )
    New-Item -ItemType Directory -Force -Path $DestinationDir | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $SourceDir -File) {
        $destPath = Join-Path $DestinationDir $file.Name
        if (Test-Path -LiteralPath $destPath -PathType Leaf) {
            $existing = [IO.FileInfo]::new($destPath)
            if ($existing.Length -eq $file.Length -and $existing.LastWriteTimeUtc -eq $file.LastWriteTimeUtc) {
                continue
            }
        }
        Copy-Item -LiteralPath $file.FullName -Destination $destPath -Force
    }
}

$destFull = [IO.Path]::GetFullPath($Destination)
$fxrName = Get-HostFxrFileName -Rid $RuntimeIdentifier
$coreClrName = Get-CoreClrFileName -Rid $RuntimeIdentifier

if ($VerifyOnly) {
    $fxrDir = Get-HighestVersionDirectory -Root (Join-Path $destFull 'host/fxr') -Major $MajorVersion -RequiredFile $fxrName
    $rtDir = Get-HighestVersionDirectory -Root (Join-Path $destFull 'shared/Microsoft.NETCore.App') -Major $MajorVersion -RequiredFile $coreClrName
    $infoPath = Join-Path $destFull 'runtime-info.json'
    if (!$fxrDir) { throw "共享运行时缺少 host/fxr/$MajorVersion.* ($fxrName)：$destFull" }
    if (!$rtDir) { throw "共享运行时缺少 shared/Microsoft.NETCore.App/$MajorVersion.* ($coreClrName)：$destFull" }
    if (!(Test-Path -LiteralPath (Join-Path $rtDir.FullName 'Microsoft.NETCore.App.deps.json') -PathType Leaf)) {
        throw "共享运行时缺少 Microsoft.NETCore.App.deps.json：$($rtDir.FullName)"
    }
    $info = if (Test-Path -LiteralPath $infoPath -PathType Leaf) {
        Get-Content -LiteralPath $infoPath -Raw | ConvertFrom-Json
    } else { $null }
    if ($info -and $info.rid -and $info.rid -ne $RuntimeIdentifier) {
        throw "共享运行时 RID 不匹配：期望 $RuntimeIdentifier，实际 $($info.rid)"
    }
    $global:LASTEXITCODE = 0
    return [pscustomobject]@{
        Root = $destFull
        Framework = 'Microsoft.NETCore.App'
        Major = $MajorVersion
        Version = $rtDir.Name
        FxrVersion = $fxrDir.Name
        Rid = $RuntimeIdentifier
    }
}

# global.json can select a repo-local SDK even when dotnet on PATH is an older system host.
# Ask the same SDK that publishes the CLI; this also resolves symlinks on Unix.
$cliProject = Join-Path $PSScriptRoot '../../src/FuFuCode.Cli/FuFuCode.Cli.csproj'
$dotnetRoot = & dotnet msbuild $cliProject -nologo -getProperty:NetCoreRoot
if ($LASTEXITCODE -ne 0 -or !$dotnetRoot -or !(Test-Path -LiteralPath $dotnetRoot -PathType Container)) {
    throw "无法定位发布 CLI 的 .NET SDK 运行时目录：$dotnetRoot"
}

$srcFxr = Get-HighestVersionDirectory -Root (Join-Path $dotnetRoot 'host/fxr') -Major $MajorVersion -RequiredFile $fxrName
if (!$srcFxr) { throw "未在本机 .NET 根目录找到 host/fxr/$MajorVersion.* ($fxrName)：$dotnetRoot" }
$srcRt = Get-HighestVersionDirectory -Root (Join-Path $dotnetRoot 'shared/Microsoft.NETCore.App') -Major $MajorVersion -RequiredFile $coreClrName
if (!$srcRt) { throw "未在本机 .NET 根目录找到 shared/Microsoft.NETCore.App/$MajorVersion.* ($coreClrName)：$dotnetRoot" }

$dstFxr = Join-Path $destFull ("host/fxr/$($srcFxr.Name)")
$dstRt = Join-Path $destFull ("shared/Microsoft.NETCore.App/$($srcRt.Name)")
New-Item -ItemType Directory -Force -Path $dstFxr, $dstRt | Out-Null

# 分发共用框架时保留工具链随附的运行时许可证与第三方声明。
foreach ($notice in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
    $sourceNotice = Join-Path $dotnetRoot $notice
    if (Test-Path -LiteralPath $sourceNotice -PathType Leaf) { Copy-Item -LiteralPath $sourceNotice -Destination $destFull -Force }
}

$fxrSrcFile = Get-Item -LiteralPath (Join-Path $srcFxr.FullName $fxrName)
$fxrDstPath = Join-Path $dstFxr $fxrName
$needFxrCopy = $true
if (Test-Path -LiteralPath $fxrDstPath -PathType Leaf) {
    $fxrExisting = [IO.FileInfo]::new($fxrDstPath)
    if ($fxrExisting.Length -eq $fxrSrcFile.Length -and $fxrExisting.LastWriteTimeUtc -eq $fxrSrcFile.LastWriteTimeUtc) {
        $needFxrCopy = $false
    }
}
if ($needFxrCopy) { Copy-Item -LiteralPath $fxrSrcFile.FullName -Destination $fxrDstPath -Force }
Sync-DirectoryFilesIfNeeded -SourceDir $srcRt.FullName -DestinationDir $dstRt

$runtimeInfo = [ordered]@{
    framework = 'Microsoft.NETCore.App'
    major = $MajorVersion
    version = $srcRt.Name
    fxrVersion = $srcFxr.Name
    rid = $RuntimeIdentifier
}
$runtimeInfo | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $destFull 'runtime-info.json') -Encoding UTF8

$result = & $PSCommandPath -Destination $destFull -RuntimeIdentifier $RuntimeIdentifier -MajorVersion $MajorVersion -VerifyOnly
Write-Host "Shared .NET runtime: $($result.Framework) $($result.Version) (fxr $($result.FxrVersion), $RuntimeIdentifier) -> $destFull"
return $result
