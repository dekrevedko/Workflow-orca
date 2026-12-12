[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$output = [IO.Path]::GetFullPath($OutputDirectory, $repo)
if (Test-Path -LiteralPath $output) { throw "Choose a fresh output directory for DAG evidence." }

# Keep the shared runner byte-identical for suites that authenticate its capture logic.
$inputs = @(
    'src/OrcaCore.Runtime.Protocol/Durable/Dag'
    'src/OrcaCore.Durable.Hosting/Dag'
    'src/OrcaCore.Dag.Hosting'
    'verification/lean'
    '.github/workflows/lean-dag.yml'
    'openspec/changes/verify-dag-execution-contract'
    'openspec/changes/verify-dag-production-histories'
)
$files = git -C $repo ls-files --cached --others --exclude-standard -- @inputs
if ($LASTEXITCODE -or !$files) { throw 'Cannot enumerate DAG inputs.' }
$hashes = foreach ($file in $files) {
    [ordered]@{ path = $file; sha256 = (Get-FileHash -LiteralPath (Join-Path $repo $file) -Algorithm SHA256).Hash }
}
New-Item -ItemType Directory -Path $output | Out-Null
$hashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'dag-inputs.json')
& (Join-Path $repo 'scripts/verification/Invoke-TlaModelCheck.ps1') -ModelDirectory $PSScriptRoot -ModuleName DagExecution -OutputDirectory $output -CheckLivenessAtEnd
if ($LASTEXITCODE) { exit $LASTEXITCODE }
