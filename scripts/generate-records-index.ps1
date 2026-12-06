<#
.SYNOPSIS
    生成 docs/archive/records/INDEX.md 的完整自动索引段。

.DESCRIPTION
    人工维护的是 INDEX.md 上半部分（策展条目）；本脚本只重写
    `<!-- BEGIN AUTO-INDEX -->` 与 `<!-- END AUTO-INDEX -->` 之间的段落，
    把 docs/archive/records 下每一份记录都列进去，保证入口可达性不再随人工索引衰减。

    标题取自文件首个 `# ` 标题（去掉前缀），过长截断。

.PARAMETER Root
    仓库根，默认由脚本位置推断。

.PARAMETER Check
    只校验现有自动段是否与磁盘一致，不写盘；不一致时退出码 1。

.EXAMPLE
    pwsh scripts/generate-records-index.ps1
    pwsh scripts/generate-records-index.ps1 -Check
#>
[CmdletBinding()]
param(
    [string]$Root,
    [switch]$Check
)

$ErrorActionPreference = 'Stop'
if (-not $Root) { $Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path }
$recordsDir = Join-Path $Root 'docs/archive/records'
$indexPath = Join-Path $recordsDir 'INDEX.md'
$beginMarker = '<!-- BEGIN AUTO-INDEX -->'
$endMarker = '<!-- END AUTO-INDEX -->'

function Get-Title {
    param([string]$Path)
    foreach ($line in ([IO.File]::ReadAllLines($Path) | Select-Object -First 40)) {
        if ($line -match '^#\s+(.+)$') {
            $t = ($Matches[1] -replace '[`*]', '').Trim()
            if ($t.Length -gt 70) { $t = $t.Substring(0, 70) + '…' }
            return $t
        }
    }
    return '(无标题)'
}

$files = Get-ChildItem -LiteralPath $recordsDir -Recurse -File -Filter *.md |
    Where-Object { $_.Name -notin @('INDEX.md', 'README.md') -and
                   $_.FullName -notmatch '[/\\]evidence[/\\]' -and
                   $_.FullName -notmatch '[/\\]dispatches[/\\]' }

$byMonth = $files | Group-Object {
    $rel = [IO.Path]::GetRelativePath($recordsDir, $_.FullName) -replace '\\', '/'
    if ($rel -notmatch '/') { '根目录（近期）' }
    elseif ($rel -match '^2026-(\d\d)/') { "2026-$($Matches[1])" }
    else { ($rel -split '/')[0] }
} | Sort-Object Name

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine($beginMarker)
[void]$sb.AppendLine()
[void]$sb.AppendLine('> 以下段落由 `scripts/generate-records-index.ps1` 生成，不要手改；上游策展条目写在上方。')
foreach ($g in $byMonth) {
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("### $($g.Name)（$($g.Count) 份）")
    [void]$sb.AppendLine()
    foreach ($f in ($g.Group | Sort-Object Name -Descending)) {
        $rel = ([IO.Path]::GetRelativePath($recordsDir, $f.FullName)) -replace '\\', '/'
        $title = Get-Title $f.FullName
        [void]$sb.AppendLine("- [$($f.Name)]($rel)：$title")
    }
}
[void]$sb.AppendLine()
[void]$sb.AppendLine($endMarker)
$generated = $sb.ToString().TrimEnd()

$existing = if (Test-Path -LiteralPath $indexPath) { [IO.File]::ReadAllText($indexPath) } else { '' }
$beginIdx = $existing.IndexOf($beginMarker)
$head = if ($beginIdx -ge 0) { $existing.Substring(0, $beginIdx).TrimEnd() } else { $existing.TrimEnd() }
if (-not $head) { $head = "# 记录入口索引`n" }
$expected = ($head + "`n`n" + $generated + "`n")

if ($Check) {
    if ($existing -ne $expected) {
        Write-Host '记录索引与磁盘不一致，请运行 pwsh scripts/generate-records-index.ps1' -ForegroundColor Red
        exit 1
    }
    Write-Host "记录索引一致（$($files.Count) 份）" -ForegroundColor Green
    exit 0
}

[IO.File]::WriteAllText($indexPath, $expected, (New-Object Text.UTF8Encoding $false))
Write-Host "已刷新 docs/archive/records/INDEX.md：$($files.Count) 份记录，$($byMonth.Count) 个分组" -ForegroundColor Green
