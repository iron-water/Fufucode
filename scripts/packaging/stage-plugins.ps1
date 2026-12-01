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
        [string[]]$HostPatterns,
        [bool]$StripAllPdbs,
        [string]$AppVersion
    )

    if (Test-Path -LiteralPath $DestinationDir) {
        Remove-Item -LiteralPath $DestinationDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $DestinationDir | Out-Null

    $entryDll = [string]$Entry.Dll
    $entryBase = [IO.Path]::GetFileNameWithoutExtension($entryDll)
    $keepNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    [void]$keepNames.Add($entryDll)
    [void]$keepNames.Add("$entryBase.pdb")
    [void]$keepNames.Add("$entryBase.deps.json")
    foreach ($k in @($Entry.Keep)) {
        if (![string]::IsNullOrWhiteSpace($k)) { [void]$keepNames.Add([string]$k) }
    }

    foreach ($file in Get-ChildItem -LiteralPath $BuildOutputDir -Recurse -File) {
        $rel = [IO.Path]::GetRelativePath($BuildOutputDir, $file.FullName)
        if ($rel -match '^(runtimes|ref|refint)([\\/]|$)') { continue }

        $name = $file.Name
        if ($name.EndsWith('.pdb', [StringComparison]::OrdinalIgnoreCase)) {
            if ($StripAllPdbs) { continue }
            if ($name -notlike 'Fufucode.*') { continue }
            if ($name -like 'Fufucode.Plugins.*' -and !$keepNames.Contains($name)) { continue }
            if (Test-MatchesAnyPattern -Name $name -Patterns $HostPatterns) { continue }
        } else {
            if ($name -like 'Fufucode.Plugins.*' -and !$keepNames.Contains($name)) { continue }
            if (!$keepNames.Contains($name) -and (Test-MatchesAnyPattern -Name $name -Patterns $HostPatterns)) { continue }
        }

        $dest = Join-Path $DestinationDir $rel
        $destParent = Split-Path -Parent $dest
        if (!(Test-Path -LiteralPath $destParent -PathType Container)) {
            New-Item -ItemType Directory -Force -Path $destParent | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
    }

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

        Write-Host "Building $($standardEntries.Count) plugins in parallel via Plugins.Build.proj ($Configuration)..."
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) { throw 'Plugins parallel build failed.' }

        if (!(Test-Path -LiteralPath $mapFile -PathType Leaf)) {
            throw "Plugins.Build.proj 未生成输出映射：$mapFile"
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
                Copy-LeanPluginPayload -Entry $entry -BuildOutputDir $buildDir -DestinationDir $targetDir `
                    -HostPatterns $hostPatterns -StripAllPdbs:$stripPdbs -AppVersion $AppVersion
            }
            if (![string]::IsNullOrWhiteSpace($DistRoot)) {
                $distTarget = Join-Path $DistRoot $entry.Id
                Copy-LeanPluginPayload -Entry $entry -BuildOutputDir $buildDir -DestinationDir $distTarget `
                    -HostPatterns $hostPatterns -StripAllPdbs:$StripAllPdbs -AppVersion $AppVersion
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
