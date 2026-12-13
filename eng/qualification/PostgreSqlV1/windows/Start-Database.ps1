# Run in a dedicated pwsh process. The postmaster and its children inherit
# this job's limits. Windows retains them after the launcher exits.
param([Parameter(Mandatory)][string] $Bin, [Parameter(Mandatory)][string] $Data, [int] $Port)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or [Environment]::ProcessorCount -lt 4 -or ![Environment]::Is64BitProcess) { throw 'Expected a Windows x64 host with four CPUs.' }
Add-Type -Path "$PSScriptRoot/DatabaseLimits.cs"
[DatabaseLimits]::Apply()
& "$Bin/pg_ctl.exe" -D $Data -l "$Data/postgresql.log" -o "-h 127.0.0.1 -p $Port -c shared_buffers=128MB -c max_connections=100" -w start
if ($LASTEXITCODE) { throw 'PostgreSQL failed to start.' }
[DatabaseLimits]::Check([int](Get-Content "$Data/postmaster.pid" -First 1))
