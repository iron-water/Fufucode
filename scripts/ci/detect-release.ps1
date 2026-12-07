<#
Detects whether build/Version.props represents a release bump relative to existing vX.Y.Z tags.
  - Major bump (X jumped) -> major release (Windows + Linux + Linux offline tests)
  - Minor bump (Y jumped, same X) -> minor release (Windows only, Linux skipped)
  - Patch only / unchanged / tag already exists / prerelease -> no release
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$VersionFile = 'build/Version.props',
    [string[]]$ExistingTags,
    [ValidateSet('auto', 'minor', 'major')][string]$ForceKind = 'auto',
    [string]$GithubOutput = ''
)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
} else {
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}

$versionPath = if ([IO.Path]::IsPathRooted($VersionFile)) { $VersionFile } else { Join-Path $RepoRoot $VersionFile }
if (-not (Test-Path -LiteralPath $versionPath -PathType Leaf)) {
    throw "Version file not found: $versionPath"
}

[xml]$propsXml = Get-Content -Raw -LiteralPath $versionPath
$versionNode = $propsXml.SelectSingleNode('/Project/PropertyGroup/Version')
if ($null -eq $versionNode -or [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
    throw "No <Version> element found in $versionPath"
}
$version = $versionNode.InnerText.Trim()

function Write-Decision {
    param(
        [bool]$ShouldRelease,
        [string]$ReleaseKind,
        [string]$VersionText,
        [string]$Tag,
        [string]$PreviousTag,
        [bool]$RunLinux,
        [string]$Reason
    )
    $result = [pscustomobject]@{
        should_release = $ShouldRelease
        release_kind   = $ReleaseKind
        version        = $VersionText
        tag            = $Tag
        previous_tag   = $PreviousTag
        run_linux      = $RunLinux
        reason         = $Reason
    }
    if (-not [string]::IsNullOrWhiteSpace($GithubOutput)) {
        $lines = @(
            "should_release=$($ShouldRelease.ToString().ToLowerInvariant())"
            "release_kind=$ReleaseKind"
            "version=$VersionText"
            "tag=$Tag"
            "previous_tag=$PreviousTag"
            "run_linux=$($RunLinux.ToString().ToLowerInvariant())"
            "reason=$Reason"
        )
        Add-Content -LiteralPath $GithubOutput -Value $lines -Encoding utf8
    }
    return $result
}

if ($version -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag "v$version" -PreviousTag '' `
        -RunLinux $false -Reason "Version '$version' is not a stable X.Y.Z SemVer; auto-release skipped."
    return
}

$currMajor = [int]$Matches[1]
$currMinor = [int]$Matches[2]
$currPatch = [int]$Matches[3]
$tag = "v$version"

$tags = @()
if ($PSBoundParameters.ContainsKey('ExistingTags')) {
    $tags = @($ExistingTags | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
} else {
    $rawTags = & git -C $RepoRoot tag --list 'v*'
    if ($LASTEXITCODE -ne 0) { throw "git tag --list failed (exit $LASTEXITCODE)." }
    $tags = @($rawTags | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

$stableTags = @()
foreach ($t in $tags) {
    if ($t -match '^v(\d+)\.(\d+)\.(\d+)$') {
        $stableTags += [pscustomobject]@{
            Tag   = $t
            Major = [int]$Matches[1]
            Minor = [int]$Matches[2]
            Patch = [int]$Matches[3]
        }
    }
}

$previous = $stableTags | Sort-Object Major, Minor, Patch -Descending | Select-Object -First 1
$previousTag = if ($previous) { $previous.Tag } else { '' }
$prevMajor = if ($previous) { $previous.Major } else { 0 }
$prevMinor = if ($previous) { $previous.Minor } else { 0 }

if ($tags -contains $tag) {
    Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Tag $tag already exists; skip duplicate release."
    return
}

if ($ForceKind -eq 'major') {
    Write-Decision -ShouldRelease $true -ReleaseKind 'major' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $true -Reason "Manual major release requested for $tag (previous: $previousTag)."
    return
}

if ($ForceKind -eq 'minor') {
    Write-Decision -ShouldRelease $true -ReleaseKind 'minor' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Manual minor release requested for $tag (previous: $previousTag)."
    return
}

if ($currMajor -gt $prevMajor) {
    Write-Decision -ShouldRelease $true -ReleaseKind 'major' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $true -Reason "Major version jumped ($previousTag -> $tag): run Linux checks and publish Windows + Linux release."
    return
}

if ($currMajor -eq $prevMajor -and $currMinor -gt $prevMinor) {
    Write-Decision -ShouldRelease $true -ReleaseKind 'minor' -VersionText $version -Tag $tag -PreviousTag $previousTag `
        -RunLinux $false -Reason "Minor version jumped ($previousTag -> $tag): publish Windows release (Linux skipped)."
    return
}

Write-Decision -ShouldRelease $false -ReleaseKind 'none' -VersionText $version -Tag $tag -PreviousTag $previousTag `
    -RunLinux $false -Reason "Patch-only or non-increasing version ($previousTag -> $tag): skip release."
