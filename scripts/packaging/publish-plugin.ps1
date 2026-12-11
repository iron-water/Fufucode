<#
Build one optional plugin as a lean package that the host can install under
<InstallRoot>\ext\<id> (or %LOCALAPPDATA%\Fufucode\plugins\<id>).

The host resolves Fufucode.Core/Fumo/App/Avalonia/Microsoft.* and other shared
assemblies from its own load context. Keeping second copies in the plugin
package creates type-identity drift across upgrades, so those files and
unneeded native runtime folders are physically removed here.
#>
param(
    [Parameter(Mandatory = $true)][string]$Project,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [string]$Version,
    [string]$ZipPath,
    [string]$ArtifactsPath = '',
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$projectPath = [IO.Path]::GetFullPath((Join-Path $root $Project))
if (!(Test-Path -LiteralPath $projectPath -PathType Leaf)) { throw "插件项目不存在：$projectPath" }
$projectDir = Split-Path $projectPath -Parent
$manifestPath = Join-Path $projectDir 'manifest.json'
if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    $pluginRootDir = Split-Path $projectDir -Parent
    $candidateManifest = Join-Path $pluginRootDir 'manifest.json'
    if (Test-Path -LiteralPath $candidateManifest -PathType Leaf) {
        $manifestPath = $candidateManifest
    }
}
if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw "插件 manifest 不存在：$manifestPath" }
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
$id = [string]$manifest.id
if ([string]::IsNullOrWhiteSpace($id)) { throw "manifest 缺少 id：$manifestPath" }
$pluginRootDir = Split-Path $manifestPath -Parent
$keepNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$hostPatterns = @()
$catalogPath = Join-Path $PSScriptRoot 'plugins-catalog.psd1'
if (Test-Path -LiteralPath $catalogPath -PathType Leaf) {
    $catalog = Import-PowerShellDataFile -LiteralPath $catalogPath
    $hostPatterns = @($catalog.HostStripPatterns)
    $catalogEntry = @($catalog.Plugins | Where-Object { $_.Id -eq $id }) | Select-Object -First 1
    if ($null -ne $catalogEntry -and $catalogEntry.ContainsKey('Keep')) {
        foreach ($k in @($catalogEntry.Keep)) {
            if (![string]::IsNullOrWhiteSpace([string]$k)) { [void]$keepNames.Add(([string]$k).Trim()) }
        }
    }
}
if ($hostPatterns.Count -eq 0) {
    throw "plugins-catalog.psd1 缺少 HostStripPatterns：$catalogPath"
}

function Get-ManifestAssemblies {
    param([Parameter(Mandatory = $true)]$Manifest)
    $list = [Collections.Generic.List[string]]::new()
    $add = {
        param([string]$Raw)
        if ([string]::IsNullOrWhiteSpace($Raw)) { return }
        $name = $Raw.Trim()
        if ($name -notmatch '\.(dll|exe)$') { $name = "$name.dll" }
        if (!$list.Contains($name)) { [void]$list.Add($name) }
    }
    $fumoProp = $Manifest.PSObject.Properties['fumo']
    if ($null -ne $fumoProp) { & $add ([string]$fumoProp.Value) }
    $facesProp = $Manifest.PSObject.Properties['faces']
    if ($null -ne $facesProp -and $null -ne $facesProp.Value) {
        foreach ($prop in $facesProp.Value.PSObject.Properties) {
            & $add ([string]$prop.Value)
        }
    }
    $binProp = $Manifest.PSObject.Properties['bin']
    if ($null -ne $binProp) { & $add ([string]$binProp.Value) }
    return $list.ToArray()
}

$expectedAssemblies = @(Get-ManifestAssemblies -Manifest $manifest)
if ($expectedAssemblies.Count -eq 0) {
    throw "manifest 缺少扩展入口定义（fumo / faces / bin）：$manifestPath"
}
$binPropMain = $manifest.PSObject.Properties['bin']
$hostProgramOnly = ($null -ne $binPropMain -and ![string]::IsNullOrWhiteSpace([string]$binPropMain.Value))
foreach ($asm in $expectedAssemblies) {
    [void]$keepNames.Add($asm)
    $asmBase = [IO.Path]::GetFileNameWithoutExtension($asm)
    [void]$keepNames.Add("$asmBase.runtimeconfig.json")
    if ($hostProgramOnly) {
        [void]$keepNames.Add("$asmBase.exe")
        [void]$keepNames.Add($asmBase)
    } else {
        [void]$keepNames.Add("$asmBase.deps.json")
    }
}

$projectsToPublish = [Collections.Generic.List[string]]::new()
[void]$projectsToPublish.Add($projectPath)
if ((Split-Path $projectDir -Leaf) -ieq 'Core') {
    $avaloniaDir = Join-Path (Split-Path $projectDir -Parent) 'Avalonia'
    if (Test-Path -LiteralPath $avaloniaDir -PathType Container) {
        foreach ($extraProj in @(Get-ChildItem -LiteralPath $avaloniaDir -Filter '*.csproj' -File | Sort-Object Name)) {
            [void]$projectsToPublish.Add($extraProj.FullName)
        }
    }
}

$output = if ([IO.Path]::IsPathRooted($OutputDirectory)) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    [IO.Path]::GetFullPath((Join-Path $root $OutputDirectory))
}
$staging = Join-Path $root ("tmp/publish-plugin-$([guid]::NewGuid().ToString('N'))")
$repoPrefix = $root.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
if (!([IO.Path]::GetFullPath($staging)).StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw '插件临时目录越界。'
}
New-Item -ItemType Directory -Force -Path $staging | Out-Null
try {
    $hostPrefixes = @($hostPatterns | ForEach-Object { $_.TrimEnd('*') })
    $channel = if ([string]::IsNullOrWhiteSpace($env:FUFUCODE_BUILD_CHANNEL)) { 'local' } else { $env:FUFUCODE_BUILD_CHANNEL }
    foreach ($pubProj in $projectsToPublish) {
        $subStage = Join-Path $staging ('.part-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force -Path $subStage | Out-Null
        $args = @('publish', $pubProj, '-c', $Configuration, '-o', $subStage, '--nologo', '-v', 'q', '-p:ErrorOnDuplicatePublishOutputFiles=false')
        if ($NoRestore) { $args += '--no-restore' }
        if (![string]::IsNullOrWhiteSpace($ArtifactsPath)) { $args += @('--artifacts-path', $ArtifactsPath) }
        if (![string]::IsNullOrWhiteSpace($Version)) { $args += "-p:Version=$Version" }
        if ($channel -eq 'local') {
            $args += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
        }
        & dotnet @args
        if ($LASTEXITCODE -ne 0) { throw "插件 publish 失败：$id ($pubProj)" }

        if ($hostProgramOnly) {
            Get-ChildItem -LiteralPath $subStage -File -ErrorAction SilentlyContinue |
                Where-Object { !$keepNames.Contains($_.Name) } |
                ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
            foreach ($dir in @(Get-ChildItem -LiteralPath $subStage -Directory -ErrorAction SilentlyContinue)) {
                Remove-Item -LiteralPath $dir.FullName -Recurse -Force
            }
        } else {
            Get-ChildItem -LiteralPath $subStage -File -ErrorAction SilentlyContinue |
                Where-Object {
                    $name = $_.Name
                    if ($keepNames.Contains($name)) { return $false }
                    if ($name.EndsWith('.pdb', [StringComparison]::OrdinalIgnoreCase)) { return $true }
                    foreach ($prefix in $hostPrefixes) {
                        if ($name.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $true }
                    }
                    return $false
                } |
                ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
        }
        $runtimes = Join-Path $subStage 'runtimes'
        if (Test-Path -LiteralPath $runtimes) { Remove-Item -LiteralPath $runtimes -Recurse -Force }
        Copy-Item -Path (Join-Path $subStage '*') -Destination $staging -Recurse -Force
        Remove-Item -LiteralPath $subStage -Recurse -Force
    }

    $manifestCopy = $manifest.PSObject.Copy()
    if (![string]::IsNullOrWhiteSpace($Version)) { $manifestCopy.version = $Version }
    $manifestCopy | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $staging 'manifest.json') -Encoding utf8

    foreach ($asm in $expectedAssemblies) {
        if (!(Test-Path -LiteralPath (Join-Path $staging $asm) -PathType Leaf)) {
            throw "插件发布结果缺少清单程序集：$asm"
        }
    }

    if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    Copy-Item -Path (Join-Path $staging '*') -Destination $output -Recurse -Force
    if (!(Test-Path -LiteralPath (Join-Path $output 'manifest.json') -PathType Leaf)) {
        throw "插件安装目录缺少 manifest.json：$output"
    }
    foreach ($asm in $expectedAssemblies) {
        if (!(Test-Path -LiteralPath (Join-Path $output $asm) -PathType Leaf)) {
            throw "插件安装目录不完整：$output（缺少 $asm）"
        }
    }
    if (![string]::IsNullOrWhiteSpace($ZipPath)) {
        $zip = if ([IO.Path]::IsPathRooted($ZipPath)) {
            [IO.Path]::GetFullPath($ZipPath)
        } else {
            [IO.Path]::GetFullPath((Join-Path $root $ZipPath))
        }
        $parent = Split-Path $zip -Parent
        if (!(Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
        Compress-Archive -Path (Join-Path $output '*') -DestinationPath $zip -Force
        Write-Host "Plugin zip: $zip"
    }
    Write-Host "Plugin: $id"
    Write-Host "Output: $output"
}
finally {
    if (Test-Path -LiteralPath $staging) {
        if (!([IO.Path]::GetFullPath($staging)).StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw '拒绝清理越界临时目录。'
        }
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
}
