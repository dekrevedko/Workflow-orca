[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot
)
$ErrorActionPreference = 'Stop'

function Invoke-ProbeCommand {
    param([string]$Executable, [string[]]$ArgumentList)

    # PowerShell 7.3 treats automatic native exit handling as experimental.
    # Forward both native streams as text and check every exit code explicitly.
    $PSNativeCommandUseErrorActionPreference = $false
    & $Executable @ArgumentList 2>&1 | ForEach-Object { $_.ToString() }
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "$Executable $($ArgumentList -join ' ') exited with code $code."
    }
}

$root = (Resolve-Path "$PSScriptRoot/../..").Path
$scratch = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot)
$run = Join-Path $scratch ("coyote-" + [guid]::NewGuid().ToString('N'))
$tools = Join-Path $run 'tools'
$copy = Join-Path $run 'probe'
$assembly = 'OrcaCore.Engine.Ephemeral.Tests.dll'
$oldRollForward = $env:DOTNET_ROLL_FORWARD
$oldOptOut = $env:COYOTE_CLI_TELEMETRY_OPTOUT
Push-Location $root
try {
    $env:COYOTE_CLI_TELEMETRY_OPTOUT = '1'
    New-Item -ItemType Directory -Path $run -Force | Out-Null
    Write-Output "Probe output $run"
    Invoke-ProbeCommand dotnet @('build', 'verification/engines/CoyoteProbe', '-c', 'Release')
    Invoke-ProbeCommand dotnet @('build', 'verification/engines/DurableProbe', '-c', 'Release')
    Invoke-ProbeCommand dotnet @('tool', 'install', 'Microsoft.Coyote.CLI', '--version', '1.7.11', '--tool-path', $tools)
    Copy-Item -LiteralPath 'verification/engines/CoyoteProbe/bin/Release/net10.0' -Destination $copy -Recurse
    $durable = Join-Path $run 'durable'
    Copy-Item -LiteralPath 'verification/engines/DurableProbe/bin/Release/net10.0' -Destination $durable -Recurse
    foreach ($project in 'StartProperties','ConfirmationProperties','PolicyProperties') {
        Invoke-ProbeCommand dotnet @('build', "verification/engines/$project", '-c', 'Release')
        Copy-Item -LiteralPath "verification/engines/$project/bin/Release/net10.0" -Destination (Join-Path $run $project) -Recurse
    }
    Set-Location -LiteralPath $copy
    Invoke-ProbeCommand dotnet @($assembly, 'native-shutdown')
    # The CLI targets .NET 8. Use the selected .NET 10 host for rewriting.
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $cli = Join-Path $tools 'coyote'
    Invoke-ProbeCommand $cli @('rewrite', $assembly)
    Invoke-ProbeCommand dotnet @($assembly, 'control')
    foreach ($project in 'StartProperties','ConfirmationProperties','PolicyProperties') {
        Set-Location -LiteralPath (Join-Path $run $project)
        foreach ($file in 'OrcaCore.Engine.Durable.Tests.dll','OrcaCore.Providers.InMemory.dll','OrcaCore.Engine.Durable.dll','OrcaCore.Core.dll') {
            Invoke-ProbeCommand $cli @('rewrite', $file)
        }
        Invoke-ProbeCommand dotnet @('OrcaCore.Engine.Durable.Tests.dll','--schedule')
    }
    Set-Location -LiteralPath $durable
    Invoke-ProbeCommand $cli @('rewrite', 'DurableProbe.dll')
    Invoke-ProbeCommand $cli @('rewrite', 'OrcaCore.Providers.InMemory.dll')
    Invoke-ProbeCommand dotnet @('DurableProbe.dll')
    Set-Location -LiteralPath $copy
    Invoke-ProbeCommand $cli @('rewrite', 'OrcaCore.Engine.Ephemeral.dll')
    foreach ($mode in 'lane', 'arbitration', 'shutdown', 'cancellation', 'capacity') {
        Invoke-ProbeCommand dotnet @($assembly, $mode)
    }
}
finally {
    $env:DOTNET_ROLL_FORWARD = $oldRollForward
    $env:COYOTE_CLI_TELEMETRY_OPTOUT = $oldOptOut
    Pop-Location
}
