<#
统一并行编译并裁剪提取标准插件载荷，以及（可选）发布本机扩展预览插件 preview.enhanced。
插件列表与宿主剥离规则的唯一事实源为 scripts/packaging/plugins-catalog.psd1。
#>
[CmdletBinding()]
param(
    [string]$AppStageDir = '',
    [string]$DistRoot = '',
    [switch]$BundledOnly,
    [switch]$DistOnly,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$ArtifactsPath = '',
    [string]$AppVersion = '',
    [switch]$NoRestore,
    [switch]$IncludeLocal,
    [switch]$StripAllPdbs,
    [switch]$CreateZips,
    [bool]$DisableSourceLink = $true
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$catalog = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'plugins-catalog.psd1')
$hostPatterns = @($catalog.HostStripPatterns)

if (!('Fufucode.PluginPayloadCopier' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;

namespace Fufucode
{
    public static class PluginPayloadCopier
    {
        private static bool MatchesPrefix(string name, string[] prefixes)
        {
            foreach (var p in prefixes)
            {
                if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static void CopyLean(
            string buildOutputDir,
            string destinationDir,
            string entryDll,
            string[] keepNames,
            string[] hostPrefixes,
            bool stripAllPdbs)
        {
            if (Directory.Exists(destinationDir))
                Directory.Delete(destinationDir, true);
            Directory.CreateDirectory(destinationDir);

            var entryBase = Path.GetFileNameWithoutExtension(entryDll);
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                entryDll,
                entryBase + ".pdb",
                entryBase + ".deps.json"
            };
            if (keepNames != null)
            {
                foreach (var k in keepNames)
                {
                    if (!string.IsNullOrWhiteSpace(k)) keep.Add(k);
                }
            }

            var srcFull = Path.GetFullPath(buildOutputDir);
            foreach (var file in Directory.EnumerateFiles(srcFull, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(srcFull, file);
                if (rel.StartsWith("runtimes\\", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("runtimes/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("ref\\", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("ref/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("refint\\", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("refint/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = Path.GetFileName(file);
                if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                {
                    if (stripAllPdbs) continue;
                    if (!name.StartsWith("Fufucode.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.StartsWith("Fufucode.Plugins.", StringComparison.OrdinalIgnoreCase) && !keep.Contains(name)) continue;
                    if (MatchesPrefix(name, hostPrefixes)) continue;
                }
                else
                {
                    if (name.StartsWith("Fufucode.Plugins.", StringComparison.OrdinalIgnoreCase) && !keep.Contains(name)) continue;
                    if (!keep.Contains(name) && MatchesPrefix(name, hostPrefixes)) continue;
                }

                var dest = Path.Combine(destinationDir, rel);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                File.Copy(file, dest, true);
            }
        }
    }
}
'@ -ErrorAction Stop
}

$hostPrefixes = @($hostPatterns | ForEach-Object { $_.TrimEnd('*') })

function Test-MatchesAnyPattern {
    param([string]$Name, [string[]]$Patterns)
    foreach ($pattern in $Patterns) {
        if ($Name -like $pattern) { return $true }
    }
    return $false
}

function Copy-LeanPluginPayload {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Entry,
        [Parameter(Mandatory = $true)][string]$BuildOutputDir,
        [Parameter(Mandatory = $true)][string]$DestinationDir,
        [bool]$StripAllPdbs
    )

    $entryDll = [string]$Entry.Dll
    $keepArray = @($Entry.Keep | ForEach-Object { [string]$_ })
    [Fufucode.PluginPayloadCopier]::CopyLean($BuildOutputDir, $DestinationDir, $entryDll, $keepArray, $hostPrefixes, $StripAllPdbs)

    $manifestDest = Join-Path $DestinationDir 'manifest.json'
    if (!(Test-Path -LiteralPath $manifestDest -PathType Leaf)) {
        $manifestSrc = Join-Path (Split-Path (Join-Path $root $Entry.Project) -Parent) 'manifest.json'
        if (Test-Path -LiteralPath $manifestSrc -PathType Leaf) {
            Copy-Item -LiteralPath $manifestSrc -Destination $manifestDest -Force
        } else {
            Write-Warning "$($Entry.Id): 源目录缺少 manifest.json，市场将视其为无载荷插件。"
        }
    }

    if (!(Test-Path -LiteralPath (Join-Path $DestinationDir $entryDll) -PathType Leaf)) {
        throw "插件 $($Entry.Id) 裁剪后缺少入口程序集：$entryDll"
    }
    if (!(Test-Path -LiteralPath $manifestDest -PathType Leaf)) {
        throw "插件 $($Entry.Id) 裁剪后缺少 manifest.json：$manifestDest"
    }
}

$standardEntries = @($catalog.Plugins | Where-Object {
    !$_.LocalOnly -and
    (!$BundledOnly -or $_.BundledInNativeSetup) -and
    (!$DistOnly -or $_.AlsoDistZip)
})

if ($standardEntries.Count -gt 0) {
    $mapFile = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-plugin-map-' + [guid]::NewGuid().ToString('N') + '.txt')
    try {
        $buildProj = Join-Path $root 'build/Plugins.Build.csproj'
        $buildArgs = @('build', $buildProj, '-c', $Configuration, '-m', '--nologo', '-v', 'q',
            "-p:PluginOutputMapFile=$mapFile")
        if ($NoRestore) { $buildArgs += '--no-restore' }
        if (![string]::IsNullOrWhiteSpace($ArtifactsPath)) { $buildArgs += @('--artifacts-path', $ArtifactsPath) }
        if (![string]::IsNullOrWhiteSpace($AppVersion)) { $buildArgs += "-p:Version=$AppVersion" }
        if ($DisableSourceLink) {
            $buildArgs += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
        }

        Write-Host "Building $($standardEntries.Count) plugins in parallel via Plugins.Build.csproj ($Configuration)..."
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) { throw 'Plugins parallel build failed.' }

        if (!(Test-Path -LiteralPath $mapFile -PathType Leaf)) {
            throw "Plugins.Build.csproj 未生成输出映射：$mapFile"
        }
        $outputByDll = @{}
        foreach ($line in Get-Content -LiteralPath $mapFile) {
            $trimmed = $line.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
            $dllName = [IO.Path]::GetFileName($trimmed)
            $outputByDll[$dllName] = Split-Path -Parent $trimmed
        }

        foreach ($entry in $standardEntries) {
            $dllName = [string]$entry.Dll
            $buildDir = $outputByDll[$dllName]
            if ([string]::IsNullOrWhiteSpace($buildDir) -or !(Test-Path -LiteralPath $buildDir -PathType Container)) {
                throw "未找到插件 $($entry.Id) 的编译输出目录（$dllName）。"
            }
            if (![string]::IsNullOrWhiteSpace($AppStageDir)) {
                $targetDir = Join-Path $AppStageDir $entry.StageSubdir
                $stripPdbs = $StripAllPdbs -or ($BundledOnly -and $entry.Id -eq 'performance.monitor')
                Copy-LeanPluginPayload -Entry $entry -BuildOutputDir $buildDir -DestinationDir $targetDir -StripAllPdbs:$stripPdbs
            }
            if (![string]::IsNullOrWhiteSpace($DistRoot)) {
                $distTarget = Join-Path $DistRoot $entry.Id
                Copy-LeanPluginPayload -Entry $entry -BuildOutputDir $buildDir -DestinationDir $distTarget -StripAllPdbs:$StripAllPdbs
                if ($CreateZips) {
                    $pluginZip = Join-Path $DistRoot "$($entry.Id)-1.0.0.zip"
                    Compress-Archive -Path (Join-Path $distTarget '*') -DestinationPath $pluginZip -Force
                    $zipLen = (Get-Item -LiteralPath $pluginZip).Length
                    Write-Host ("  -> Slimmed package $($entry.Id)-1.0.0.zip: {0:N0} bytes ({1:N2} KB)" -f $zipLen, ($zipLen / 1KB))
                }
            }
        }
    } finally {
        if (Test-Path -LiteralPath $mapFile) { Remove-Item -LiteralPath $mapFile -Force -ErrorAction SilentlyContinue }
    }
}

if ($IncludeLocal -and ![string]::IsNullOrWhiteSpace($AppStageDir)) {
    foreach ($localEntry in @($catalog.Plugins | Where-Object { $_.LocalOnly })) {
        $localProj = Join-Path $root $localEntry.Project
        if (!(Test-Path -LiteralPath $localProj -PathType Leaf)) { continue }
        Write-Host "Publishing $($localEntry.Id) plugin -> staging ..."
        $localOut = Join-Path $AppStageDir $localEntry.StageSubdir
        if (Test-Path -LiteralPath $localOut) { Remove-Item -LiteralPath $localOut -Recurse -Force }
        $pubArgs = @('publish', $localProj, '-c', $Configuration, '-r', $RuntimeIdentifier, '--self-contained', 'false',
            '-o', $localOut, '--nologo', '-v', 'q')
        if ($NoRestore) { $pubArgs += '--no-restore' }
        if (![string]::IsNullOrWhiteSpace($ArtifactsPath)) { $pubArgs += @('--artifacts-path', $ArtifactsPath) }
        if (![string]::IsNullOrWhiteSpace($AppVersion)) { $pubArgs += "-p:Version=$AppVersion" }
        if ($DisableSourceLink) {
            $pubArgs += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
        }
        & dotnet @pubArgs
        if ($LASTEXITCODE -ne 0) { throw "$($localEntry.Id) plugin publish failed." }

        $entryPrefix = [IO.Path]::GetFileNameWithoutExtension($localEntry.Dll) + '.*'
        Get-ChildItem -LiteralPath $localOut -File |
            Where-Object {
                $_.Name -ne 'manifest.json' -and $_.Name -notlike $entryPrefix -and
                ($_.Name -like 'Fufucode.*' -or
                 (Test-MatchesAnyPattern -Name $_.Name -Patterns ($hostPatterns + @('SkiaSharp.*'))) -or
                 (Test-Path -LiteralPath (Join-Path $AppStageDir $_.Name)))
            } |
            Remove-Item -Force
    }
}
