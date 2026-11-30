# 编译 GUI 启动器（tools/fufucode-launcher），把版本号与产品名写进资源。
# 同时支持 MinGW（gcc + windres）与 Visual Studio C++ Build Tools（cl.exe + rc.exe）。
param(
    [Parameter(Mandatory = $true)][string]$Destination,
    [Parameter(Mandatory = $true)][string]$AppVersion,
    # 写入 FileDescription / ProductName 的产品名（正式 Fufucode，测试 Fufucode Test）。
    [string]$ProductName = 'Fufucode',
    # OriginalFilename / InternalName。
    [string]$InternalName = 'Fufucode.exe'
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$launcherDir = Join-Path $root 'tools\fufucode-launcher'
$destFull = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destFull) | Out-Null

# 数字段：0.1.0-test.3 → 0,1,0,0。非数字段回落为 0。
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

$overrideDir = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-launcher-res-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $overrideDir | Out-Null
try {
    # \0 必须写成文件里的字面反斜杠 + 0（RC 字符串以 NUL 结尾），不能被 PowerShell 转成 NUL 字符。
    $header = @(
        "#define VER_FILEVERSION_CSV $numeric"
        "#define VER_FILEVERSION_STR `"$numericString\0`""
        "#define VER_PRODUCTVERSION_CSV $numeric"
        "#define VER_PRODUCTVERSION_STR `"$numericString\0`""
        "#define VER_PRODUCT_NAME `"$ProductName\0`""
        "#define VER_INTERNAL_NAME `"$InternalName\0`""
    )
    Set-Content -LiteralPath (Join-Path $overrideDir 'version-overrides.h') -Value $header -Encoding Ascii

    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    $windres = Get-Command windres -ErrorAction SilentlyContinue
    if ($gcc -and $windres) {
        $objectPath = Join-Path $overrideDir 'launcher_res.o'
        Push-Location $launcherDir
        try {
            & $windres.Source -I $overrideDir -DFUFUCODE_USE_VERSION_OVERRIDES 'fufucode.rc' -o $objectPath
            if ($LASTEXITCODE -ne 0) { throw 'windres failed for the Fufucode launcher.' }
            & $gcc.Source -O2 -s -mwindows 'fufucode.c' $objectPath -o $destFull
            if ($LASTEXITCODE -ne 0) { throw 'gcc failed for the Fufucode launcher.' }
        } finally {
            Pop-Location
        }
    } else {
        $vcvars = Find-MsvcVcvars64
        if (!$vcvars) {
            throw 'Neither MinGW (gcc + windres) nor Visual Studio C++ Build Tools (vcvars64.bat) is available.'
        }
        $resFile = Join-Path $overrideDir 'fufucode.res'
        $objFile = Join-Path $overrideDir 'fufucode.obj'
        $bat = @"
@echo off
call "$vcvars" >nul
if errorlevel 1 exit /b 1
cd /d "$launcherDir" || exit /b 1
rc /nologo /I "$overrideDir" /DFUFUCODE_USE_VERSION_OVERRIDES /fo "$resFile" fufucode.rc || exit /b 1
cl /nologo /O2 /W3 fufucode.c /Fo"$objFile" /Fe"$destFull" /link /SUBSYSTEM:WINDOWS "$resFile" user32.lib || exit /b 1
"@
        $batPath = Join-Path $overrideDir 'build.cmd'
        Set-Content -LiteralPath $batPath -Value $bat -Encoding Ascii
        & cmd.exe /d /c "`"$batPath`""
        if ($LASTEXITCODE -ne 0) { throw 'MSVC build failed for the Fufucode launcher.' }
    }

    if (-not (Test-Path -LiteralPath $destFull)) { throw 'Fufucode launcher was not produced.' }
} finally {
    Remove-Item -LiteralPath $overrideDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Launcher: $destFull (v$numericString, $ProductName)"
