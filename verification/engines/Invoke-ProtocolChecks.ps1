[CmdletBinding()]
param([Parameter(Mandatory)][string]$EvidenceRoot)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$runner = Join-Path $root 'scripts/verification/Invoke-TlaModelCheck.ps1'
$evidence = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceRoot)

function Test-ProtocolProfiles([string]$Directory, [string]$Module, [string[]]$Profiles) {
    $model = Join-Path $root "verification/tla/$Directory"
    $output = Join-Path $evidence $Directory
    if (Test-Path $output) { throw "Use a fresh output directory for $Directory" }
    & $runner -ModelDirectory $model -ModuleName $Module -Profile $Profiles -OutputDirectory $output
    $results = (Get-Content -LiteralPath "$output/results.json" -Raw | ConvertFrom-Json).results
    if ($results.Count -ne $Profiles.Count) { throw "Incomplete profile set for $Directory" }
    foreach ($name in $Profiles) {
        $row = @($results | Where-Object profile -eq $name)
        if ($row.Count -ne 1 -or $row[0].status -notin 'passed','expected-counterexample') {
            throw "$Directory/$name did not satisfy its configured expectation"
        }
    }
}

Test-ProtocolProfiles wait-ownership EphemeralWaitOwnership @(
    'HandoverSafety','Mutant-MissingActiveGuard','Witness-event-first','Witness-timer-first',
    'Witness-rollback','Mutant-ConsumeOnFailure','Mutant-DualWinner')
Test-ProtocolProfiles ephemeral-shutdown-quiescence EphemeralShutdown @(
    'Safety-Callback','Witness-SuccessorLast','GapHandoff')
Test-ProtocolProfiles ephemeral-resource-grant EphemeralResourceGrant @(
    'Safety-Single','Witness-PrequeueCancel','LeakPrivate')
Test-ProtocolProfiles ephemeral-retention EphemeralRetentionEligibility @(
    'Safety-Combined','Witness-CombinedAgeFirst','Mutation-IgnorePhysical')
Test-ProtocolProfiles durable-continuation-lease ContinuationLease @(
    'Current','Settlement','MissingAttemptCheck')
Test-ProtocolProfiles durable-continuation-overlap ContinuationOverlap @(
    'Safety','LawfulCommonRead','SkipStreamCAS')
Test-ProtocolProfiles durable-stop-handoff DurableStopHandoff @(
    'Safety','Progress','StoppedHandoffRecovery','AllowStoppedAClaim')
