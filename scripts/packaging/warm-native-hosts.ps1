<#
Pre-warms the content-addressed native host & launcher cache in a single MSVC vcvars64.bat
session (or gcc), eliminating 4x ~15s cold vcvars64 startups during full deployment.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppVersion,
    [ValidateSet('cli', 'fui', 'host', 'app', 'launcher')][string[]]$Roles = @('cli', 'fui', 'host', 'app', 'launcher'),
    [string]$RepoRoot = ''
)
$ErrorActionPreference = 'Stop'

$root = if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
} else {
    [IO.Path]::GetFullPath($RepoRoot)
}
. (Join-Path $PSScriptRoot 'native-build-cache.ps1')

$toolchain = Resolve-NativeToolchain
if (!$toolchain) {
    throw 'Neither MinGW (gcc + windres) nor Visual Studio C++ Build Tools (vcvars64.bat) was found.'
}

$ver = ConvertTo-VersionParts -AppVersion $AppVersion
$numeric = $ver.Csv
$numericString = $ver.Text
$cacheDir = Get-NativeBinaryCacheDirectory -RepoRoot $root
$hostDir = Join-Path $root 'tools\fufucode-dotnet-host'
$launcherDir = Join-Path $root 'tools\fufucode-launcher'

$targets = foreach ($role in ($Roles | Select-Object -Unique)) {
    switch ($role) {
        'cli' {
            [pscustomobject]@{
                Kind = 'host'; Role = 'cli'; ProductName = 'Fufucode CLI'; InternalName = 'Fufucode.Cli.exe'
                TargetDll = 'Fufucode.Cli.dll'; IsGui = $false; AllowCurrent = $false
                SourceDir = $hostDir
                InputFiles = @((Join-Path $hostDir 'host.c'), (Join-Path $hostDir 'host.rc'))
            }
        }
        'fui' {
            [pscustomobject]@{
                Kind = 'host'; Role = 'fui'; ProductName = 'FUI'; InternalName = 'fui.exe'
                TargetDll = 'fui.dll'; IsGui = $false; AllowCurrent = $true
                SourceDir = $hostDir
                InputFiles = @((Join-Path $hostDir 'host.c'), (Join-Path $hostDir 'host.rc'))
            }
        }
        'host' {
            [pscustomobject]@{
                Kind = 'host'; Role = 'host'; ProductName = 'FumoHost'; InternalName = 'FumoHost.exe'
                TargetDll = 'FumoHost.dll'; IsGui = $false; AllowCurrent = $true
                SourceDir = $hostDir
                InputFiles = @((Join-Path $hostDir 'host.c'), (Join-Path $hostDir 'host.rc'))
            }
        }
        'app' {
            [pscustomobject]@{
                Kind = 'host'; Role = 'app'; ProductName = 'Fufucode'; InternalName = 'Fufucode.App.exe'
                TargetDll = 'Fufucode.App.dll'; IsGui = $true; AllowCurrent = $false
                SourceDir = $hostDir
                InputFiles = @(
                    (Join-Path $hostDir 'host.c'),
                    (Join-Path $hostDir 'host.rc'),
                    (Join-Path $root 'assets\icon\fufucode.ico'),
                    (Join-Path $root 'src\Fufucode.App\app.manifest')
                )
            }
        }
        'launcher' {
            [pscustomobject]@{
                Kind = 'launcher'; Role = 'launcher'; ProductName = 'Fufucode'; InternalName = 'Fufucode.exe'
                TargetDll = $null; IsGui = $true; AllowCurrent = $false
                SourceDir = $launcherDir
                InputFiles = @(
                    (Join-Path $launcherDir 'fufucode.c'),
                    (Join-Path $launcherDir 'fufucode.rc'),
                    (Join-Path $root 'assets\icon\fufucode.ico')
                )
            }
        }
    }
}

$misses = [Collections.Generic.List[object]]::new()
$hits = 0
foreach ($t in $targets) {
    $key = Get-NativeBinaryCacheKey -TargetKind $t.Kind -Role $t.Role -NumericVersion $numericString `
        -ProductName $t.ProductName -InternalName $t.InternalName -ToolchainIdentity $toolchain.Identity -InputFiles $t.InputFiles
    $cacheFile = Join-Path $cacheDir "$key.exe"
    if (Test-Path -LiteralPath $cacheFile -PathType Leaf) {
        $hits++
    } else {
        $misses.Add([pscustomobject]@{ Spec = $t; CacheFile = $cacheFile })
    }
}

if ($misses.Count -eq 0) {
    Write-Host "Native binary cache: $hits/$($targets.Count) hit (v$numericString)"
    return
}

Write-Host "Native binary cache: $hits hit, compiling $($misses.Count) target(s) in single session (v$numericString)..."
if ($toolchain.Kind -eq 'gcc') {
    foreach ($miss in $misses) {
        $t = $miss.Spec
        $tmpExe = Join-Path ([IO.Path]::GetTempPath()) ("fufucode-warm-$($t.Role)-" + [Guid]::NewGuid().ToString('N') + '.exe')
        try {
            if ($t.Kind -eq 'launcher') {
                & (Join-Path $PSScriptRoot 'build-launcher.ps1') -Destination $tmpExe -AppVersion $AppVersion -ProductName $t.ProductName -InternalName $t.InternalName
            } else {
                & (Join-Path $PSScriptRoot 'build-native-host.ps1') -Role $t.Role -Destination $tmpExe -AppVersion $AppVersion -ProductName $t.ProductName -InternalName $t.InternalName
            }
            if ($LASTEXITCODE -ne 0) { throw "Warm compile failed for $($t.Role)" }
        } finally {
            if (Test-Path -LiteralPath $tmpExe) { Remove-Item -LiteralPath $tmpExe -Force -ErrorAction SilentlyContinue }
        }
    }
    return
}

$batchRoot = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-native-batch-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $batchRoot | Out-Null
try {
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add('@echo off')
    $lines.Add("call `"$($toolchain.VcvarsPath)`" >nul")
    $lines.Add('if errorlevel 1 exit /b 1')

    $produced = [Collections.Generic.List[object]]::new()
    foreach ($miss in $misses) {
        $t = $miss.Spec
        $sub = Join-Path $batchRoot $t.Role
        New-Item -ItemType Directory -Force -Path $sub | Out-Null
        $header = @(
            "#define VER_FILEVERSION_CSV $numeric"
            "#define VER_FILEVERSION_STR `"$numericString\0`""
            "#define VER_PRODUCTVERSION_CSV $numeric"
            "#define VER_PRODUCTVERSION_STR `"$numericString\0`""
            "#define VER_PRODUCT_NAME `"$($t.ProductName)\0`""
            "#define VER_INTERNAL_NAME `"$($t.InternalName)\0`""
        )
        Set-Content -LiteralPath (Join-Path $sub 'version-overrides.h') -Value $header -Encoding Ascii

        $outExe = Join-Path $sub "$($t.Role).exe"
        $lines.Add("cd /d `"$($t.SourceDir)`" || exit /b 1")
        if ($t.Kind -eq 'launcher') {
            $resFile = Join-Path $sub 'fufucode.res'
            $objFile = Join-Path $sub 'fufucode.obj'
            $lines.Add("rc /nologo /I `"$sub`" /DFUFUCODE_USE_VERSION_OVERRIDES /fo `"$resFile`" fufucode.rc || exit /b 1")
            $lines.Add("cl /nologo /O2 /W3 fufucode.c /Fo`"$objFile`" /Fe`"$outExe`" /link /SUBSYSTEM:WINDOWS `"$resFile`" user32.lib || exit /b 1")
        } else {
            $resFile = Join-Path $sub 'host.res'
            $objFile = Join-Path $sub 'host.obj'
            $rcDefines = '/DFUFUCODE_USE_VERSION_OVERRIDES' + $(if ($t.IsGui) { ' /DFUFUCODE_EMBED_APP_RESOURCES' } else { '' })
            $clDefines = "/DUNICODE /D_UNICODE /DFUFUCODE_TARGET_DLL=L\`"$($t.TargetDll)\`"" +
                $(if ($t.IsGui) { ' /DFUFUCODE_GUI_HOST' } else { '' }) +
                $(if ($t.AllowCurrent) { ' /DFUFUCODE_ALLOW_CURRENT_POINTER' } else { '' })
            $linkSub = if ($t.IsGui) { '/SUBSYSTEM:WINDOWS' } else { '/SUBSYSTEM:CONSOLE' }
            $lines.Add("rc /nologo /I `"$sub`" $rcDefines /fo `"$resFile`" host.rc || exit /b 1")
            $lines.Add("cl /nologo /O2 /W3 /WX $clDefines host.c /Fo`"$objFile`" /Fe`"$outExe`" /link $linkSub `"$resFile`" advapi32.lib user32.lib shell32.lib || exit /b 1")
        }
        $produced.Add([pscustomobject]@{ OutExe = $outExe; CacheFile = $miss.CacheFile; Role = $t.Role })
    }

    $batPath = Join-Path $batchRoot 'build-all.cmd'
    Set-Content -LiteralPath $batPath -Value ($lines -join "`r`n") -Encoding Ascii
    & cmd.exe /d /c "`"$batPath`""
    if ($LASTEXITCODE -ne 0) { throw 'MSVC batch native host compile failed.' }

    foreach ($item in $produced) {
        if (!(Test-Path -LiteralPath $item.OutExe -PathType Leaf)) {
            throw "Native batch build missing output for $($item.Role): $($item.OutExe)"
        }
        Save-NativeBinaryCache -BinaryPath $item.OutExe -CacheFile $item.CacheFile
    }
} finally {
    Remove-Item -LiteralPath $batchRoot -Recurse -Force -ErrorAction SilentlyContinue
}
