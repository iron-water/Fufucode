<#
Compiles the Fufucode Windows native in-process hostfxr executable (tools/fufucode-dotnet-host/host.c)
for CLI, App, or FUI. Supports both MinGW (gcc + windres) and MSVC BuildTools (cl.exe + rc.exe).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('cli', 'app', 'fui')][string]$Role,
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$AppVersion = '1.4.0',
    [string]$ProductName = 'Fufucode',
    [string]$InternalName = ''
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$hostDir = Join-Path $root 'tools\fufucode-dotnet-host'
$destFull = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destFull) | Out-Null

$targetDll = switch ($Role) {
    'cli' { 'Fufucode.Cli.dll' }
    'app' { 'Fufucode.App.dll' }
    'fui' { 'fui.dll' }
}
if ([string]::IsNullOrWhiteSpace($InternalName)) {
    $InternalName = [IO.Path]::GetFileName($destFull)
}
$isGui = ($Role -eq 'app')
$allowCurrent = ($Role -eq 'fui')

$numericParts = @($AppVersion.Split('-')[0].Split('.')) | ForEach-Object {
    $value = 0
    if ([int]::TryParse($_, [ref]$value)) { $value } else { 0 }
}
$numeric = ($numericParts + @(0, 0, 0, 0))[0..3] -join ','
$numericString = ($numericParts + @(0, 0, 0, 0))[0..3] -join '.'

function Find-MsvcVcvars64 {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if ($installPath) {
            $candidate = Join-Path $installPath.Trim() 'VC\Auxiliary\Build\vcvars64.bat'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }
    foreach ($base in @(
        'C:\Program Files (x86)\Microsoft Visual Studio',
        'C:\Program Files\Microsoft Visual Studio'
    )) {
        if (!(Test-Path -LiteralPath $base -PathType Container)) { continue }
        $found = Get-ChildItem -LiteralPath $base -Recurse -Filter 'vcvars64.bat' -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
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

    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    $windres = Get-Command windres -ErrorAction SilentlyContinue
    if ($gcc -and $windres) {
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
            & $windres.Source @rcArgs
            if ($LASTEXITCODE -ne 0) { throw "windres failed for $Role host." }
            & $gcc.Source @ccArgs
            if ($LASTEXITCODE -ne 0) { throw "gcc failed for $Role host." }
        } finally {
            Pop-Location
        }
    } else {
        $vcvars = Find-MsvcVcvars64
        if (!$vcvars) {
            throw 'Neither MinGW (gcc + windres) nor Visual Studio C++ Build Tools (vcvars64.bat) was found.'
        }
        $resFile = Join-Path $tempDir 'host.res'
        $objFile = Join-Path $tempDir 'host.obj'
        $rcDefines = '/DFUFUCODE_USE_VERSION_OVERRIDES' + $(if ($isGui) { ' /DFUFUCODE_EMBED_APP_RESOURCES' } else { '' })
        $clDefines = "/DUNICODE /D_UNICODE /DFUFUCODE_TARGET_DLL=L\`"$targetDll\`"" +
            $(if ($isGui) { ' /DFUFUCODE_GUI_HOST' } else { '' }) +
            $(if ($allowCurrent) { ' /DFUFUCODE_ALLOW_CURRENT_POINTER' } else { '' })
        $linkSub = if ($isGui) { '/SUBSYSTEM:WINDOWS' } else { '/SUBSYSTEM:CONSOLE' }
        $bat = @"
@echo off
call "$vcvars" >nul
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
} finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Native host ($Role): $destFull (v$numericString)"
