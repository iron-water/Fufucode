<#
Compiles the FuFuCode Windows native in-process hostfxr executable (tools/fufucode-dotnet-host/host.c)
for CLI, App, or FUI. Supports both MinGW (gcc + windres) and MSVC BuildTools (cl.exe + rc.exe),
with content-addressed caching under <MainRepoRoot>/tmp/native-host-cache.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('cli', 'app', 'fui', 'host')][string]$Role,
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$AppVersion = '',
    [string]$ProductName = 'FuFuCode',
    [string]$InternalName = ''
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $PSScriptRoot 'native-build-cache.ps1')

$hostDir = Join-Path $root 'tools\fufucode-dotnet-host'
$destFull = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destFull) | Out-Null

$targetDll = switch ($Role) {
    'cli' { 'FuFuCode.Cli.dll' }
    'app' { 'FuFuCode.App.dll' }
    'fui' { 'fui.dll' }
    'host' { 'FumoHost.dll' }
}
if ([string]::IsNullOrWhiteSpace($InternalName)) {
    $InternalName = [IO.Path]::GetFileName($destFull)
}
$isGui = ($Role -eq 'app')
$allowCurrent = ($Role -in @('app', 'fui', 'host'))

if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    $AppVersion = Resolve-RepoDefaultVersion -RepoRoot $root
}
$ver = ConvertTo-VersionParts -AppVersion $AppVersion
$numeric = $ver.Csv
$numericString = $ver.Text

$toolchain = Resolve-NativeToolchain
if (!$toolchain) {
    throw 'Neither MinGW (gcc + windres) nor Visual Studio C++ Build Tools (vcvars64.bat) was found.'
}

$inputFiles = @(
    (Join-Path $hostDir 'host.c'),
    (Join-Path $hostDir 'host.rc'),
    (Join-Path $PSScriptRoot 'build-native-host.ps1')
)
if ($isGui) {
    $inputFiles += (Join-Path $root 'assets\icon\fufucode.ico')
    $inputFiles += (Join-Path $root 'src\FuFuCode.App\app.manifest')
}
$cacheKey = Get-NativeBinaryCacheKey -TargetKind 'host' -Role $Role -NumericVersion $numericString `
    -ProductName $ProductName -InternalName $InternalName -ToolchainIdentity $toolchain.Identity -InputFiles $inputFiles
$cacheDir = Get-NativeBinaryCacheDirectory -RepoRoot $root
$cacheFile = Join-Path $cacheDir "$cacheKey.exe"

if (Test-Path -LiteralPath $cacheFile -PathType Leaf) {
    Copy-Item -LiteralPath $cacheFile -Destination $destFull -Force
    Write-Host "Native host ($Role): $destFull (v$numericString, cached)"
    return
}

$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-host-' + $Role + '-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
try {
    $header = @(
        "#define VER_FILEVERSION_CSV $numeric"
        "#define VER_FILEVERSION_STR `"$numericString\0`""
        "#define VER_PRODUCTVERSION_CSV $numeric"
        "#define VER_PRODUCTVERSION_STR `"$numericString\0`""
        "#define VER_PRODUCT_NAME `"$ProductName\0`""
        "#define VER_INTERNAL_NAME `"$InternalName\0`""
    )
    Set-Content -LiteralPath (Join-Path $tempDir 'version-overrides.h') -Value $header -Encoding Ascii

    if ($toolchain.Kind -eq 'gcc') {
        $resObj = Join-Path $tempDir 'host_res.o'
        $rcArgs = @('-I', $tempDir, '-DFUFUCODE_USE_VERSION_OVERRIDES')
        if ($isGui) { $rcArgs += '-DFUFUCODE_EMBED_APP_RESOURCES' }
        $rcArgs += @('host.rc', '-o', $resObj)

        $ccArgs = @('-O2', '-s', '-municode', '-DUNICODE', '-D_UNICODE', "-DFUFUCODE_TARGET_DLL=L`"$targetDll`"")
        if ($isGui) { $ccArgs += @('-mwindows', '-DFUFUCODE_GUI_HOST') }
        if ($allowCurrent) { $ccArgs += '-DFUFUCODE_ALLOW_CURRENT_POINTER' }
        $ccArgs += @('host.c', $resObj, '-o', $destFull, '-ladvapi32', '-luser32', '-lshell32')

        Push-Location $hostDir
        try {
            & $toolchain.WindresPath @rcArgs
            if ($LASTEXITCODE -ne 0) { throw "windres failed for $Role host." }
            & $toolchain.GccPath @ccArgs
            if ($LASTEXITCODE -ne 0) { throw "gcc failed for $Role host." }
        } finally {
            Pop-Location
        }
    } else {
        $resFile = Join-Path $tempDir 'host.res'
        $objFile = Join-Path $tempDir 'host.obj'
        $rcDefines = '/DFUFUCODE_USE_VERSION_OVERRIDES' + $(if ($isGui) { ' /DFUFUCODE_EMBED_APP_RESOURCES' } else { '' })
        $clDefines = "/DUNICODE /D_UNICODE /DFUFUCODE_TARGET_DLL=L\`"$targetDll\`"" +
            $(if ($isGui) { ' /DFUFUCODE_GUI_HOST' } else { '' }) +
            $(if ($allowCurrent) { ' /DFUFUCODE_ALLOW_CURRENT_POINTER' } else { '' })
        $linkSub = if ($isGui) { '/SUBSYSTEM:WINDOWS' } else { '/SUBSYSTEM:CONSOLE' }
        $bat = @"
@echo off
call "$($toolchain.VcvarsPath)" >nul
if errorlevel 1 exit /b 1
cd /d "$hostDir" || exit /b 1
rc /nologo /I "$tempDir" $rcDefines /fo "$resFile" host.rc || exit /b 1
cl /nologo /O2 /W3 /WX $clDefines host.c /Fo"$objFile" /Fe"$destFull" /link $linkSub "$resFile" advapi32.lib user32.lib shell32.lib || exit /b 1
"@
        $batPath = Join-Path $tempDir 'build.cmd'
        Set-Content -LiteralPath $batPath -Value $bat -Encoding Ascii
        & cmd.exe /d /c "`"$batPath`""
        if ($LASTEXITCODE -ne 0) { throw "MSVC compile failed for $Role host." }
    }

    if (!(Test-Path -LiteralPath $destFull -PathType Leaf)) {
        throw "Native host binary was not produced: $destFull"
    }
    Save-NativeBinaryCache -BinaryPath $destFull -CacheFile $cacheFile
} finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Native host ($Role): $destFull (v$numericString)"
