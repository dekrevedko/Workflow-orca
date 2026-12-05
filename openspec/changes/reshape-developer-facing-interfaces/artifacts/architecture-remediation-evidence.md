# Architecture remediation evidence

This index follows the November 16 architecture plan. The merged baseline is `057ec062`
with [PR 55](https://github.com/dekrevedko/Workflow-orca/pull/55). The local companion
checkpoints through `d5699e92` add candidate evidence. The published preview and the
support scope are tracked in [Production Readiness](../../../../docs/production-readiness.md).

## December 3 local qualification

Task 8.10 carries current compiled evidence on the combined candidate. The approved
Task 3.1 and 3.2 closeout covers all 24 DAG progression scenarios, including the local
integration of PR #44 and its exact cancellation orderings. The durable state-query
contract, explicit in-memory provider warning and developer journeys are also in
the local candidate. The earlier checkpoints below retain their original scope.
[Candidate qualification and review](task-10-release-candidate-qualification-2026-12-03.md)

## Findings and executable evidence

| Area and finding | Disposition and evidence |
| --- | --- |
| Durable execution F01 | Merged in #28. `DurableCoherentLoadTests.PositionOnlyCommitRejectsASecondHostAtTheOldVersion` and `InterleavedCheckpointLoadMustNotCommitPublishTwice` exercise the changed journal fence. Shared `RuntimePositionCertification` runs through the three providers, including independent relational stores. The long-loop test counts extra position facts without adding commit boundaries. [Phase A qualification](../../repair-runtime-correctness/artifacts/phase-a-qualification-2026-11-17.md) |
| Durable output F02 | Merged in #30. `DurableOutputObservationTests.WaitForOutputObservesCompletionCommittedOnlyOnAnotherHostWithinOneSecond` exercises the remote commit without a local hint. `IdleRechecksKeepTheHostSubscriptionListStableWithThousandsOfWaiters` protects one registration per caller across bounded rechecks. DAG provider fan-out remains a separate Phase C item. [Phase C qualification](../../bound-runtime-observation/artifacts/qualification.md) |
| Ephemeral execution F03 | Merged in #28. `StepDeadlineElectionTests.StepResultIsElectedAgainstItsDeadline` and `WrapperFailureBeforeObservationDoesNotNeedATimerCallback` cover the result, timer and wrapper orderings. The E01 boundary suite adds timer suppression and clock movement. [Deadline election suite](../../../../tests/OrcaCore.Engine.Ephemeral.Tests/Execution/StepDeadlineElectionTests.cs) |
| DAG replay F04 | Merged in #31. `DagChildRecoveryTests.JoinRace_LostAckThenParentCancellation_ReplaysTheCommittedJoin` and `JoinRace_ParentCancellationBeforeFirstJoin_PreservesIndependentCause` exercise opposite cancellation orderings. The DAG track owns the remaining progression gates. [Join cases](../../../../tests/OrcaCore.Hosting.Tests/DagChildRecoveryTests.JoinRace.cs) |
| Shared identity F05 and F06 | Merged in #28. `OutcomeFingerprintTests.EventNamesCannotInjectAnotherWaitIntoTheFingerprint` and `SchemaOrderingIsOrdinalAcrossCultures` cover caller strings and locale. `EngineRegistrationProfileTests.DelimitersInPoolNamesCannotHideAConflictingProfile` and `EveryBehavioralProfileDifferenceIsRejectedBeforeMutation` cover the structural host profile. [Phase A qualification](../../repair-runtime-correctness/artifacts/phase-a-qualification-2026-11-17.md) |
| SQL Server scope F07 | Merged in #50. The package manifests and clean SQL Server consumer verify the experimental label and existing correctness. Indexed ordinary-workflow and governance storage remain prerequisites for a future supported tier. [SQL Server scope qualification](../../scope-sqlserver-provider-support/artifacts/qualification.md) |
| Governance F08 | Merged in #33. Engine recovery decodes the latest verified full-state record. PostgreSQL retrieves it with the committed version in one indexed query. Experimental SQL Server still reads its full state document. The related FIFO resize moved to #35. [Phase E qualification](../../recover-latest-governance-state/artifacts/qualification.md) |
| DAG idle work F09 | Merged in #37 and #48. `DagScheduler_CachedNoReadyRunRecoversRemoteJoinAfterLostWake` runs in memory and on both databases. Separate mapper tests prove retirement after the mapper returns and preserve subsequent admission. [Cache qualification](../../admit-durable-dag-run-progression/artifacts/phase-f-no-ready-cache-qualification.md) · [Worker qualification](../../admit-durable-dag-run-progression/artifacts/phase-f-idle-worker-qualification.md) |
| Ephemeral retention F10 | Merged in #39. `TerminalRetentionTests.ExpiredKey_CompetingStartsCreateOneReplacement_AndChangedInputStillConflicts` and the interleaving suites retain exact retirement and key-reuse coverage. Keep the eligibility index. The measured 80,000-entry expiry wave still holds the gate for about 64–71 ms in the candidate runs. Treat that as a burst limitation and reopen the design if an admission latency target requires it. [Retention measurements](../../../../tools/measure-ephemeral-retention/README.md) |
| Ephemeral interpreter F11 | Merged in #43. `StructuredFiberExecutionPublicTests.SelectedStraightLineStep_ExecutesThroughCompiledPlan` and the migration coverage show the compiled-only public path. The phase record classifies removed and ported tests. [Phase G coverage](phase-g/coverage.md) · [Qualification](phase-g/qualification.md) |
| Evidence F12 | The 34 required Section 8 criteria have an exact compiled test catalog and checkout-bound passing-result gate. The legacy source traits supply no acceptance credit. [Task 8.10 evidence](task-8-10-compiled-acceptance-map.md) |
| Product journeys F13 | Public DAG handles and the packed DAG journey merged in #27 and #47. Task 8.10 verifies the runtime journeys and packed companion, and Task 8.8 puts the companion in the solution. The real Kubernetes cases passed from the exact packages. Task 8.7 records verified admission across restart. The durable DAG progression closeout remains under its own change. [Companion qualification](../../../../eng/qualification/KubernetesCompanion/README.md) |
| Shared value fidelity F14 | Merged in #29. AC-328 selects active cases from the codec, durable start, ephemeral state and DAG inputs. The Init and last-good-state decisions are covered. Reusing verified state bytes left a 12.9% median slowdown in the measured 32-entry workload. The Windows preflight is distinct from formal Windows Server 2025 and Ubuntu 24.04 qualification. [Phase B qualification](../../enforce-lossless-workflow-values/artifacts/qualification.md) · [Prerelease notes](../../../../docs/prerelease-notes.md) |

## Section 8 evidence at the earlier companion checkpoint

The executable crosswalk at the companion checkpoint enumerates 517 sources and 1,923
declarations. Of these, 1,235 declarations are active and 688 declarations are compile-excluded.
Physical placement and historical trait labels cannot establish coverage.

At that checkpoint, Task 8.10 lacked compiled attribution to the 34 required identifiers.
The excluded files supplied legacy trait rows for AC-606 through AC-616 and JS-AC-001 through
JS-AC-013. Other identifiers had no source traits. Some older tags referred to replaced APIs
or unrelated behavior. Active
`DagFacadeTests`, `DagSchedulerTests`, `DagChildRecoveryTests`, provider restart scenarios
and the package journeys had exercises that were later connected to the exact catalog.
[Task ledger](../tasks.md)

## Follow-through

The candidate completes Phase C observation bounds with 64 atomic live slots per run,
host-local sharing, bounded expiry work and a typed public saturation result. Real PostgreSQL
and SQL Server tests exercised admission, renewal and the first usable wake. PostgreSQL met the
local working latency budget. SQL Server remains experimental and showed a long terminal tail.
[DAG observer qualification](../../bound-dag-observer-admission/artifacts/qualification.md)

The earlier integrated executable inventory contained 519 sources and 1,932 declarations. Of those,
1,244 were active and 688 were compile-excluded. The remediated guarantees above have named
evidence. Task 8.10 covers end-to-end criterion attribution, provider execution and the
packed consumer through the linked catalog.

## Native package qualification

The [hosted qualification](https://github.com/dekrevedko/Workflow-orca/actions/runs/46840943261)
passed on clean merged source `057ec062959c2a7f4703a3ae16138f821836abf1`. Windows Server
2025 and Ubuntu 24.04 each passed JIT (84 cases), trimmed (56) and AOT (56). All six
reports bind the same tree `a718261f36d1d4b7bf20e190700580e253a4fbd2`, the same 411 source
and 23 harness files, and the same 12 verified `0.0.0-phase0` package hashes. The aggregate
check passed. The workflow qualified candidate packages and did not publish a release.
