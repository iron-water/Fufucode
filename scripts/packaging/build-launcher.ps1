# 编译 GUI 启动器（tools/fufucode-launcher），把版本号与产品名写进资源。
# 同时支持 MinGW（gcc + windres）与 Visual Studio C++ Build Tools（cl.exe + rc.exe），
# 并通过 <MainRepoRoot>/tmp/native-host-cache 按内容寻址缓存产物。
param(
    [Parameter(Mandatory = $true)][string]$Destination,
    [Parameter(Mandatory = $true)][string]$AppVersion,
    # 写入 FileDescription / ProductName 的产品名（正式 FuFuCode，测试 FuFuCode Test）。
    [string]$ProductName = 'FuFuCode',
    # OriginalFilename / InternalName。
    [string]$InternalName = 'FuFuCode.exe'
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $PSScriptRoot 'native-build-cache.ps1')

$launcherDir = Join-Path $root 'tools\fufucode-launcher'
$destFull = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destFull) | Out-Null

$ver = ConvertTo-VersionParts -AppVersion $AppVersion
$numeric = $ver.Csv
$numericString = $ver.Text

$toolchain = Resolve-NativeToolchain
if (!$toolchain) {
    throw 'Neither MinGW (gcc + windres) nor Visual Studio C++ Build Tools (vcvars64.bat) is available.'
}

$inputFiles = @(
    (Join-Path $launcherDir 'fufucode.c'),
    (Join-Path $launcherDir 'fufucode.rc'),
    (Join-Path $root 'assets\icon\fufucode.ico')
)
$cacheKey = Get-NativeBinaryCacheKey -TargetKind 'launcher' -Role 'launcher' -NumericVersion $numericString `
    -ProductName $ProductName -InternalName $InternalName -ToolchainIdentity $toolchain.Identity -InputFiles $inputFiles
$cacheDir = Get-NativeBinaryCacheDirectory -RepoRoot $root
$cacheFile = Join-Path $cacheDir "$cacheKey.exe"

if (Test-Path -LiteralPath $cacheFile -PathType Leaf) {
    Copy-Item -LiteralPath $cacheFile -Destination $destFull -Force
    Write-Host "Launcher: $destFull (v$numericString, $ProductName, cached)"
    return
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

    if ($toolchain.Kind -eq 'gcc') {
        $objectPath = Join-Path $overrideDir 'launcher_res.o'
        Push-Location $launcherDir
        try {
            & $toolchain.WindresPath -I $overrideDir -DFUFUCODE_USE_VERSION_OVERRIDES 'fufucode.rc' -o $objectPath
            if ($LASTEXITCODE -ne 0) { throw 'windres failed for the FuFuCode launcher.' }
            & $toolchain.GccPath -O2 -s -mwindows 'fufucode.c' $objectPath -o $destFull
            if ($LASTEXITCODE -ne 0) { throw 'gcc failed for the FuFuCode launcher.' }
        } finally {
            Pop-Location
        }
    } else {
        $resFile = Join-Path $overrideDir 'fufucode.res'
        $objFile = Join-Path $overrideDir 'fufucode.obj'
        $bat = @"
@echo off
call "$($toolchain.VcvarsPath)" >nul
if errorlevel 1 exit /b 1
cd /d "$launcherDir" || exit /b 1
rc /nologo /I "$overrideDir" /DFUFUCODE_USE_VERSION_OVERRIDES /fo "$resFile" fufucode.rc || exit /b 1
cl /nologo /O2 /W3 fufucode.c /Fo"$objFile" /Fe"$destFull" /link /SUBSYSTEM:WINDOWS "$resFile" user32.lib || exit /b 1
"@
        $batPath = Join-Path $overrideDir 'build.cmd'
        Set-Content -LiteralPath $batPath -Value $bat -Encoding Ascii
        & cmd.exe /d /c "`"$batPath`""
        if ($LASTEXITCODE -ne 0) { throw 'MSVC build failed for the FuFuCode launcher.' }
    }

    if (-not (Test-Path -LiteralPath $destFull)) { throw 'FuFuCode launcher was not produced.' }
    Save-NativeBinaryCache -BinaryPath $destFull -CacheFile $cacheFile
} finally {
    Remove-Item -LiteralPath $overrideDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Launcher: $destFull (v$numericString, $ProductName)"
