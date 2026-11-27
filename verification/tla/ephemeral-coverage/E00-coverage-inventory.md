# E00 — current ephemeral protocol coverage inventory

Status: complete; independently approved by Astra 6.2. Date: 2026-11-27.
This inventories E01–E07 and prepares E01; it does not implement or qualify a new model.

## Checked revision and fresh evidence

Branch `codex/ephemeral-tla-coverage-plan`; initial checked HEAD
`3a6acffca6c010a258223dd3096e02a2beb6cb34`. Master was fetched and merged before work;
`origin/master` was `960c0383c6eef477d97630d39cb55ef4844a1f36`, already an ancestor.
Product/test/model inputs at this initial HEAD are those of that master; the extra
commit adds the coverage plan. A required pre-review fetch then found master
`a8c89472d3f87c550b8489eebdb546d29893562b` (durable lease-confirmation work, PR #45).
Draft checkpoint `53f3f52` preserved local work, and merge `2c45c9b1aa6c17f3864e0569c212406a13cc0106`
integrated master cleanly. Incoming changes touched durable recovery, the shared TLA
runner's manifest inclusion, guard fixtures, and the verification index. Ephemeral,
Core, Abstractions, their unit projects and the public behavior scenario drivers are
byte-identical to the tested initial revision. The affected Guards lane was rebuilt
and rerun on the integrated tree: 44 passed, 0 failed/skipped. Ephemeral's 477 results
are retained against identical inputs, without an unnecessary repeat.
Current E00 edits remain documentation/evidence only.

[E00-baseline.json](E00-baseline.json) records source/test/model tree IDs, evaluated
Compile counts and explicit exclusions, discovery counts, executed counters, and
SHA-256 hashes of local evidence files, and exact credited executed display identities.
Its postSync section separately records integration and rerun identities; it does
not relabel earlier runs. Raw logs/TRX/Compile JSON are local ignored
files under `.codex-run/ephemeral-e00/`; the compact record survives this worktree.
Local evidence hashes identify the runs; they are not hosted-CI results.

| Project / command | Current result | Credit |
|---|---|---|
| Ephemeral Release discovery and complete test run | 33 evaluated Compile items; 23 excluded paths; 477 discovered display rows; 477 passed, 0 failed, 0 skipped | Current executable baseline; a passing count alone does not establish an assertion |
| Core Release discovery | 40 Compile items; 19 excluded paths; 366 discovered rows | Compiled/discovered only; Core suite not executed for E00 |
| DeveloperSurface Guards Release discovery | 50 Compile items; 337 discovered rows | Discovery only outside the next row |
| Guards `ExecutableBehaviorInfrastructureGuards.Section4Scenario_`, `Section5Scenario_`, `Section6Scenario_` | 44 passed, 0 failed, 0 skipped | Actual scenario body determines the mode credited; several cases are durable-only |
| BehaviorScenarios library Compile evaluation | 13 items | This is a library invoked by Guards, not an independently discovered test project |

SDK: private existing `X:/oc-e-sdk/dotnet.exe` 10.0.403, accepted by the repository's
10.0.301/latestFeature policy. The initial PATH-based command failed SDK resolution;
the successful commands used that private SDK and process-local DOTNET_ROOT/PATH.
No SDK policy or system installation was changed.

Reproduce from the repository root with an installed SDK matching `global.json`:

```powershell
dotnet msbuild tests/OrcaCore.Engine.Ephemeral.Tests/OrcaCore.Engine.Ephemeral.Tests.csproj -nologo -getItem:Compile
dotnet msbuild tests/OrcaCore.Core.Tests/OrcaCore.Core.Tests.csproj -nologo -getItem:Compile
dotnet msbuild tests/OrcaCore.DeveloperSurface.Guards/OrcaCore.DeveloperSurface.Guards.csproj -nologo -getItem:Compile
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --list-tests
dotnet test tests/OrcaCore.Core.Tests -c Release --list-tests
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --list-tests
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --no-build --logger 'trx;LogFileName=ephemeral.trx' --results-directory .codex-run/ephemeral-e00
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --no-build --filter 'FullyQualifiedName~ExecutableBehaviorInfrastructureGuards.Section4Scenario_|FullyQualifiedName~ExecutableBehaviorInfrastructureGuards.Section5Scenario_|FullyQualifiedName~ExecutableBehaviorInfrastructureGuards.Section6Scenario_' --logger 'trx;LogFileName=behavior.trx' --results-directory .codex-run/ephemeral-e00
```

Compile counts are evaluated source items, not Fact/Theory counts. Discovery rows
include expanded theory data. Counts from older qualification trees are not expected
to equal this tree's 477. The [post-interpreter-removal inventory](../../../openspec/changes/reshape-developer-facing-interfaces/artifacts/phase-g/coverage.md)
is supporting history, not a substitute for current evaluation/discovery.

## Requirements and actual execution boundaries

| ID | Owning requirement anchors | Current implementation boundary |
|---|---|---|
| R1 | [Adversarial concurrency coverage](../../../openspec/specs/quality-and-verification/spec.md#requirement-runtime-concurrency-and-identity-invariants-have-adversarial-coverage); [timeout scopes](../../../openspec/specs/workflow-authoring/spec.md#requirement-workflow-wait-and-step-timeouts-have-distinct-authoring-scopes) | `Execution/StepAttemptDecision.cs`: winner + UTC sample under its gate; timeout hook and decision notification after unlocking; adapter consumes verdict before publishing detached result |
| R2 | [Deadline/operation identity verification](../../../openspec/specs/quality-and-verification/spec.md#requirement-deadline-and-operation-identity-semantics-are-executable); [saturation/physical capacity](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-saturation-parks-the-exact-owner) | Adapter `ExecuteStepAsync`/`BlockForRetry`; retry wake rechecks exact fiber/block in owning lane; body lifetime, capacity-release continuation and callbacks have separate ownership |
| R3 | [Admission closure](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-host-shutdown-closes-admission-atomically); [quiescence](../../../openspec/specs/management-and-querying/spec.md#requirement-completed-ephemeral-host-shutdown-proves-host-wide-quiescence); [incomplete stop](../../../openspec/specs/management-and-querying/spec.md#requirement-incomplete-ephemeral-host-shutdown-preserves-truthful-ownership) | `Hosting/EphemeralHostLifetime.cs`, instance lifetime and facade admission share host gate; last-release zero check/cleanup-lease acquisition is atomic; cleanup executes outside gate; observation interruption differs from shared stop |
| R4 | [Resource wait yields its quantum](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-resource-waits-do-not-retain-an-executing-fiber-quantum); saturation R2 | Adapter `.Resources.cs`: acquire outside instance lane; exact blocked obligation checked inside resume; local lease becomes stored grant or is returned; availability signal prompts a recheck |
| R5 | [Public join authoring](../../../openspec/specs/workflow-authoring/spec.md#requirement-parallel-authoring-defines-deterministic-join-structure); [ForEach authoring](../../../openspec/specs/workflow-authoring/spec.md#requirement-foreach-authoring-uses-the-structured-scope-contract); [join semantics](../../../openspec/specs/structured-fiber-execution/spec.md#requirement-join-policies-define-one-scope-outcome); [bounded ForEach](../../../openspec/specs/structured-fiber-execution/spec.md#requirement-bounded-root-foreach-uses-dynamic-isolated-item-fibers); [join/admission verification](../../../openspec/specs/quality-and-verification/spec.md#requirement-join-and-bounded-fan-out-semantics-are-executable) | Shared ScopeReducer/FiberScheduler plus ephemeral branch/ForEach/merge/limits adapter; child terminal and merge ordered by lane, parent token reacquired; path, admitted-item and physical-capacity ownership differ |
| R6 | [Event matching](../../../openspec/specs/event-routing-and-waits/spec.md#requirement-waits-match-by-declared-event-identity-and-correlation); [wait-owner model contract](../../../openspec/specs/wait-ownership-model-verification/spec.md) | Instance lane commits exact-wait acceptance before executing successor; routing-index physical reservation survives turn; route lookup and cross-instance operations remain separate |
| R7 | [Retirement unit](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-terminal-retention-retires-one-complete-ownership-unit); [key reuse](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-start-idempotency-expires-with-atomic-retirement); [physical settlement](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-physical-settlement-is-independently-observable) | Facade StartCoreAsync reserves/publishes under gate but executes Init outside; lifetime eligibility/pins and retention index select under gate; sampled monotonic age and commit ordinal differ; payload cleanup outside gate; passive receipt retains original identity |

Source paths above are relative to `src/OrcaCore.Engine.Ephemeral/` unless marked
shared. A synchronization boundary is credited only for the state it owns; the
inventory does not combine a lock, await and later cleanup into a single action.

## Assertion matrix and remaining work

Classification: **covered** means the named current executable asserts this bounded
behavior; **partial** means a related executable exists but a specified schedule or
assertion is absent; **missing** means no dedicated current check was identified;
**unsupported** means outside the current product surface. No new defect is claimed.
All named ephemeral methods below appeared in current discovery and the passing TRX.

| Row / case | Assertion and evidence actually credited | Classification / next action |
|---|---|---|
| I01 / E01 / R1 | `StepDeadlineElectionTests.StepResultIsElectedAgainstItsDeadline`: 7 rows, root/branch/item at equality with timer enabled, root/branch/item after deadline with callbacks suppressed, root one tick before deadline | Partial: no timer-suppressed equality; synchronous success only; child merge ignores child markers. E01 adds causal equality/exception/child-output controls |
| I02 / E01 / R1 | `ElectedTimeoutSurvivesWrapperFailureBeforeDecisionPublication`: 2 friend-level rows hold timer's synchronous timeout hook and assert faulted/cancelled wrapper cannot bypass elected timeout | Covered for this actual gap; retain separately from pending user cancellation handlers |
| I03 / E01 / R1 | `WrapperFailureBeforeObservationDoesNotNeedATimerCallback`: 2 friend rows; timely wrapper fault preserves actual error, cancelled wrapper throws cancellation | Covered before deadline; exact/expired fallback without timer still a design gap |
| I04 / E01 / R1 | `ResultElectedBeforeDeadlineSurvivesDelayedPhysicalSettlement`: 1 root row holds WorkCompletionPending, advances past deadline, then observes success/state 99 | Covered for elected winner vs delayed wrapper completion; branch/item marker and exception variants are partial |
| I05 / E01–E02 / R1–R2 | `TimeoutKeepsPhysicalOwnershipUntilLateReturnOrFailure`: 4 root rows, late return/throw, early timer control; settlement incomplete then complete, state stays 17, status stays failed | Covered as stated; root failure status alone does not pin timeout cause. New E01 assertions should check typed detached code and forbidden downstream work |
| I06 / E01–E03 / R1–R3 | `SettlementReceiptTests.LogicalTimeout_DoesNotSettleBlockedPhysicalWork`: 6 root/branch/item × retention rows, output unavailable with null InnerException before/after late IOException, same detached code, receipt pending/complete | Covered physical/error preservation; existing assertion compares codes but does not require `WF-STEP-TIMEOUT` |
| I07 / E01 / R1 | Dedicated ephemeral attempt-election TLA+ module and mutation-qualified exact-boundary property | Missing; E01 narrowly models election/notification and tests source correspondence. Durable step-outcome model assumes a different commit protocol |
| I08 / E01 / R1 | Early timer rearm is exercised by I05; adapter also accounts for backward UTC while retention uses monotonic timestamps | Partial: no backward-UTC rearm assertion found in current election/timer/shutdown scope. E01 adds controlled test; monotonic model does not cover clock jumps |
| I09 / E02 / R2 | `PhysicalOwnershipTests.RetryWinner_DoesNotHideTheTimedOutOlderPhysicalAttempt`: 2 rows, attempt 2 completes while old body remains active and eviction fails. Executed Guards Section4 `3.5/attempt-local-replace-state` proves ephemeral failed-retry detached state 99 discarded, retry starts with 1, successor sees 2 | Partial: does not assert exact stable StepOperationId/ordinals or old/new committed marker after late timed-out return |
| I10 / E02 / R2 | `OriginalStepFailureTests.FinalRetry_SelectsActualObjectAndPreservesUserInvocationWrapper`: 12 scope/wrapper/retention rows; final original object selected. `ResourceGovernanceTests.StepTimeout_DoesNotRunWhileWaitingForNamedStepPermit` asserts acquisition precedes step deadline | Covered respective assertions; cancellation/physical release and exact two-attempt capacity ledger remain E02 design |
| I11 / E03 / R3 | `ShutdownDrainTests.Closed_RetryBackoffCanAdmitAnotherAttempt_WithoutCancellation`, `Closed_AcceptsNewOutputWaits_AndLetsEventsAndDelayAttemptsDrain`; `ShutdownOwnershipTests.AdmittedInit_RemainsOwnedBeforeAnInstanceExists_AndOnlyStoppingAbortsIt` | Covered finite closure/drain schedules; future model must permit direct Open→Stopping |
| I12 / E03 / R3 | `ShutdownOwnershipTests.CompletionHandoffs_AreJoinedAfterTheirLogicalOperationEnded`, `FirstCancellationDispatch_IsJoinedAcrossRepeatedRequests_EvenAfterBodyReturn`, `CancellationOfOneObserver_DoesNotCancelOtherObserversOrTheSharedJoin`; `ShutdownBoundaryTests.AccountingFailure_IsStickyAndRetainsAPositiveFaultObligation` | Covered selected handoffs/fault/local interruption; no dedicated finite stable-quiescence model. E03 audits reachable atomic transfer before adding one |
| I13 / E04 / R4 | `ContinuationOwnershipTests.TerminalUnit_WaitsForRetryGrantOrTimerCompletion_ThenCannotBeResurrected` includes resource cancellation before grant; `SelectedRoot_ResourceGrantBackgroundFailureFailsInstanceObservably` injects a business exception in the resumed step | Partial: neither isolates a physically acquired grant waiting to transfer when terminal fence wins; neither establishes infrastructure resume/disposal failure. E04 tests real lane backlog if source reachability confirms |
| I14 / E04 / R4 | `SelectedParallel_SaturatedPoolReleasesTurnForRunnableSiblingAndResumesOwner`, `HostGovernanceExecutionTests.ExactNamedStepThrottle_IsSharedAcrossInstances`, `ExactCaseSensitiveTransientPool_IsSharedAcrossInstances` | Covered lane release and shared capacity examples; no durable lease/FIFO inference |
| I15 / E05 / R5 | `PublicParallel_ReferenceModelCompletionPermutationsProduceOneOrderedMerge` (4 branches) and `PublicForEach_ReferenceModelCompletionPermutationsProduceOneIndexedMerge` (6 items) each sample 3 seeded orders under WhenAll | Covered sampled ordering; not exhaustive permutations or WhenAllOutcomes reference-model qualification |
| I16 / E05 / R5 | `SelectedParallel_WhenAllFailureStillRunsEveryAuthoredSibling`, `SelectedParallel_WhenAllExceptionStillRunsEveryAuthoredSibling`, `SelectedParallel_WhenAllOutcomesMergesOrderedSuccessAndFailureData`, `FailedBranchWaitsForItsParkedSiblingAndSkipsTheMergeAndContinuation`; `OriginalStepFailureTests.TrueAggregate_HasOnlyOrderedDetachedTypedCauses` | Covered sibling barrier/outcome examples and ordinary ordered causes; reversed-failure scenario in Guards is durable-only. E05 checks terminal/last-child and residual-work combinations without assuming a gap inside a single lane turn |
| I17 / E05 / R5 | `SelectedForEach_MaxConcurrencyLimitsAdmittedNonterminalFibers`, `SelectedForEach_HostPathCeilingTightensNodeAdmissionAndParkedItemKeepsSlot`, `SelectedForEach_EmptySnapshotMergesExactlyOnceUnderBothJoins` | Covered finite admission/empty examples; E05 combines parked, completing and pending item with explicit slot/token conservation |
| I18 / E05 / R5 | Executed Guards Section6 task `3.6/ancestor-terminal-suppresses-merge` invokes StructuredFanoutScenarioHost including 4 ephemeral Parallel/ForEach × join-policy deadline schedules; Section5 `3.6/foreach-lower-limit-and-admitted-slots` and `3.6/parent-release-child-queue-merge-reacquire` are durable-only | Covered only the explicit ephemeral subcases; no ephemeral admission/token credit from those two durable Section5 scenarios. Step vs wait vs workflow deadline remain distinct |
| I19 / E05 / R5 | Public WhenFirst/WhenAny, nested fan-out and obsolete interpreter tests | Unsupported: builders expose only WhenAll/WhenAllOutcomes. Excluded core reducer/reference tests supply historical design input only |
| I20 / E06 / R6 | `WaitOwnershipModelTests` 13 rows: committed successor/caller cancellation, exact predecessor release, escaping continuation retry, duplicate, stale timer, 4 full-key differences; `DeliveryRecoveryTests` 9 rows; `TimerEventRaceTests` 3 rows | Covered named executable schedules; comprehensive current-source projection/interface audit remains E06 |
| I21 / E06 / R6 | Existing compositional wait model: 12 completed literal observer/profile searches at historical bounds; source .tla/.cfg unchanged since qualification | Partial for current-source claim: #43 removed interpreter/changed engine, adapter, instance, resume/scheduler and retention callers. Do not inherit the old source mapping without E06 audit |
| I22 / E07 / R7 | `ConcurrentStartTests.SameKeyStartedWhileTheFirstIsInFlight_ReplaysTheSingleInstance`, `SameKeyWaiter_TakesOwnershipAfterProvisionalOwnerIsCancelled`, `CancellationDuringFingerprinting_StopsAReplay`; `ContinuationOwnershipTests.AcceptedInstance_CannotBeAbortedByTheProvisionalCleanupPath` | Covered actual start/replay/abort schedules; current start model excludes host closure and provisional cleanup internals |
| I23 / E07 / R7 | `RetentionInterleavingTests.StartKeyRetirement_ReplayDecisionSurvivesReplacementDuringPinRelease` and `StartKeyRetirement_CallBeforeSweepInspectsReplacementAfterFingerprinting`, both matching/conflict rows; `TerminalRetentionTests.ExpiredKey_CompetingStartsCreateOneReplacement_AndChangedInputStillConflicts` | Covered old/new decision and replacement examples; retirement model only one sweep/replacement |
| I24 / E07 / R7 | `RetentionSweepTests.DelayedSettlementSample_UsesCommitOrderForCapacityAndSampleOrderForAge`, `ManualRetirementFreesCapacityBeforeItsCleanupRuns`, wrap/last-unpin tests; `SettlementReceiptTests.AgeExpiry_AndKeyReuse_DoNotRedirectTheOriginalReceipt` | Covered exact sample/ordinal/cleanup/receipt assertions. E07 must credit this before expanding retirement model; no count-selection model or repeated-generation proof identified |
| I25 / cross-area | Guards task `3.9/attempt-copy-fencing-overlap`, coordinate/redispatch/budget scenarios use DurableScenarioProvider, despite shared timeout/authoring vocabulary | Unsupported as ephemeral evidence: 44 passing behavior rows do not fill I09's ephemeral identity/late-return gap |

Abbreviated method names in a row inherit the first named class unless another class
is supplied. `Selected*`/`Public*` methods in I13–I17 are in
`Execution/StructuredFiberExecutionPublicTests.cs`. Current baseline class counts and
exact exclusions are in the JSON, including actual display arguments for all 16
existing election rows and the other credited methods. E01 summarizes those rows.

## Historical model evidence and drift

| Evidence | Historical identity / bounded claim | Current comparison / credit |
|---|---|---|
| [Start model](../start-idempotency/README.md), [retirement model](../start-key-retirement/README.md) | README reports 7,610 and 1,472 distinct normal states. Model/docs last changed at `19bfe7d8854e56e1eaa4d8625a5c8154edc29df9`; this is a Git input marker, not a fabricated executed-run SHA | Not rerun for E00. Inputs retained; source correspondence now includes newer lifetime/retention/interpreter changes. Runtime schedules above were rerun |
| [Wait full-bound record](../wait-ownership/full-bound-results.md) | Qualification source `66f0bc15d5f29c977a669a755ecf2ef2ac7804ac`; 12 literal observer/profile completions; 452 historical ephemeral cases. Original joint runs remain inconclusive | `git diff 66f0bc15 origin/master`: .tla/.cfg unchanged; affected production path refactored, plus retention index. Current runtime tests pass; E06 mapping audit still open |
| [Phase A F03](../../../openspec/changes/repair-runtime-correctness/artifacts/phase-a-qualification-2026-11-17.md) | Reviewed integration `edf464f1c83d76d70121252bff81f51a9dae9708`, tree `b56068a8cd3bdb1306b3c118bb42bb2978e7390d`; 430 historical ephemeral tests | `StepAttemptDecision.cs` last changed at `1aab3e1b87a09f9575387e09d1cd5fa442658cba`; adapter/callers subsequently changed. Current 16 election rows pass; E01 causal controls remain partial |

No new TLC runs were necessary to establish compile/discovery inventory. No model
checks or old green suite counts grant new whole-engine qualification. Native/package,
durable/provider crash, DAG and codec support matrices are outside this protocol
inventory; no such support status changes.

## First gap, review and handoff

E01 question: can the election, synchronous timeout hook, notification and wrapper
fallback interleave so the elected cause changes or equality is treated as timely?
The current C# controls cover several paths but leave timer-suppressed equality,
child-marker observability, late/error cause and backward-UTC rearm assertions partial.
See [E01 design](E01-attempt-election-test-design.md) for the bounded model, source
mapping, witnesses, mutations and executable schedule assertions.

Astra approved this inventory and the E01 design on the integrated source. The
exact final artifact hashes and limits are in [the review](../../../docs/review/tla-ephemeral-e00-astra-review-2026-11-27.md).
The [area ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md)
records E00 complete; sync master again before committing or resuming E01.
E01 remains unimplemented; no lower-priority case starts as part of E00.
