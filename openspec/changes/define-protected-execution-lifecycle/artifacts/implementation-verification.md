# Protected execution verification before RC

The runtime now decides whether it can release a lease from the recorded history of the protected work. A successful retry cannot clear an earlier unresolved effect. A workflow owner can change without changing that decision.

The [operator guide](../../../../docs/developers/protected-execution.md) covers evidence readers, diagnosis, confirmation and the writer protocol 2 cutover. The [original report and verification plan](verification.md) describe the predecessor. This report records local Release builds with .NET SDK 10.0.403, runtime 10.0.14, disposable PostgreSQL and SQL Server databases, and the shared InMemory provider. SQL Server remains experimental. No RC endurance run, package qualification or issue closure is implied.

## Findings by report

| Report | What distinguished the defect | Candidate observation |
| --- | --- | --- |
| [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) | Worker placement changed the outcome of an otherwise identical retry. Ten of twelve initial effect and rejection probes failed. | The [retry cases](../../../../tests/OrcaCore.Integration.Tests/RealWorld/ProtectedTransactionTests.Evidence.cs) preserve the operation, token and ticket generations. A trusted SQL rollback releases on the original and replacement workers, with immediate and delayed retries. Reply loss or an escaped send remains uncertain even after one correct business receipt. The original application still needs evidence to drain unattended. |
| [#128](https://github.com/dekrevedko/Workflow-orca/issues/128) | Two typed failure controls, a replacement control and the #138 control passed before the change. A bare rejection and a rejection after submission can have the same exception. | The [failure controls](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/LeaseFailureBoundaryTests.cs) distinguish unproven errors from trusted pre-effect rejection. The latter waits for both units to be released before exposing failure. A replacement finishes the elected failure without repeating the step. |
| [#138](https://github.com/dekrevedko/Workflow-orca/issues/138) | Successful parent entry after ordinary release already passed on the predecessor. | The [posting tests](../../../../tests/OrcaCore.Integration.Tests/RealWorld/ProtectedTransactionTests.cs) also exercise lost replies, timeout, quarantine and replacement. A parent may proceed after committed detachment. The original lease still owns the protected capacity until confirmation. |
| [#139](https://github.com/dekrevedko/Workflow-orca/issues/139) | All three initial [predicate cases](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/ProtectedPredicateTests.cs) failed under a PostgreSQL governance lock. The root already had a completion timestamp. The branch and item lacked the required release evidence. | Six cases exercise root, branch, item, competing deadlines and an extended pre-write outage. No business step enters. An elected root failure survives a later deadline. A deadline can still win against a local branch and suppress its merge. After the fast attempts are exhausted, replacement workers recover from the retained low-rate wake. |

### One immediate retry with a change of worker

These are two independent, synthetic PostgreSQL runs of the same injected transaction abort. Each operation is stable within its run. Each ticket is shown with its generation. Versions refer to a single workflow stream.

~~~text
Predecessor
Retry v6 operation 0:30FDAEA09C60A8C9742045F7EDA807252D3E67A93F279C0986D47C0A5FAE0D59:instruction:root/1/lease/0:Step:0
  token lease-AEAE580A5BE0E6E919C6C51A573C7C67D722B481024CB97676586B0E366E3978 phase Held
  tickets 01a29527c31172c1b9d76fb3b89b5f20/1,01a29527c311790b90064e96bdf568a9/1
Final v11
  workers abc60390-b360-463d-8ce1-2b661bb6835a f49d9645-f546-4a5b-a7d3-eafb5e24f15a phase Quarantined

Candidate
Retry v6 operation 0:50A87BFCC52FF52EDC3743EB5776554C1150103EE8545877120B2E5BC14C7490:instruction:root/1/lease/0:Step:0
  token lease-38A6BFC99AEAB08546AD3669CDEAB7BF2422C9D2AA18D03A98854F169259557E phase Held
  tickets 01a295b2f3b57b559b8c56e9958b16fd/1,01a295b2f3b57d49bc6c50eaa20660d7/1
Final v13
  workers 94ae58b0-f495-454c-98f4-5070ba6b64a8 5f750589-1ec8-4a6e-be31-fdb58e52b68a phase Released
~~~

## The three posting workloads

Run the class with `ORCACORE_RUN_KNOWN_GAPS=1` to include the preserved control. The default regression selection below omits only that named workload from this class. The [controlled evidence store](../../../../tests/OrcaCore.Integration.Tests/ProtectedEvidenceStore.cs) records the actual boundary outcome independently of the workflow exception.

| Configuration | Observed outcome |
| --- | --- |
| Original unassisted application, `LongProtectedTransactionsUnderThreeWorkerLoadReconcileBothPoolsAndEveryAccount` | **Failed.** The final run stopped at 29 receipts with three queued requests per pool. An earlier run stopped at 25 receipts with seven queued per pool. In both runs four quarantines retained two tickets each, reserving 4/4 units in each pool. A bare exception supplies no trustworthy rollback evidence. Keep #77 open for this application path. |
| Trusted rollback evidence, `AttestedRollbacksDrainAllFourProtectedPostingWavesWithoutConfirmation` | Four waves of 16. All 64 receipts, unique operations, unique tokens and eight account balances matched. All eight aborted postings released without a confirmation. |
| Operator-assisted recovery, `VerifiedStopRecoveryDrainsAllFourProtectedPostingWaves` | Same complete business output. The eight confirmed tokens exactly matched the aborted postings. Confirmation followed physical settlement. |

The two successful workloads check that every invocation has settled and every queue and reservation has drained. The eight affected workflows retain the expected release phase and confirmation presence. A pool can promote another request immediately on release, so the exact original ticket group matters during intermediate checks.

## Recovery and composition

| Acceptance | Evidence |
| --- | --- |
| AC-671 | [Evidence tests](../../../../tests/OrcaCore.ProviderCertification/ProtectedEffectEvidenceTests.cs) cover issuer and correlation checks, accepted external work, terminal validation, recovery and unavailable evidence. Live retry and cancellation cases use three-host or two-host PostgreSQL fixtures. |
| AC-672 and AC-673 | The [settlement schedules](../../../../tests/OrcaCore.ProviderCertification/ResourceSettlementCertification.Disposition.cs) exercise both confirmation orders, rejection of a live scope, stale owners, a forged same-version release, unreadable discovery rows and interrupted publication. [Barrier cases](../../../../tests/OrcaCore.ProviderCertification/DurableResourceLeaseBarrierCertificationTests.cs) verify that a successor keeps its newer ticket after a lost release reply. |
| AC-674 | [Composition tests](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/ProtectedCompositionTests.cs) cover both join policies, reverse completion, duplicate waits, dependent acquisitions and rollover. [Recovery cases](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/ProtectedCompositionRecoveryTests.cs) prove that a blocked item still occupies its slot, an independent item can free its own slot and the DAG keeps its node charged through terminal join and notice redelivery. |
| AC-675 | [Authority tests](../../../../tests/OrcaCore.Engine.Durable.Tests/Driver/ProtectedSettlementAuthorityTests.cs) exercise stale repair attempts, retained elections, bounded checks, independent duty ages and missing or damaged checkpoint bindings. A diagnostic read resamples up to three times after a concurrent commit. Persistent disagreement yields no trusted snapshot. Restore the matching authority and checkpoint together. |

The compatibility checks reject old writer protocols and exercise authority rotation on both sides of receipt acceptance. The relational cases use real provider transactions with controlled state changes. They do not simulate a full physical backup, restore or rolling downgrade.

## Independent review

Three reviewers checked the canonical synchronization before implementation. The [provenance record](sync-openspec-provenance-2026-12-20.md) covers the five requirements across three capabilities. The numbered contracts and the public API baselines retain their predecessor evidence.

Implementation review covered effect identity, blocked recovery, composition, provider fencing and diagnostics. Corrections included checking the store on first use, matching the accepted receipt during repair, retaining a wake on interrupted close and verifying the checkpoint again before maintenance releases a ticket. Review also caught a missing independent checkpoint record. Both takeover and diagnostics now reject it. Synthetic legacy fixtures retain a valid outer record when the intended fault is inside the envelope. Deliberate substitution cases retain the stale record.

## Reproduction and results

Implementation reviews covered trees `d55f476f` and `583697b8`, committed as `59e31e1d` and `62bafbc2`. The following rows report separate selections, which can overlap. The Ephemeral suite ran during implementation. Subsequent runtime changes affected only Durable.

| Selection | Result |
| --- | --- |
| Durable engine | 399 passed |
| Ephemeral engine | 739 passed |
| InMemory resource, ownership, governance, recovery and barrier checks | 188 passed |
| PostgreSQL provider | 104 passed |
| SQL Server provider | 105 passed |
| PostgreSQL integration | 70 passed. The bare workload was run separately. |
| Hosting | 27 ordinary checks plus 30 explicit cases passed. Per database, three confirmation races, eight late-step cases, two missing-obligation restarts and two activity-loss cases passed. |
| OpenSpec corpus, synchronization, API baselines and package sources | 30 passed. All 12 package source hashes matched. |

An earlier concurrent SQL Server run hit an application lock timeout in worker selection and a cancellation during physical-return observation. Both cases passed in the wider rerun without increasing a timeout. The worker selection test also passed on its own. Run these Release checks from the repository root with Docker available. Running database projects sequentially reduces load on the local Docker host.

~~~powershell
$provider = 'FullyQualifiedName~GovernanceLiveTests|FullyQualifiedName~ResourceConfirmationLiveTests|FullyQualifiedName~ResourceOwnershipTests|FullyQualifiedName~ResourceSettlementTests|FullyQualifiedName~WorkerSelectionTests|FullyQualifiedName~InitializationFaultTests|FullyQualifiedName~ResourceManagementTests|FullyQualifiedName~ResourceConfirmationTests'
$integration = 'FullyQualifiedName~ProtectedPredicateTests|FullyQualifiedName~WaitTimeoutBeforeAnyProtectedStep|FullyQualifiedName~ParallelWaitTimeoutReleases|FullyQualifiedName~LeaseCancellationTests|FullyQualifiedName~LeaseFailureBoundaryTests|FullyQualifiedName~ProtectedComposition|FullyQualifiedName~ResourceLeaseRecoveryTests|FullyQualifiedName~LoadingBaysStayUsableWithTwoWorkers|(FullyQualifiedName~ProtectedTransactionTests&FullyQualifiedName!~LongProtectedTransactionsUnderThreeWorkerLoad)'
dotnet test tests/OrcaCore.Engine.Durable.Tests -c Release
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.ProviderCertification -c Release --filter '(FullyQualifiedName~InMemoryResource|FullyQualifiedName~InMemoryGovernance|FullyQualifiedName~InMemoryInstanceOwner|FullyQualifiedName~ProtectedEffectEvidenceTests|FullyQualifiedName~ScopedLeaseLoopTests|FullyQualifiedName~WorkerSelectionTests)&FullyQualifiedName!~MeasureConcurrentResizeBurst|FullyQualifiedName~DurableResourceLeaseBarrierCertificationTests|FullyQualifiedName~DurableResourceGrantRaceCertification'
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter $provider
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter $provider
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter $integration
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --filter 'FullyQualifiedName~OpenSpecCorpusGuards|(Disposition=Infrastructure&FullyQualifiedName~Canonical)|FullyQualifiedName~EveryTargetAssembly_MatchesTheApprovedExactPublicApiBaseline|FullyQualifiedName~EveryManifestPackage_MatchesTheApprovedSourceRecord'
dotnet test tests/OrcaCore.Hosting.Tests -c Release --filter 'FullyQualifiedName~GovernanceRecoveryTests|FullyQualifiedName~ResourceGovernanceHostedPacingTests|FullyQualifiedName~PublicSurfaceBoundaryTests'
$hosting = "tests/OrcaCore.Hosting.Tests/bin/Release/net10.0/OrcaCore.Hosting.Tests.dll"
foreach ($db in "PostgreSql", "SqlServer") {
    dotnet $hosting -explicit only -method "OrcaCore.Hosting.Tests.LeaseConfirmationRaceTests.${db}ProcessRestart" -failSkips
    foreach ($scenario in "LateProtectedStep", "MissingObligationRestart", "LostActivity") {
        dotnet $hosting -explicit only -method "OrcaCore.Hosting.Tests.ProtectedStepLeaseRecoveryTests.$db$scenario" -failSkips
    }
}
~~~

To reproduce the separate bare failure run the following in a fresh PowerShell session.

~~~powershell
$env:ORCACORE_RUN_KNOWN_GAPS = '1'
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter 'FullyQualifiedName~LongProtectedTransactionsUnderThreeWorkerLoad'
~~~

The [TLA+ model](../../../../verification/tla/lease-dispatch/protected-lifecycle/README.md) matched all 20 expected results. The three normal searches each visited 1,875 distinct states. Nine unsafe mutations, two progress counterexamples and six reachability witnesses distinguish safety from conditional progress. These are finite model results.

[ConfirmationProperties](../../../../verification/engines/ConfirmationProperties/README.md) ran 500 FsCheck histories at each seed pair `12345,67891` and `971,31729`. The negative control detected a changed generation and shrank the history. Strict Coyote explored 100 fair paths with both callers winning (68 and 32) and no reported bug. These checks cover confirmation and ticket conservation. Native database tests separately cover committed recovery.

### Bounded invoice replay

The sample was removed from the current checkout. The [replay utility](../../../../verification/protected-lifecycle/replay_invoice.py) reconstructs its five source files from [76fa666d](https://github.com/dekrevedko/Workflow-orca/commit/76fa666dd80801afac6cfce0fce7ffb1ebf63988) and builds against the current projects. It shares one DAG identity and one receipt observer between two hosts in one process, registers the posted-event writer and invokes the original four-batch DAG path. Use a new directory outside the checkout, with that historical commit available locally.

~~~powershell
$pilot = Join-Path $env:TEMP ("invoice-" + [guid]::NewGuid().ToString("N"))
python verification/protected-lifecycle/replay_invoice.py $pilot
dotnet run --project $pilot -c Release
~~~

All 16 invoices completed across four batches using PostgreSQL 17.10, two ledger units, eight concurrent DAG nodes and four execution paths. The final ledger had zero reservations and zero queued requests. This is a bounded replay. The historical standalone project reported NuGet warning NU1903 for transitive SSH.NET 2025.1.0. Its dependencies are confined to the replay directory.
