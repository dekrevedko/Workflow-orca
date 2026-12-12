[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$run = Join-Path $ScratchRoot ("coyote-" + [guid]::NewGuid().ToString('N'))
$tools = Join-Path $run 'tools'
$copy = Join-Path $run 'probe'
$assembly = 'OrcaCore.Engine.Ephemeral.Tests.dll'
$oldRollForward = $env:DOTNET_ROLL_FORWARD
$oldOptOut = $env:COYOTE_CLI_TELEMETRY_OPTOUT
Push-Location $root
try {
    $env:COYOTE_CLI_TELEMETRY_OPTOUT = '1'
    New-Item -ItemType Directory -Path $run | Out-Null
    Write-Host "Probe output $run"
    dotnet build verification/engines/CoyoteProbe -c Release
    dotnet tool install Microsoft.Coyote.CLI --version 1.7.11 --tool-path $tools
    Copy-Item -LiteralPath 'verification/engines/CoyoteProbe/bin/Release/net10.0' -Destination $copy -Recurse
    Set-Location -LiteralPath $copy
    # The CLI targets .NET 8. Use the selected .NET 10 host for rewriting.
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $cli = Join-Path $tools 'coyote'
    & $cli rewrite $assembly
    dotnet $assembly control
    & $cli rewrite OrcaCore.Engine.Ephemeral.dll
    dotnet $assembly lane
    dotnet $assembly arbitration
}
finally {
    $env:DOTNET_ROLL_FORWARD = $oldRollForward
    $env:COYOTE_CLI_TELEMETRY_OPTOUT = $oldOptOut
    Pop-Location
}
