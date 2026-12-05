param([string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$coreDir = Join-Path $root 'ext/layerfs/Core'
$avaloniaDir = Join-Path $root 'ext/layerfs/Avalonia'
$coreProject = Join-Path $coreDir 'Fufucode.Extensions.LayerFs.csproj'
$avaloniaProject = Join-Path $avaloniaDir 'Fufucode.Extensions.LayerFs.Avalonia.csproj'
$out = Join-Path $root 'out/ext/workspace.layerfs'
& dotnet build $coreProject -c $Configuration -p:EnableDevTooling=false --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'LayerFS Core build failed.' }
& dotnet build $avaloniaProject -c $Configuration -p:EnableDevTooling=false --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'LayerFS Avalonia adapter build failed.' }
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $out 'Bridge') | Out-Null
$coreBuilt = Join-Path $coreDir "bin/$Configuration/net11.0"
$avaloniaBuilt = Join-Path $avaloniaDir "bin/$Configuration/net11.0"
Copy-Item (Join-Path $coreBuilt 'Fufucode.Extensions.LayerFs.dll') $out -Force
Copy-Item (Join-Path $avaloniaBuilt 'Fufucode.Extensions.LayerFs.Avalonia.dll') $out -Force
Copy-Item (Join-Path $root 'ext/layerfs/manifest.json') $out -Force
Copy-Item (Join-Path $coreBuilt 'Bridge/layerfs-bridge.mjs') (Join-Path $out 'Bridge') -Force
Copy-Item (Join-Path $coreDir 'README.md') $out -Force
Copy-Item (Join-Path $coreDir 'Runtime.Dockerfile') $out -Force
Copy-Item (Join-Path $coreDir 'install-wsl.sh') $out -Force
$zip = Join-Path $root 'out/ext/workspace.layerfs-1.0.0.zip'
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -Force
Write-Host "LayerFS package: $zip"
Get-FileHash -Algorithm SHA256 $zip
