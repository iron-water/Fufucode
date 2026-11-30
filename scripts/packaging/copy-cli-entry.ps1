param([Parameter(Mandatory)][string]$From, [Parameter(Mandatory)][string]$To, [switch]$Symbols)
# Only CLI-private files; never overwrite the desktop's shared runtime or assemblies.
# The apphost is Fufucode.Cli.exe for win-* and Fufucode.Cli elsewhere.
$apphost = if (Test-Path -LiteralPath (Join-Path $From 'Fufucode.Cli.exe')) { 'Fufucode.Cli.exe' } else { 'Fufucode.Cli' }
$names = @($apphost,'Fufucode.Cli.dll','Fufucode.Cli.deps.json','Fufucode.Cli.runtimeconfig.json','Fufucode.Automation.Legacy.dll')
if ($Symbols) { $names += @('Fufucode.Cli.pdb','Fufucode.Automation.Legacy.pdb') | Where-Object { Test-Path -LiteralPath (Join-Path $From $_) } }
foreach ($name in $names) { Copy-Item -LiteralPath (Join-Path $From $name) -Destination (Join-Path $To $name) -Force -ErrorAction Stop }
