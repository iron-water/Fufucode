<#
Deterministic public-repository privacy & hygiene guard (zero AI / zero external API calls).
Checks:
  1. No local-only private directories/files (*.local*, docs/, fucode/, AGENTS/CLAUDE/GEMINI.md, .env, private keys)
     in the tracked tree or pushed commit range.
  2. No hardcoded personal Windows/macOS/Linux user home paths (e.g. C:\Users\<real-user>\...) in tracked text files.
  3. No hardcoded AvaloniaUILicenseKey value in tracked build or runtimeconfig files.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$CommitRange = '',
    [string]$ScanDirectory = ''
)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
} else {
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}

$findings = [System.Collections.Generic.List[string]]::new()

# 1. Protected local-only paths and sensitive credential/cert file extensions
$protectedPathRegex = '(?i:^(?:docs|fucode|labs|android|runtime|reference|out|tmp|logs|AGENTS\.md|CLAUDE\.md|GEMINI\.md)(?:/|$)|\.local(?:\.|/|$)|^local\.dev\.props$|^\.(?:claude|fufucode|workbuddy|devin|playwright-mcp|zcodeignore)(?:/|$))'
$sensitiveFileRegex = '(?i:(?:^|/)\.env(?:\.(?!example$|sample$|template$)[^/]+)?$|\.(?:pem|p12|pfx|key|snk)$)'

function Test-ForbiddenPath {
    param([string]$RelativePath, [string]$Source)
    $norm = $RelativePath.Replace('\', '/') -replace '^\./', ''
    if ([string]::IsNullOrWhiteSpace($norm)) { return }
    if ($norm -cmatch $protectedPathRegex) {
        $findings.Add("[$Source] Protected local-only path must not enter public repo: $norm")
    } elseif ($norm -cmatch $sensitiveFileRegex) {
        $findings.Add("[$Source] Sensitive env/key/certificate file must not enter public repo: $norm")
    }
}

$trackedFiles = [System.Collections.Generic.List[string]]::new()
if ([string]::IsNullOrWhiteSpace($ScanDirectory)) {
    $treeOut = & git -C $RepoRoot ls-tree -r --name-only HEAD
    if ($LASTEXITCODE -ne 0) { throw "git ls-tree failed (exit $LASTEXITCODE)." }
    foreach ($p in $treeOut) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $trackedFiles.Add($p.Trim())
        Test-ForbiddenPath -RelativePath $p.Trim() -Source 'tree'
    }

    if (-not [string]::IsNullOrWhiteSpace($CommitRange)) {
        $histOut = & git -C $RepoRoot log --full-history --diff-merges=separate --no-renames --format= --name-only $CommitRange
        if ($LASTEXITCODE -ne 0) { throw "git log failed for range '$CommitRange' (exit $LASTEXITCODE)." }
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($p in $histOut) {
            $trimmed = $p.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed) -or -not $seen.Add($trimmed)) { continue }
            Test-ForbiddenPath -RelativePath $trimmed -Source "history:$CommitRange"
        }
    }
} else {
    $scanRoot = (Resolve-Path -LiteralPath $ScanDirectory).Path
    foreach ($file in Get-ChildItem -LiteralPath $scanRoot -Recurse -File -Force) {
        $rel = [IO.Path]::GetRelativePath($scanRoot, $file.FullName).Replace('\', '/')
        if ($rel -like '.git/*') { continue }
        $trackedFiles.Add($rel)
        Test-ForbiddenPath -RelativePath $rel -Source 'dir'
    }
}

# 2. Content checks on tracked text files
$baseDir = if ([string]::IsNullOrWhiteSpace($ScanDirectory)) { $RepoRoot } else { (Resolve-Path -LiteralPath $ScanDirectory).Path }
$binaryExts = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($ext in @('.png','.jpg','.jpeg','.gif','.webp','.ico','.bmp','.svg','.woff','.woff2','.ttf','.otf','.eot',
    '.exe','.dll','.pdb','.so','.dylib','.a','.o','.obj','.lib','.bin','.zip','.gz','.tar','.7z','.pdf','.mp3','.wav','.ogg','.mp4','.webm','.sqlite','.db')) {
    [void]$binaryExts.Add($ext)
}

$allowedUsers = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($u in @('test','user','users','alice','bob','charlie','dev','developer','demo','example','sample',
    'runner','runneradmin','ubuntu','admin','administrator','default','public','guest','username','yourname',
    'your-user','your_user','me','name','foo','bar','local','app','ci','bot','build','nobody','root','myuser','someone')) {
    [void]$allowedUsers.Add($u)
}

$homePathRegex = [regex]::new('(?:(?<![A-Za-z0-9_])(?i:[A-Z]:\\+Users\\+)([A-Za-z0-9._-]+)|(?<![A-Za-z0-9_])/(?:Users|home)/([A-Za-z0-9._-]+)/)', [System.Text.RegularExpressions.RegexOptions]::Compiled)
$licenseKeyRegex = [regex]::new('<AvaloniaUILicenseKey\b[^>]*>([^<$]+)</AvaloniaUILicenseKey>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [System.Text.RegularExpressions.RegexOptions]::Compiled)

foreach ($rel in $trackedFiles) {
    $norm = $rel.Replace('\', '/')
    if ($norm -eq 'scripts/ci/privacy-guard.ps1') { continue }
    $ext = [IO.Path]::GetExtension($norm)
    if ($binaryExts.Contains($ext)) { continue }

    $full = Join-Path $baseDir $norm
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    $item = Get-Item -LiteralPath $full
    if ($item.Length -gt 2MB) { continue }

    $lines = [IO.File]::ReadAllLines($full)
    for ($i = 0; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        foreach ($m in $homePathRegex.Matches($line)) {
            $user = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value }
            if ([string]::IsNullOrWhiteSpace($user) -or $user.StartsWith('.') -or $allowedUsers.Contains($user)) { continue }
            $findings.Add("[home-path] ${norm}:$($i + 1) contains hardcoded user home path ('$($m.Value)')")
        }
        foreach ($m in $licenseKeyRegex.Matches($line)) {
            $val = $m.Groups[1].Value.Trim()
            if (-not [string]::IsNullOrWhiteSpace($val)) {
                $findings.Add("[license-key] ${norm}:$($i + 1) embeds a literal AvaloniaUILicenseKey value")
            }
        }
    }
}

if ($findings.Count -gt 0) {
    Write-Host "Privacy guard FAILED with $($findings.Count) finding(s):" -ForegroundColor Red
    foreach ($f in $findings) { Write-Host "  - $f" -ForegroundColor Red }
    exit 1
}

Write-Host "Privacy guard PASSED ($($trackedFiles.Count) tracked files checked, 0 findings)."
exit 0
