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
$copySubdirs = @()
$catalogPath = Join-Path $PSScriptRoot 'plugins-catalog.psd1'
if (Test-Path -LiteralPath $catalogPath -PathType Leaf) {
    $catalog = Import-PowerShellDataFile -LiteralPath $catalogPath
    $catalogEntry = @($catalog.Plugins | Where-Object { $_.Id -eq $id }) | Select-Object -First 1
    if ($null -ne $catalogEntry -and $catalogEntry.ContainsKey('CopySubdirs')) {
        $copySubdirs = @($catalogEntry.CopySubdirs | Where-Object { ![string]::IsNullOrWhiteSpace([string]$_) })
    }
}

function Get-ManifestAssemblies {
    param([Parameter(Mandatory = $true)]$Manifest)
    $list = [Collections.Generic.List[string]]::new()
    $entry = [string]$Manifest.entryAssembly
    if (![string]::IsNullOrWhiteSpace($entry)) { [void]$list.Add($entry.Trim()) }
    $adaptersProp = $Manifest.PSObject.Properties['adapters']
    if ($null -ne $adaptersProp -and $null -ne $adaptersProp.Value) {
        foreach ($prop in $adaptersProp.Value.PSObject.Properties) {
            $dll = [string]$prop.Value
            if (![string]::IsNullOrWhiteSpace($dll) -and !$list.Contains($dll.Trim())) {
                [void]$list.Add($dll.Trim())
            }
        }
    }
    return $list.ToArray()
}

$expectedAssemblies = @(Get-ManifestAssemblies -Manifest $manifest)
if ($expectedAssemblies.Count -eq 0) {
    throw "manifest 缺少 entryAssembly 或 adapters：$manifestPath"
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
    $hostPatterns = @(
        'Fufucode.Core.*', 'Fufucode.Fumo.*', 'FuFuReFS.*', 'Fufucode.App.*', 'Fufucode.App.Abstractions.*',
        'Fufucode.App.ExtensionUi.*', 'Fufucode.Cli.*', 'Avalonia.*', 'CommunityToolkit.Mvvm.*',
        'Microsoft.*', 'SQLitePCLRaw.*'
    )
    $channel = if ([string]::IsNullOrWhiteSpace($env:FUFUCODE_BUILD_CHANNEL)) { 'local' } else { $env:FUFUCODE_BUILD_CHANNEL }
    foreach ($pubProj in $projectsToPublish) {
        $subStage = Join-Path $staging ('.part-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force -Path $subStage | Out-Null
        $args = @('publish', $pubProj, '-c', $Configuration, '-o', $subStage, '--nologo', '-v', 'q', '-p:ErrorOnDuplicatePublishOutputFiles=false')
        if ($NoRestore) { $args += '--no-restore' }
        if (![string]::IsNullOrWhiteSpace($ArtifactsPath)) { $args += @('--artifacts-path', $ArtifactsPath) }
        if ($channel -eq 'local') {
            $args += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
        }
        & dotnet @args
        if ($LASTEXITCODE -ne 0) { throw "插件 publish 失败：$id ($pubProj)" }

        foreach ($pattern in $hostPatterns) {
            Get-ChildItem -LiteralPath $subStage -Filter $pattern -File -ErrorAction SilentlyContinue |
                ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
        }
        Get-ChildItem -LiteralPath $subStage -Filter '*.pdb' -File -ErrorAction SilentlyContinue |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
        $runtimes = Join-Path $subStage 'runtimes'
        if (Test-Path -LiteralPath $runtimes) { Remove-Item -LiteralPath $runtimes -Recurse -Force }
        Copy-Item -Path (Join-Path $subStage '*') -Destination $staging -Recurse -Force
        Remove-Item -LiteralPath $subStage -Recurse -Force
    }

    $manifestCopy = $manifest.PSObject.Copy()
    if (![string]::IsNullOrWhiteSpace($Version)) { $manifestCopy.version = $Version }
    $manifestCopy | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $staging 'manifest.json') -Encoding utf8

    foreach ($subdir in $copySubdirs) {
        $subdirName = [string]$subdir
        $subdirSrc = Join-Path $pluginRootDir $subdirName
        if (!(Test-Path -LiteralPath $subdirSrc -PathType Container)) {
            throw "插件发布附加目录不存在：$subdirSrc"
        }
        $subdirDest = Join-Path $staging $subdirName
        if (Test-Path -LiteralPath $subdirDest) {
            Remove-Item -LiteralPath $subdirDest -Recurse -Force
        }
        Copy-Item -LiteralPath $subdirSrc -Destination $subdirDest -Recurse -Force
        if (!(Test-Path -LiteralPath $subdirDest -PathType Container)) {
            throw "插件发布结果缺少附加目录：$subdirName"
        }
    }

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
    foreach ($subdir in $copySubdirs) {
        $subdirName = [string]$subdir
        if (!(Test-Path -LiteralPath (Join-Path $output $subdirName) -PathType Container)) {
            throw "插件安装目录不完整：$output（缺少 $subdirName）"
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
