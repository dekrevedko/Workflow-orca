[CmdletBinding()]
param([Parameter(Mandatory)][string]$Case, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = '.codex-run/ephemeral-protocols/' + $Case + '/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') }
$output = New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$record = [ordered]@{ case=$Case; status='incomplete'; sourceRevision=$null; profileCount=0; registrySha256=$null; error=$null }
try {
    $revision = Assert-EphemeralRepositoryClean $repo
    $record.sourceRevision = $revision
    $registryPath = Join-Path $repo 'verification/tla/ephemeral-coverage/qualification-suites.json'
    $registry = Get-EphemeralSuiteRegistry $registryPath
    $record.registrySha256 = Get-LfSha256 $registryPath
    Copy-Item -LiteralPath $registryPath -Destination (Join-Path $output 'qualification-suites.json')
    $caseMatches = @($registry.suites | Where-Object id -CEQ $Case)
    if ($caseMatches.Count -ne 1) { throw [IO.InvalidDataException]::new("Unknown reviewed suite '$Case'.") }
    $suite = $caseMatches[0]
    $model = Join-Path $repo $suite.modelDirectory
    $profiles = @(Get-EphemeralReviewedProfiles $suite (Join-Path $model 'profiles.json'))
    Copy-Item -LiteralPath (Join-Path $model 'profiles.json') -Destination (Join-Path $output 'profiles.json')
    $record.profileCount = $profiles.Count
    & (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -ModelDirectory $model -ModuleName $suite.module -OutputDirectory $output -TimeoutSeconds $suite.timeoutSeconds -HeapMb $suite.heapMb -CheckLivenessAtEnd:($Case -cin @('StartIdempotency','StartKeyRetirement'))
    $runnerExit = $LASTEXITCODE
    $results = [IO.File]::ReadAllText((Join-Path $output 'results.json')) | ConvertFrom-Json
    Assert-EphemeralModelEvidence $profiles $results $runnerExit $revision
    foreach ($entry in $profiles) {
        $row = @($results.results | Where-Object profile -CEQ $entry.name)[0]
        if ($row.configSha256 -ine (Get-FileHash -LiteralPath (Join-Path $model $entry.config)).Hash) {
            throw [IO.InvalidDataException]::new("Config changed during qualification: '$($entry.name)'.")
        }
    }
    if ((Assert-EphemeralRepositoryClean $repo) -cne $revision) { throw 'Source revision changed during qualification.' }
    $record.status = 'passed'
    Write-Host "$Case qualified all $($profiles.Count) reviewed profiles."
} catch {
    $record.error = $_.Exception.Message
    throw
} finally {
    $record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'qualification.json') -Encoding utf8
}
