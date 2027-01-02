[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = '.codex-run/ephemeral-runtime/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') }
$output = New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$record = [ordered]@{ status='incomplete'; sourceRevision=$null; sdkVersion=$null; requiredEvidenceSha256=$null;
    packageFeed='not-used; exact E06 feed qualification remains historical'; checks=@(); error=$null }
try {
    $revision = Assert-EphemeralRepositoryClean $repo
    $record.sourceRevision = $revision
    $registry = Get-EphemeralSuiteRegistry (Join-Path $repo 'verification/tla/ephemeral-coverage/qualification-suites.json')
    if ($registry.runtimeEvidence -cne 'verification/tla/ephemeral-coverage/E07-evidence.json') { throw 'Unknown required test-name authority.' }
    $requiredPath = Join-Path $repo $registry.runtimeEvidence
    $record.requiredEvidenceSha256 = Get-LfSha256 $requiredPath
    if ($record.requiredEvidenceSha256 -ine $registry.runtimeEvidenceSha256) { throw 'Required evidence record is unreviewed.' }
    $required = ([IO.File]::ReadAllText($requiredPath) | ConvertFrom-Json).runtime
    $projectionPath=Join-Path $repo 'verification/tla/durable-coverage/probes/D07/core-name-successor.json'
    if((Get-LfSha256 $projectionPath) -cne 'a81faf7db6ce3a6cf0c92d6eaabf5139afc498568fb64965c950d6805b623d9b'){throw 'Unreviewed current Core name projection'}
    $projection=Get-Content $projectionPath -Raw | ConvertFrom-Json
    if($projection.schemaVersion -ne 1 -or $projection.suite -cne 'core' -or $projection.requiredNamesCount -ne 408 -or @($projection.replacements).Count -ne 2){throw 'Unknown exact two-row projection'}
    function NameDigest([string[]]$Names){
        $ordered=[string[]]$Names.Clone(); [Array]::Sort($ordered,[StringComparer]::Ordinal)
        return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(([string]::Join("`n",$ordered)+"`n")))).ToLowerInvariant()
    }
    $coreNames=[string[]]$required.core.names
    if((NameDigest $coreNames) -cne $projection.historical.namesSha256){throw 'Core predecessor name authority changed'}
    foreach($pair in $projection.replacements){
        if(@($coreNames | Where-Object {$_ -ceq $pair.old}).Count -ne 1 -or @($coreNames | Where-Object {$_ -ceq $pair.new}).Count -ne 0){throw 'Ambiguous Core identity successor'}
        $coreNames=[string[]]@($coreNames | ForEach-Object {if($_ -ceq $pair.old){$pair.new}else{$_}})
    }
    if((NameDigest $coreNames) -cne $projection.successor.namesSha256){throw 'Core successor differs from reviewed native discovery'}
    if(@($required.ephemeral.names).Count -ne 691 -or $coreNames.Count -ne 408){throw 'Unknown full current engine/Core discovery'}
    # Extend the verified D07 projection without replacing any historical case.
    $required.core.names = [string[]]($coreNames + @(
        'OrcaCore.Core.Tests.Serialization.FixedWorkflowValueCodecCollectionTests.FixedCodec_RejectsUnpairedSurrogatesWithoutCollapsingValidInputs'
        'OrcaCore.Core.Tests.Serialization.FixedWorkflowValueCodecCollectionTests.LocalDateTimeRequiresMatchingZoneRulesWhileUtcAndExplicitOffsetsReplay'
    ))
    $coreDigest = NameDigest $required.core.names
    if ($coreDigest -cne '8215a9219f618915c2256e04af11545958902e780e3ccebd526ff62f9a21dedc') {
        throw 'Core discovery differs from D07 plus the RC2 text and zone regressions.'
    }
    # Keep E07 immutable. Require its full inventory plus both RC2 timer regressions.
    $timerTest = 'OrcaCore.Engine.Ephemeral.Tests.Timers.EphemeralTimerTests.EarlyOneShotCallback_RearmsUntilUtcDeadlineWithoutAnotherWorkflow'
    $longDelayTest = 'OrcaCore.Engine.Ephemeral.Tests.Timers.EphemeralTimerTests.Issue112_LongDelayRearmsUntilTheAbsoluteDeadline'
    $required.ephemeral.names = [string[]](@($required.ephemeral.names) + $timerTest + $longDelayTest)
    $ephemeralDigest = NameDigest $required.ephemeral.names
    if ($ephemeralDigest -cne '78831f89b19f24a66e85ba439717c69b05a22c99cd71038ecafcd629a2cc412d') {
        throw 'Ephemeral discovery differs from E07 plus both RC2 timer regressions.'
    }
    $record['nameProjectionSha256']=Get-LfSha256 $projectionPath
    # Keep the existing E07, D07 and RC2 checks above. Ownership adds rows only.
    $successorPath = Join-Path $repo 'verification/tla/ephemeral-coverage/ownership-name-successor.json'
    $record['ownershipProjectionSha256'] = Get-LfSha256 $successorPath
    if ($record.ownershipProjectionSha256 -cne '89a7d279b6ce56405ebae8b7e62018f326b3ec36ea3b553fad2694fb2cdc56e7') {
        throw 'Unreviewed ownership test-name projection.'
    }
    $successor = Get-Content $successorPath -Raw | ConvertFrom-Json
    if ($successor.schemaVersion -ne 1) { throw 'Unknown ownership test-name schema.' }
    foreach ($suite in @(
        @{ name='core'; added=14; total=424; renamed=6; newCases=30; current=454 },
        @{ name='ephemeral'; added=28; total=721; renamed=0; newCases=18; current=739 })) {
        $name = $suite.name
        $delta = $successor.$name
        $prior = [string[]]$required.$name.names
        if ((NameDigest $prior) -cne $delta.predecessorSha256 -or @($delta.additions).Count -ne $suite.added) {
            throw "Unrecognized $name predecessor or ownership additions."
        }
        $current = [string[]]($prior + $delta.additions)
        $unique = [Collections.Generic.HashSet[string]]::new($current, [StringComparer]::Ordinal)
        $digest = NameDigest $current
        if ($unique.Count -ne $suite.total -or $current.Count -ne $suite.total -or
            $delta.count -ne $suite.total -or $digest -cne $delta.namesSha256) {
            throw "Missing, duplicate or unreviewed $name test identities."
        }
        # Record expansion changes the display names of six serialized event cases.
        # Validate each predecessor before adding the contract and routing tests.
        $contracts = $delta.contracts
        if (@($contracts.replacements).Count -ne $suite.renamed -or @($contracts.additions).Count -ne $suite.newCases) {
            throw "Wrong $name contract projection size."
        }
        foreach ($pair in $contracts.replacements) {
            if (!$unique.Remove($pair.old) -or !$unique.Add($pair.new)) {
                throw "Ambiguous $name contract case replacement."
            }
        }
        foreach ($case in $contracts.additions) {
            if (!$unique.Add($case)) { throw "Duplicate $name contract case." }
        }
        $current = [string[]]$unique
        $digest = NameDigest $current
        if ($unique.Count -ne $suite.current -or $contracts.count -ne $suite.current -or $digest -cne $contracts.namesSha256) {
            throw "Missing, duplicate or unreviewed $name contract test identities."
        }
        # The protected policy digest is part of the WorkflowStartedEvent record display.
        # Keep the entire preceding inventory checked before replacing the two codec rows.
        if ($name -ceq 'core') {
            $lifecycle = $delta.protectedLifecycle
            if ($digest -cne $lifecycle.predecessorSha256 -or @($lifecycle.replacements).Count -ne 2) {
                throw 'Unrecognized protected lifecycle predecessor or codec cases.'
            }
            foreach ($pair in $lifecycle.replacements) {
                if (!$unique.Remove($pair.old) -or !$unique.Add($pair.new)) {
                    throw 'Ambiguous protected lifecycle codec case replacement.'
                }
            }
            $current = [string[]]$unique
            $digest = NameDigest $current
            if ($current.Count -ne $suite.current -or $lifecycle.count -ne $suite.current -or $digest -cne $lifecycle.namesSha256) {
                throw 'Missing, duplicate or unreviewed protected lifecycle codec identities.'
            }

            # Preserve the verified lifecycle inventory and require both AC-206 modes and the AC-686 guard.
            foreach ($case in @(
                'OrcaCore.Core.Tests.Compilation.NestedGraphTests.RootOnlyNodesAreRejectedInsideConditionals(durable: False)'
                'OrcaCore.Core.Tests.Compilation.NestedGraphTests.RootOnlyNodesAreRejectedInsideConditionals(durable: True)'
                'OrcaCore.Core.Tests.RepositoryGuardTests.GroupingComparison_HasPairedMeasuredPathsAndSettledAttemptsForEveryProvider'
            )) {
                if (!$unique.Add($case)) { throw "Duplicate Core qualification case '$case'." }
            }
            $current = [string[]]$unique
            $digest = NameDigest $current
            if ($current.Count -ne 457 -or $digest -cne 'ccd7ce552e01c024e6a90a85858a2379922d7480e3dca63fe445100588794261') {
                throw 'Core discovery differs from the lifecycle inventory plus the nested graph and grouping cases.'
            }

            # AC-696 adds one storage evidence guard after the verified grouping inventory.
            if (!$unique.Add('OrcaCore.Core.Tests.RepositoryGuardTests.PostgreSqlControlEvidence_CoversPairedBarriersAndRotatedPressureRuns')) {
                throw 'Duplicate PostgreSQL control evidence case.'
            }
            $current = [string[]]$unique
            $digest = NameDigest $current
            if ($current.Count -ne 458 -or $digest -cne 'cfd86f64e58df54ffa6ae4dd6e36eb75e07da8e88c68cb4451893427ab6034fb') {
                throw 'Core discovery differs from the grouping inventory plus the PostgreSQL control evidence case.'
            }

            # Keep all 458 established cases. Central lifecycle rules add the evaluator vectors and the full status matrix.
            foreach ($case in @(
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.CancellationRequest_IsSeparateFromItsSettlement'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.DeclaredRules_AreExactlyTheMatrix'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.ElectedControl_SelectsTheOnlyTransition(status: CancellationRequested)'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.ElectedControl_SelectsTheOnlyTransition(status: Running)'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.ElectedControl_SelectsTheOnlyTransition(status: Waiting)'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.Fire_MatchesTheMatrixAndKeepsItsError'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.Fire_RefusesUndefinedInputsWithTheSameError'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.Matrix_ClassifiesEveryStatusAndTrigger'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.QueryAndDecision_AgreeWithTheMatrix'
                'OrcaCore.Core.Tests.Lifecycle.LifecycleRuleMatrixTests.TerminalOutcomes_AreImmutable'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.ConcurrentReaders_DoNotAffectEachOther'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.DefaultDecision_GrantsNothing'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.EachGuard_SelectsItsOwnOutcome(proof: 0, disposition: 6, target: null, reason: 2)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.EachGuard_SelectsItsOwnOutcome(proof: 1, disposition: 7, target: 2, reason: 0)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.EachGuard_SelectsItsOwnOutcome(proof: 2, disposition: 4, target: null, reason: 3)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.EachGuard_SelectsItsOwnOutcome(proof: 3, disposition: 5, target: null, reason: 4)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.EachGuard_SelectsItsOwnOutcome(proof: 4, disposition: 2, target: null, reason: null)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.EvaluatorComesFromTheExpectedAssembly'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: 8, target: null, name: null, guarded: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: Apply, target: 2, name: "named", guarded: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: Apply, target: 2, name: null, guarded: True)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: Apply, target: null, name: null, guarded: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: Conflict, target: null, name: null, guarded: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: None, target: null, name: null, guarded: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RefusesIncompleteRules(disposition: Reject, target: 2, name: null, guarded: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RejectsDuplicateAndMixedDeclarations'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Freeze_RequiresDeclaredValuesAndNamedGuards'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.GuardFailure_IsNeverHiddenByAnotherMatch(reverse: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.GuardFailure_IsNeverHiddenByAnotherMatch(reverse: True)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.Inspection_IsOrderedStableAndRunsNoGuard'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.LaterDeclarations_CannotChangeAFrozenTable'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.LoneGuardFailure_IsNotReportedAsNoRule'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.LoneGuardedRule_StillRunsItsGuard'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.OverlappingGuards_ConflictEvenWithOneTarget(sameTarget: False, reverse: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.OverlappingGuards_ConflictEvenWithOneTarget(sameTarget: False, reverse: True)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.OverlappingGuards_ConflictEvenWithOneTarget(sameTarget: True, reverse: False)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.OverlappingGuards_ConflictEvenWithOneTarget(sameTarget: True, reverse: True)'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.SparseDomain_TreatsGapsAsUnknownInput'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.UnknownInputAndMissingRule_AreDifferentRefusals'
                'OrcaCore.Lifecycle.Tests.TransitionTableTests.UnsupportedDomains_AreRefusedBeforeUse'
            )) {
                if (!$unique.Add($case)) { throw "Duplicate lifecycle rule case '$case'." }
            }
            $current = [string[]]$unique
            $digest = NameDigest $current
            if ($current.Count -ne 498 -or $digest -cne 'c736bdb836246bbde5f0d01f8943d5566f570d7d879752fc302a6d87404e52c5') {
                throw 'Core discovery differs from the PostgreSQL control inventory plus the lifecycle rule cases.'
            }
        }
        # Execution resources add host-local admission, one shared host budget and
        # the ordinary rows of the governed retry matrix. The 739 cases stay checked above.
        if ($name -ceq 'ephemeral') {
            foreach ($case in @(
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.CatalogRejectsAmbiguityAndPreflightReportsMissingBinding'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.CombinedClassCeilingSkipsOnlyBlockedWorkAndPreservesQueueOrder'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.EarlierReviewDuringPolicyCallbackPreventsBarging'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.ExactDefaultCoalescesAndIllegalCompositionsFail'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.ExactRollingBoundaryAndCancellation(lanes: False, starts: 10)'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.ExactRollingBoundaryAndCancellation(lanes: True, starts: 40)'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.ExpiredProvisionalDecisionCannotConsumeTheOnlyStart'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.FaultsAndInvalidDecisionsDoNotSpendStarts'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.StaleEligibilityIsDiscardedAndCancellationWakesDemandWaiter'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.ExecutionResourceTests.UnusedReservationDoesNotChargeAndAnotherHostIsIndependent'
                'OrcaCore.Engine.Ephemeral.Tests.Governance.HostGovernanceExecutionTests.OrderAndInvoiceShareOneHostBudgetWithoutListingStepTypes'
                'OrcaCore.Engine.Ephemeral.Tests.Ownership.RetryCapacityTests.GovernedRetry_CannotEnterUntilOldLifetimeWrappedTaskSettles(capacity: "ordinary", delayed: False, throws: False)'
                'OrcaCore.Engine.Ephemeral.Tests.Ownership.RetryCapacityTests.GovernedRetry_CannotEnterUntilOldLifetimeWrappedTaskSettles(capacity: "ordinary", delayed: False, throws: True)'
                'OrcaCore.Engine.Ephemeral.Tests.Ownership.RetryCapacityTests.GovernedRetry_CannotEnterUntilOldLifetimeWrappedTaskSettles(capacity: "ordinary", delayed: True, throws: False)'
                'OrcaCore.Engine.Ephemeral.Tests.Ownership.RetryCapacityTests.GovernedRetry_CannotEnterUntilOldLifetimeWrappedTaskSettles(capacity: "ordinary", delayed: True, throws: True)'
            )) {
                if (!$unique.Add($case)) { throw "Duplicate execution resource case '$case'." }
            }
            $current = [string[]]$unique
            $digest = NameDigest $current
            if ($current.Count -ne 754 -or $digest -cne 'd7df19292115a1d52672abb23eb948c15a3448b34c64da50ddbbbc48507b6560') {
                throw 'Ephemeral discovery differs from the contract inventory plus the execution resource cases.'
            }
            # Keep all 754 established cases. The publication gate covers three terminal outcomes.
            foreach ($case in @(
                'OrcaCore.Engine.Ephemeral.Tests.Execution.ContinuationCommitTests.TerminalOutputCannotPrecedeItsCommittedState(status: Cancelled)'
                'OrcaCore.Engine.Ephemeral.Tests.Execution.ContinuationCommitTests.TerminalOutputCannotPrecedeItsCommittedState(status: Completed)'
                'OrcaCore.Engine.Ephemeral.Tests.Execution.ContinuationCommitTests.TerminalOutputCannotPrecedeItsCommittedState(status: Failed)'
            )) {
                if (!$unique.Add($case)) { throw "Duplicate terminal publication case '$case'." }
            }
            $current = [string[]]$unique
            $digest = NameDigest $current
            if ($current.Count -ne 757 -or $digest -cne '4a5dfa1fe9b3335ce7e0e352df48cdd55af15b9b7eec058cabe0a2bedcc3f1a2') {
                throw 'Ephemeral discovery differs from the resource inventory plus the terminal publication cases.'
            }
        }
        $required.$name.names = $current
        $record[$name+'NamesSha256'] = $digest
    }
    # Export expectations only. Historical result counters describe different runs.
    $inventory = [ordered]@{}
    foreach ($suite in @('core','ephemeral','guards')) {
        $inventory[$suite] = @{total=$required.$suite.names.Count; names=$required.$suite.names}
    }
    $inventory | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'required-test-names.json') -Encoding utf8
    $sdkLog=Join-Path $output 'sdk-version.log'
    if((Invoke-EphemeralNative 'dotnet' @('--version') $repo $sdkLog) -ne 0){throw 'Cannot resolve SDK version.'}
    $record.sdkVersion=[IO.File]::ReadAllText($sdkLog).Trim()
    foreach ($operation in @('restore','build')) {
        $arguments = if ($operation -eq 'restore') { @('restore','OrcaCore.slnx','--nologo') }
                     else { @('build','OrcaCore.slnx','-c','Release','--no-restore','--nologo') }
        $exitCode = Invoke-EphemeralNative 'dotnet' $arguments $repo (Join-Path $output "$operation.log")
        if ($exitCode -ne 0) { throw "$operation exited $exitCode." }
    }
    foreach ($target in @(
        @{ name='ephemeral'; project='tests/OrcaCore.Engine.Ephemeral.Tests' },
        @{ name='core'; project='tests/OrcaCore.Core.Tests' },
        @{ name='guards'; project='tests/OrcaCore.DeveloperSurface.Guards' })) {
        $name = $target.name
        $names = [string[]]$required.$name.names
        $resultsDirectory = Join-Path $output $name
        $arguments = @('test',$target.project,'-c','Release','--no-build','--no-restore','--logger',"trx;LogFileName=$name.trx",'--results-directory',$resultsDirectory)
        if ($name -eq 'guards') {
            $filter = [string]::Join('|',@($names | ForEach-Object { "FullyQualifiedName=$_" }))
            $arguments += @('--filter',$filter)
        }
        $exitCode = Invoke-EphemeralNative 'dotnet' $arguments $repo (Join-Path $output "$name.log")
        $summary = Assert-EphemeralTrx (Join-Path $resultsDirectory "$name.trx") $names $exitCode
        if($summary.total -ne $names.Count -or $summary.extraPassed -ne 0){throw 'D07 requires exact current discovery, with no extra or skipped rows'}
        $record.checks += [ordered]@{ name=$name; nativeExitCode=$exitCode; rows=$summary }
        Write-Host "$name passed $($summary.required) required and $($summary.extraPassed) additional rows."
    }
    if ((Assert-EphemeralRepositoryClean $repo) -cne $revision) { throw 'Source revision changed during qualification.' }
    $record.status = 'passed'
} catch {
    $record.error = $_.Exception.Message
    throw
} finally {
    $record | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'runtime-qualification.json') -Encoding utf8
}
