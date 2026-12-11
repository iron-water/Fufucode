<#
Automatically increments the 3rd SemVer component (Patch) in build/Version.props on every commit:
  - Invoked from .git/hooks/pre-commit (and pre-merge-commit) before commit creation.
  - Invoked from .git/hooks/post-commit to sync the real .git/index when `git commit --only`
    committed via a temporary index file, preserving any unrelated staged changes.

Skips auto-bumping when:
  - FUFUCODE_SKIP_VERSION_BUMP=1 is set, or inside rebase / cherry-pick / revert replay;
  - Nothing is staged in the active commit index (and not a merge commit);
  - Minor or Major version was already bumped in this commit (so X.Y+1.0 / X+1.0.0 stays at .0);
  - Patch was already manually bumped relative to HEAD, or the version carries a pre-release suffix.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('pre-commit', 'post-commit')][string]$Hook,
    [string]$VersionFile = 'build/Version.props'
)

$ErrorActionPreference = 'Stop'

if ($env:FUFUCODE_SKIP_VERSION_BUMP -eq '1') { exit 0 }

$normRel = $VersionFile.Replace('\', '/').TrimStart('/')

function Invoke-GitBytes {
    param(
        [Parameter(Mandatory = $true)][string]$WorkDir,
        [Parameter(Mandatory = $true)][string[]]$Args,
        [byte[]]$StdinBytes = $null
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new('git')
    $psi.WorkingDirectory = $WorkDir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = ($null -ne $StdinBytes)
    foreach ($arg in $Args) { $psi.ArgumentList.Add($arg) }

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        if ($null -ne $StdinBytes) {
            $proc.StandardInput.BaseStream.Write($StdinBytes, 0, $StdinBytes.Length)
            $proc.StandardInput.Close()
        }
        $ms = [System.IO.MemoryStream]::new()
        $copyTask = $proc.StandardOutput.BaseStream.CopyToAsync($ms)
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $copyTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            Bytes    = $ms.ToArray()
            Stderr   = $stderr
        }
    } finally {
        $proc.Dispose()
    }
}

function Resolve-GitPaths {
    param([string]$RepoRoot, [string[]]$Names)
    $gitArgs = [System.Collections.Generic.List[string]]::new()
    $gitArgs.Add('rev-parse')
    foreach ($n in $Names) {
        $gitArgs.Add('--git-path')
        $gitArgs.Add($n)
    }
    $out = @(& git -C $RepoRoot @gitArgs 2>$null)
    if ($LASTEXITCODE -ne 0 -or $out.Count -ne $Names.Count) { return @{} }
    $map = @{}
    for ($i = 0; $i -lt $Names.Count; $i++) {
        $raw = $out[$i].Trim()
        if ([string]::IsNullOrWhiteSpace($raw)) { continue }
        $map[$Names[$i]] = if ([System.IO.Path]::IsPathRooted($raw)) { $raw } else { [System.IO.Path]::GetFullPath((Join-Path $RepoRoot $raw)) }
    }
    return $map
}

function Test-HasHeadCommit {
    param([string]$RepoRoot)
    & git -C $RepoRoot rev-parse --verify --quiet HEAD *> $null
    return ($LASTEXITCODE -eq 0)
}

function Get-GitBlobHash {
    param([string]$RepoRoot, [string]$Spec)
    $out = (& git -C $RepoRoot rev-parse --verify --quiet $Spec 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($out)) { return $null }
    return $out.Trim()
}

function Parse-VersionPropsText {
    param([byte[]]$Bytes)
    if ($null -eq $Bytes -or $Bytes.Length -eq 0) { return $null }
    $hasBom = ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF)
    $enc = [System.Text.UTF8Encoding]::new($hasBom)
    $text = if ($hasBom) { $enc.GetString($Bytes, 3, $Bytes.Length - 3) } else { $enc.GetString($Bytes) }

    $m = [regex]::Match($text, '(<Version\b[^>]*>)([^<]*)(</Version>)')
    if (-not $m.Success) { return $null }

    $verGroup = $m.Groups[2]
    $rawVer = $verGroup.Value.Trim()
    $sm = [regex]::Match($rawVer, '^(\d+)\.(\d+)\.(\d+)$')
    return [pscustomobject]@{
        Text       = $text
        HasBom     = $hasBom
        ValueStart = $verGroup.Index
        ValueLen   = $verGroup.Length
        RawVersion = $rawVer
        IsPureXyz  = $sm.Success
        Major      = if ($sm.Success) { [int]$sm.Groups[1].Value } else { -1 }
        Minor      = if ($sm.Success) { [int]$sm.Groups[2].Value } else { -1 }
        Patch      = if ($sm.Success) { [int]$sm.Groups[3].Value } else { -1 }
    }
}

$topRaw = (& git rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($topRaw)) { exit 0 }
$top = [System.IO.Path]::GetFullPath($topRaw.Trim())
$absVersionFile = Join-Path $top $normRel
if (-not (Test-Path -LiteralPath $absVersionFile -PathType Leaf)) { exit 0 }

if ($Hook -eq 'post-commit') {
    # When committing via `git commit --only` / `git commit <path>`, Git commits from a temporary
    # next-index-*.lock file and leaves the real .git/index holding HEAD~1's Version.props.
    # Only refresh the real index entry when it still points to HEAD~1 (no intentional custom index change).
    $headBlob = Get-GitBlobHash -RepoRoot $top -Spec "HEAD:${normRel}"
    $prevBlob = Get-GitBlobHash -RepoRoot $top -Spec "HEAD~1:${normRel}"
    $idxBlob = Get-GitBlobHash -RepoRoot $top -Spec ":${normRel}"
    if ($headBlob -and $prevBlob -and $idxBlob -and ($headBlob -ne $prevBlob) -and ($idxBlob -eq $prevBlob)) {
        & git -C $top reset -q HEAD -- $normRel 2>$null
    }
    exit 0
}

# Pre-commit / pre-merge-commit handling:
$gitPaths = Resolve-GitPaths -RepoRoot $top -Names @('rebase-merge', 'rebase-apply', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'MERGE_HEAD')
foreach ($marker in @('rebase-merge', 'rebase-apply', 'CHERRY_PICK_HEAD', 'REVERT_HEAD')) {
    $markerPath = $gitPaths[$marker]
    if ($markerPath -and (Test-Path -LiteralPath $markerPath)) { exit 0 }
}

# Do not interfere if Version.props itself is currently conflicted / unmerged.
$unmerged = @(& git -C $top ls-files --unmerged -- $normRel 2>$null)
if ($LASTEXITCODE -eq 0 -and $unmerged.Count -gt 0) { exit 0 }

$hasHead = Test-HasHeadCommit -RepoRoot $top
$mergeHeadPath = $gitPaths['MERGE_HEAD']
$isMerge = ($mergeHeadPath -and (Test-Path -LiteralPath $mergeHeadPath))

if ($hasHead -and -not $isMerge) {
    # Git runs pre-commit before rejecting empty commits; bail out when nothing is staged.
    & git -C $top diff --cached --quiet *> $null
    if ($LASTEXITCODE -eq 0) { exit 0 }
}

$stagedRes = Invoke-GitBytes -WorkDir $top -Args @('cat-file', 'blob', ":${normRel}")
if ($stagedRes.ExitCode -ne 0) {
    if (-not $hasHead) { exit 0 }
    $stagedRes = Invoke-GitBytes -WorkDir $top -Args @('cat-file', 'blob', "HEAD:${normRel}")
    if ($stagedRes.ExitCode -ne 0) { exit 0 }
}

$stagedParsed = Parse-VersionPropsText -Bytes $stagedRes.Bytes
if ($null -eq $stagedParsed -or -not $stagedParsed.IsPureXyz) { exit 0 }

if ($hasHead) {
    $headRes = Invoke-GitBytes -WorkDir $top -Args @('cat-file', 'blob', "HEAD:${normRel}")
    if ($headRes.ExitCode -eq 0) {
        $headParsed = Parse-VersionPropsText -Bytes $headRes.Bytes
        if ($null -ne $headParsed -and $stagedParsed.RawVersion -ne $headParsed.RawVersion) {
            # Preserve any explicit version edit staged in this commit (Minor/Major release,
            # manual Patch adjustment, or graduating from a pre-release suffix).
            exit 0
        }
    }
}

$nextVersion = "$($stagedParsed.Major).$($stagedParsed.Minor).$($stagedParsed.Patch + 1)"

# Respect core.autocrlf by checking whether the working tree file has unstaged changes
# relative to the active commit index.
& git -C $top diff --quiet -- $normRel *> $null
$worktreeMatchesIndex = ($LASTEXITCODE -eq 0)

if ($worktreeMatchesIndex) {
    $wtBytes = [System.IO.File]::ReadAllBytes($absVersionFile)
    $wtParsed = Parse-VersionPropsText -Bytes $wtBytes
    if ($null -eq $wtParsed) { exit 0 }

    $updatedWtText = $wtParsed.Text.Substring(0, $wtParsed.ValueStart) +
        $nextVersion +
        $wtParsed.Text.Substring($wtParsed.ValueStart + $wtParsed.ValueLen)
    $enc = [System.Text.UTF8Encoding]::new($wtParsed.HasBom)
    [System.IO.File]::WriteAllText($absVersionFile, $updatedWtText, $enc)

    & git -C $top add -- $normRel
    if ($LASTEXITCODE -ne 0) { throw "Failed to stage bumped $normRel (exit $LASTEXITCODE)." }
} else {
    # Preserve any unstaged manual edit in working tree (e.g. from another parallel harness)
    # by writing the bumped blob directly into the active commit index.
    $updatedBlobText = $stagedParsed.Text.Substring(0, $stagedParsed.ValueStart) +
        $nextVersion +
        $stagedParsed.Text.Substring($stagedParsed.ValueStart + $stagedParsed.ValueLen)
    $enc = [System.Text.UTF8Encoding]::new($stagedParsed.HasBom)
    $blobBytes = $enc.GetBytes($updatedBlobText)
    if ($stagedParsed.HasBom) {
        $preamble = $enc.GetPreamble()
        $combined = New-Object byte[] ($preamble.Length + $blobBytes.Length)
        [Array]::Copy($preamble, 0, $combined, 0, $preamble.Length)
        [Array]::Copy($blobBytes, 0, $combined, $preamble.Length, $blobBytes.Length)
        $blobBytes = $combined
    }

    $hashRes = Invoke-GitBytes -WorkDir $top -Args @('hash-object', '-w', '--stdin', "--path=$normRel") -StdinBytes $blobBytes
    if ($hashRes.ExitCode -ne 0) { throw "git hash-object failed: $($hashRes.Stderr)" }
    $newSha = ([System.Text.Encoding]::ASCII.GetString($hashRes.Bytes)).Trim()
    & git -C $top update-index --cacheinfo "100644,$newSha,$normRel"
    if ($LASTEXITCODE -ne 0) { throw "git update-index failed for $normRel (exit $LASTEXITCODE)." }
}

Write-Host "[auto-version] $normRel`: $($stagedParsed.RawVersion) -> $nextVersion"
exit 0
