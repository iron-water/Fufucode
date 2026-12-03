[CmdletBinding(DefaultParameterSetName='Scenarios')]
param(
    [Parameter(Mandatory)][string]$DevDrive,
    [Parameter(ParameterSetName='Scenarios')][switch]$Benchmark,
    [Parameter(ParameterSetName='Scenarios')][switch]$Quick,
    [Parameter(ParameterSetName='Scenarios')][switch]$Quota,
    [Parameter(Mandatory,ParameterSetName='HotPaths')][switch]$HotPaths,
    [Parameter(ParameterSetName='HotPaths')][ValidateRange(1,300000)][int]$Files=10000,
    [Parameter(ParameterSetName='HotPaths')][ValidateRange(1,20)][int]$Samples=7,
    [Parameter(ParameterSetName='HotPaths')][ValidateSet('deep','wide')][string]$Shape='deep'
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifacts=Join-Path $repo ('tmp/artifacts-refs-'+[Guid]::NewGuid().ToString('N').Substring(0,10))
$config=if ($HotPaths) {'Release'} else {'Debug'}
dotnet build (Join-Path $repo 'tests/Fufucode.GraphDevelopmentHost.Git.Tests') -c $config --artifacts-path $artifacts --nologo -v:q
if($LASTEXITCODE){exit $LASTEXITCODE}
$entry=Join-Path $artifacts ("bin/Fufucode.GraphDevelopmentHost.Git.Tests/"+$config.ToLowerInvariant()+"/Fufucode.GraphDevelopmentHost.Git.Tests.dll")
$volume=(Resolve-Path -LiteralPath $DevDrive).Path
if($HotPaths){dotnet $entry --workspace-hotpaths $volume $Files $Samples $Shape;exit $LASTEXITCODE}
$arguments=@('--workspace','--dev-drive',$volume)
if($Benchmark){$arguments+='--refs-bench'};if($Quick){$arguments+='--quick'}
dotnet $entry @arguments
if(!$LASTEXITCODE -and $Quota){dotnet $entry --clone-quota (Resolve-Path -LiteralPath $DevDrive).Path}
exit $LASTEXITCODE
