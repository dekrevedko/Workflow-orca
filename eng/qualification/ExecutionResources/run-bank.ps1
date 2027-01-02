[CmdletBinding()]
param([Parameter(Mandatory)][string] $Consumer)

$ErrorActionPreference = 'Stop'
$assembly = (Resolve-Path -LiteralPath (Join-Path $Consumer 'bin/Release/net10.0/Bank.dll')).Path
dotnet $assembly
if ($LASTEXITCODE) { throw 'Three-host posting control failed.' }
dotnet $assembly --replace
if ($LASTEXITCODE) { throw 'Posting recovery after worker loss failed.' }
