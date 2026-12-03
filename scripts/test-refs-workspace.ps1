param([Parameter(Mandatory)][string]$DevDrive,[switch]$Benchmark,[switch]$Quick)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifacts=Join-Path $repo ('tmp/artifacts-refs-'+[Guid]::NewGuid().ToString('N').Substring(0,10))
dotnet build (Join-Path $repo 'tests/Fufucode.GraphDevelopmentHost.Git.Tests') --artifacts-path $artifacts --nologo -v:q
if($LASTEXITCODE){exit $LASTEXITCODE}
$entry=Join-Path $artifacts 'bin/Fufucode.GraphDevelopmentHost.Git.Tests/debug/Fufucode.GraphDevelopmentHost.Git.Tests.dll'
$arguments=@('--workspace','--dev-drive',(Resolve-Path -LiteralPath $DevDrive).Path)
if($Benchmark){$arguments+='--refs-bench'};if($Quick){$arguments+='--quick'}
dotnet $entry @arguments
exit $LASTEXITCODE
