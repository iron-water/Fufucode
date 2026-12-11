<#
Installs local Git hooks (pre-commit, pre-merge-commit, post-commit) that invoke
scripts/git/bump-patch-version.ps1 to auto-increment build/Version.props Patch on every commit.
Preserves any pre-existing non-managed lines in existing hook files.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
} else {
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}

$commonDirOut = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($commonDirOut)) {
    throw "Not a Git repository: $RepoRoot"
}
$hooksDir = Join-Path ([System.IO.Path]::GetFullPath($commonDirOut.Trim())) 'hooks'
New-Item -ItemType Directory -Force -Path $hooksDir | Out-Null

$markerBegin = '# >>> FUFUCODE-AUTO-PATCH-HOOK >>>'
$markerEnd = '# <<< FUFUCODE-AUTO-PATCH-HOOK <<<'

function Install-ManagedHook {
    param(
        [Parameter(Mandatory = $true)][string]$HookFileName,
        [Parameter(Mandatory = $true)][ValidateSet('pre-commit', 'post-commit')][string]$Mode
    )

    $hookPath = Join-Path $hooksDir $HookFileName
    $block = @"
$markerBegin
_FUFUCODE_TOP="`$(git rev-parse --show-toplevel 2>/dev/null)"
if [ -n "`$_FUFUCODE_TOP" ] && [ -f "`$_FUFUCODE_TOP/scripts/git/bump-patch-version.ps1" ]; then
    pwsh -NoProfile -ExecutionPolicy Bypass -File "`$_FUFUCODE_TOP/scripts/git/bump-patch-version.ps1" -Hook $Mode
    _fufucode_rc=`$?
    if [ `$_fufucode_rc -ne 0 ]; then
        exit `$_fufucode_rc
    fi
fi
$markerEnd
"@

    $existing = ''
    if (Test-Path -LiteralPath $hookPath -PathType Leaf) {
        $existing = [System.IO.File]::ReadAllText($hookPath)
        $pattern = [regex]::Escape($markerBegin) + '[\s\S]*?' + [regex]::Escape($markerEnd) + '\r?\n?'
        $existing = [regex]::Replace($existing, $pattern, '')
    }

    $normalized = $existing.Replace("`r`n", "`n").TrimEnd()
    $blockLf = $block.Replace("`r`n", "`n").Trim()

    if ([string]::IsNullOrWhiteSpace($normalized)) {
        $finalText = "#!/bin/sh`n$blockLf`nexit 0`n"
    } else {
        if (-not $normalized.StartsWith('#!')) {
            $normalized = "#!/bin/sh`n$normalized"
        }
        # Insert before a final trailing `exit 0` if present so our hook actually runs.
        # Use a scriptblock MatchEvaluator so `$` variables in `$blockLf` are not treated as regex substitutions.
        if ($normalized -match '(?m)^exit 0\s*\z') {
            $finalText = [regex]::Replace($normalized, '(?m)^exit 0\s*\z', { param($m) "$blockLf`nexit 0" }) + "`n"
        } else {
            $finalText = "$normalized`n$blockLf`n"
        }
    }

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($hookPath, $finalText, $utf8NoBom)

    if (-not $IsWindows) {
        & chmod +x $hookPath
    }
    Write-Host "Installed hook: $hookPath ($Mode)"
}

Install-ManagedHook -HookFileName 'pre-commit' -Mode 'pre-commit'
Install-ManagedHook -HookFileName 'pre-merge-commit' -Mode 'pre-commit'
Install-ManagedHook -HookFileName 'post-commit' -Mode 'post-commit'
