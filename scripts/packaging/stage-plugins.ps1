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
            bool stripAllPdbs,
            bool clearDestination)
        {
            if (clearDestination && Directory.Exists(destinationDir))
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
                    if (name.StartsWith("Fufucode.Extensions.", StringComparison.OrdinalIgnoreCase) && !keep.Contains(name)) continue;
                    if (MatchesPrefix(name, hostPrefixes)) continue;
                }
                else
                {
                    if (name.StartsWith("Fufucode.Extensions.", StringComparison.OrdinalIgnoreCase) && !keep.Contains(name)) continue;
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

function Copy-LeanPluginPayload {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Entry,
        [Parameter(Mandatory = $true)][hashtable]$OutputByDll,
        [Parameter(Mandatory = $true)][string]$BuildOutputDir,
        [Parameter(Mandatory = $true)][string]$DestinationDir,
        [bool]$StripAllPdbs
    )

    $entryDll = [string]$Entry.Dll
    $extraDlls = @($Entry.ExtraDlls | ForEach-Object { [string]$_ } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $allKeep = [Collections.Generic.List[string]]::new()
    foreach ($k in @($Entry.Keep)) {
        $ks = [string]$k
        if (![string]::IsNullOrWhiteSpace($ks)) { $allKeep.Add($ks) }
    }
    $entryBase = [IO.Path]::GetFileNameWithoutExtension($entryDll)
    $allKeep.Add($entryDll)
    $allKeep.Add("$entryBase.pdb")
    $allKeep.Add("$entryBase.deps.json")
    foreach ($extraDll in $extraDlls) {
        $extraBase = [IO.Path]::GetFileNameWithoutExtension($extraDll)
        $allKeep.Add($extraDll)
        $allKeep.Add("$extraBase.pdb")
        $allKeep.Add("$extraBase.deps.json")
    }
    $keepArray = $allKeep.ToArray()

    [Fufucode.PluginPayloadCopier]::CopyLean($BuildOutputDir, $DestinationDir, $entryDll, $keepArray, $hostPrefixes, $StripAllPdbs, $true)
    foreach ($extraDll in $extraDlls) {
        $extraDir = $OutputByDll[$extraDll]
        if ([string]::IsNullOrWhiteSpace($extraDir) -or !(Test-Path -LiteralPath $extraDir -PathType Container)) {
            throw "未找到插件 $($Entry.Id) 的附加程序集编译输出目录（$extraDll）。"
        }
        [Fufucode.PluginPayloadCopier]::CopyLean($extraDir, $DestinationDir, $extraDll, $keepArray, $hostPrefixes, $StripAllPdbs, $false)
    }

    $projDir = Split-Path (Join-Path $root $Entry.Project) -Parent
    $manifestSrc = Join-Path $projDir 'manifest.json'
    if (!(Test-Path -LiteralPath $manifestSrc -PathType Leaf)) {
        $manifestSrc = Join-Path (Split-Path $projDir -Parent) 'manifest.json'
    }
    $pluginRootDir = if (Test-Path -LiteralPath $manifestSrc -PathType Leaf) { Split-Path $manifestSrc -Parent } else { $projDir }

    $manifestDest = Join-Path $DestinationDir 'manifest.json'
    if (!(Test-Path -LiteralPath $manifestDest -PathType Leaf)) {
        if (Test-Path -LiteralPath $manifestSrc -PathType Leaf) {
            Copy-Item -LiteralPath $manifestSrc -Destination $manifestDest -Force
        } else {
            Write-Warning "$($Entry.Id): 源目录缺少 manifest.json，市场将视其为无载荷插件。"
        }
    }

    $copySubdirs = if ($Entry.ContainsKey('CopySubdirs')) {
        @($Entry.CopySubdirs | ForEach-Object { [string]$_ } | Where-Object { ![string]::IsNullOrWhiteSpace($_) })
    } else {
        @()
    }
    foreach ($subdir in $copySubdirs) {
        $subdirSrc = Join-Path $pluginRootDir $subdir
        if (!(Test-Path -LiteralPath $subdirSrc -PathType Container)) {
            throw "插件 $($Entry.Id) 缺少必需子目录：$subdirSrc"
        }
        $subdirDest = Join-Path $DestinationDir $subdir
        if (Test-Path -LiteralPath $subdirDest) { Remove-Item -LiteralPath $subdirDest -Recurse -Force }
        Copy-Item -LiteralPath $subdirSrc -Destination $subdirDest -Recurse -Force
        if (!(Test-Path -LiteralPath $subdirDest -PathType Container)) {
            throw "插件 $($Entry.Id) 复制后缺少子目录：$subdirDest"
        }
    }

    if (!(Test-Path -LiteralPath (Join-Path $DestinationDir $entryDll) -PathType Leaf)) {
        throw "插件 $($Entry.Id) 裁剪后缺少入口程序集：$entryDll"
    }
    foreach ($extraDll in $extraDlls) {
        if (!(Test-Path -LiteralPath (Join-Path $DestinationDir $extraDll) -PathType Leaf)) {
            throw "插件 $($Entry.Id) 裁剪后缺少附加程序集：$extraDll"
        }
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
                Copy-LeanPluginPayload -Entry $entry -OutputByDll $outputByDll -BuildOutputDir $buildDir -DestinationDir $targetDir -StripAllPdbs:$stripPdbs
            }
            if (![string]::IsNullOrWhiteSpace($DistRoot)) {
                $distTarget = Join-Path $DistRoot $entry.Id
                Copy-LeanPluginPayload -Entry $entry -OutputByDll $outputByDll -BuildOutputDir $buildDir -DestinationDir $distTarget -StripAllPdbs:$StripAllPdbs
                if ($CreateZips) {
                    # 插件独立版本取自实际随包的清单，不跟随宿主版本。
                    $manifest = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $distTarget 'manifest.json') | ConvertFrom-Json
                    $version = $manifest.version -as [semver]
                    if ($manifest.id -cne $entry.Id -or !$version) { throw "插件 $($entry.Id) 的清单标识或版本无效。" }
                    $zipName = "$($entry.Id)-$version.zip"
                    $pluginZip = Join-Path $DistRoot $zipName
                    Compress-Archive -Path (Join-Path $distTarget '*') -DestinationPath $pluginZip -Force
                    $zipLen = (Get-Item -LiteralPath $pluginZip).Length
                    Write-Host ("  -> Slimmed package ${zipName}: {0:N0} bytes ({1:N2} KB)" -f $zipLen, ($zipLen / 1KB))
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
        # 本机插件自带宿主没有的授权组件（Avalonia.Controls.PdfViewer / Documents / Charts / TreeDataGrid 等），
        # 不能套 HostStripPatterns 一律删除，否则载荷装不上、运行期直接 FileNotFound。
        # 只删宿主载荷里确实有同名文件的部分（宿主程序集先由默认加载上下文解析）和别的 Fufucode.* 宿主程序集；
        # $AppStageDir 既可能是安装根（app/ 在其下），也可能就是 app 目录。
        $hostBase = if (Test-Path -LiteralPath (Join-Path $AppStageDir 'app') -PathType Container) {
            Join-Path $AppStageDir 'app'
        } else {
            $AppStageDir
        }
        Get-ChildItem -LiteralPath $localOut -File |
            Where-Object {
                $_.Name -ne 'manifest.json' -and $_.Name -notlike $entryPrefix -and
                ($_.Name -like 'Fufucode.*' -or
                 (Test-Path -LiteralPath (Join-Path $hostBase $_.Name)))
            } |
            Remove-Item -Force
    }
}
