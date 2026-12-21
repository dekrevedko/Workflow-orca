# Durable worker verification

The branch at `9f06dbd4` implements both [bounded continuation grouping](../../bound-durable-continuation-grouping/proposal.md) and [host policy](../proposal.md). See the [operator guide](../../../../docs/developers/durable-worker.md) for defaults and cutover, the [inventory](inventory.md) for the parameter audit and the [measurements](../../bound-durable-continuation-grouping/artifacts/performance.md) for costs. Neither a package publication nor an RC or endurance qualification is claimed.

## Source and review

| Revision | Reviewed change |
| --- | --- |
| `3cd3902e` | [Canonical adoption](sync-openspec-provenance-2026-12-21.md) across four capabilities. Eleven additions and 35 scenarios. |
| `f8ef86cf` | Worker and grouping limits, duplicate checks and claim budget. |
| `32a9116c` | [Selection and expiry](../../bound-durable-continuation-grouping/artifacts/provider-results.md) in three providers. |
| `454f60ae` | [Scheduler, stale attempts, protected settlement and interruption](../../bound-durable-continuation-grouping/artifacts/scheduler-results.md). |
| `0a8bab2a` | Validated registration, shared defaults, retry calculation and startup consistency. |
| `9f06dbd4` | Effective consumers, provider-clock retry decisions, host-specific diagnostics, bounded admissions and recovery. |

Independent reviews preceded each checkpoint. Reviewers rejected the first effective implementation because a scoped acquisition could commit two commands with a one-command budget, and a pending inbox selection could start work after shutdown. Both failures were reproduced. A bounded acquisition now leaves a recoverable wake. A subsequent visit can record a queued waiter or resume the grant. Inbox selection and admission stop immediately while entered commits use the drain token. Three reviewers approved the revised implementation.

## Tests against the runtime checkpoint

Local Release builds used .NET SDK 10.0.403 on Windows with `DOTNET_PROCESSOR_COUNT=3`. The database tests used Testcontainers with PostgreSQL 17 Alpine and SQL Server 2022. Counts overlap where filters select multiple aspects of a scenario. They must not be summed into a single suite count.

| Scope | Result | What the assertions cover |
| --- | --- | --- |
| Durable engine | 417 passed | Includes version-binding read failure, exact per-attempt poison after a fallback release and rejection of a structurally invalid provider response before decoding. |
| Shared provider certification | 487 passed, two explicit entries outside normal execution | InMemory on a common store, grouped and fallback admission, expiry, retry, cancellation, recovery and operational statistics. |
| Regular hosting | 212 passed | Includes controlled clocks and hosted lifecycle. The runner listed another 64 cases outside ordinary execution. |
| Opt-in hosting | 58 of 58 passed in two batches | 20 DAG child cases, eight Durable step outcomes, six confirmation races and 24 protected lease recovery cases. The other six entries are child methods called by controllers. |
| Selected application integrations | 53 passed | 20 policy and 15 grouping registration cases, three hosted #126 cases, one two-worker loading-bay case and 14 protected transaction cases. |
| Relational resource regressions | 64 passed on each database | Exact attempt recovery, multi-pool admission, management, confirmation, settlement, two process-death cases and a rival's subsequent progress. |
| Provider burst | One explicit six-host resize exercise passed per store | Separate from scheduler measurements. |
| Developer safeguards | 22 passed | Corpus history, canonical synchronization, approved public API, documentation inputs and sample ownership. |
| Documentation site | 551 pages checked | DocFX 2.82.0 with warnings as errors, search output and internal link verification. |
| Application examples | 24 completed | The in-process `--real-world` suite. Workflows whose example outcome is waiting or terminated retain those outcomes. |
| External consumer | Both registration helpers compiled and ran | No project references or implicit imports. Registration repeated twice per example. |

The [operating policy tests](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/DurableHostPolicyRegistrationTests.cs) exercise invalid and conflicting values before mutation. Both [registration helpers](../../../../docs/developers/durable-worker.md#register-a-worker) were compiled from the guide text as independent files in a separate .NET 10 project using locally packed `OrcaCore.Durable.Hosting` and `OrcaCore.Providers.InMemory` at `0.0.0-local.9f06dbd4`, plus `Microsoft.Extensions.DependencyInjection` 10.0.9. Restore used a fresh package directory and the local feed and package cache as sources. Each of the seven OrcaCore packages matched its restored SHA-512 and archive bytes. Its DLL matched the Release build, consumer output and API documentation input by content.

The explicit `MeasureConcurrentResizeBurst` case ran separately on all three stores. The other explicit shared-provider case, `ActualOldReaderAndWriter`, requires a pinned historical R03 build and was outside this run. The [mixed-worker experiment](../../bound-durable-continuation-grouping/artifacts/scheduler-results.md) used the preceding and current continuation readers instead. It found overlapping SQL Server claims in two of six cases with an older reader second and one missing target. Both old and new workers must satisfy the rollout checks before any overlap.

## Coverage by contract

- **AC-682–686.** [Provider checks](../../bound-durable-continuation-grouping/artifacts/provider-results.md), [pump and process interruption](../../bound-durable-continuation-grouping/artifacts/scheduler-results.md) and [raw measurements](../../bound-durable-continuation-grouping/artifacts/performance.md) separate eligibility, throughput and settlement. A reduction in claims can coexist with worse results for one hot key. The SQL Server 96-start test failed on the baseline and both candidate configurations. Keep that capacity point unqualified.
- **AC-687–688.** [Hosted timing](../../../../tests/OrcaCore.Hosting.Tests/HostedPolicyTimingTests.cs) and [inbox admission](../../../../tests/OrcaCore.ProviderCertification/InboxAdmissionTests.cs) exercise scan cadence, lane pacing, failure backoff, stop order, pending lookups, entered commits, bodies and same-key contention. The five-second scan used to ignore an override. Disabling supplemental claims does not disable renewal or fencing.
- **AC-689.** [Budget tests](../../../../tests/OrcaCore.ProviderCertification/DurableWorkerBudgetTests.cs) cover 1, 24, 32 and 64 commands, time spent reading provider state, admission of an already scheduled step, both acquisition outcomes and protected recovery. The port of `BudgetExhaustedBeforeFirstCommand_KeepsContinuationRetryable` preserves the wake without poison.
- **AC-690.** [Retry certification](../../../../tests/OrcaCore.ProviderCertification/ContinuationPolicyCertification.cs) changes hosts with clocks one hour ahead and behind the provider. Verify the persisted 3, 6, 12, 24, 48 and repeated 60 second delays, inclusive eligibility and threshold changes in memory. Both databases passed the five-attempt replacement case in their broad runs and again with a dedicated filter on the final runtime. The [no-successor test](../../../../tests/OrcaCore.ProviderCertification/ContinuationNoSuccessorTests.cs) exercises a resumed parallel branch. The original wake may be reclaimed early. It cannot run early, and a failure fact without a successor cannot consume its only wake. Both ports run without enabling the retired driver fixture.
- **AC-691.** [Lane certification](../../../../tests/OrcaCore.ProviderCertification/HostedLanePolicyCertification.cs) uses actual hosted dispatch roles and checks fallback and grouping independently. New leases at 1,201, 2,302 and 3,403 ms and a 503 ms replacement are checked across expiry. The replacement clients use controlled store time after stopping the loops. Separate process tests exercise actual termination. InMemory offers same-store replacement only.
- **AC-692.** A one-minute observation of two-minute inactivity previously made the subsequent three-minute observation count a stuck instance. Host statistics now use their own cutoff and retain the operator flags. [DAG statistics](../../../../tests/OrcaCore.ProviderCertification/DagPressureCertification.cs) check independent counts too. An operational-store wrapper that hides the scoped capability falls back to retained flags.

## Matched worker settings

The [15 raw samples](worker-samples.csv) use the implementations in `9f06dbd4`. Each provider ran a default warmup, then default, tuned, tuned and default in one process with a fresh schema or store per sample. The table gives the mean of two measured runs per profile. The PostgreSQL and SQL Server processes overlapped. These short runs compare two profiles together. They cannot isolate the effect of one setting or establish a latency guarantee.

The tuned worker used 250 ms continuation and timer scans, a 10 s drain, continuation batch 20, continuation lease 90 s, timer lease two minutes, 24 commands per segment and a four-row read limit. Both profiles kept W = 8, K = 3 and E = 4.

| Store | Profile | Claims | Redeliveries | CPU ms | MB | Max due ms | Max age ms | Signal ms | Cancelled ms | Drain ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| InMemory | default | 10.00 | 4.00 | 382.81 | 3.52 | 9.58 | 1505.19 | 0.50 | 996.40 | 126.19 |
| InMemory | tuned | 16.00 | 3.00 | 414.06 | 3.56 | 134.41 | 379.45 | 0.36 | 246.88 | 126.36 |
| PostgreSQL | default | 11.00 | 1.00 | 812.50 | 11.46 | 1068.93 | 995.58 | 19.91 | 916.70 | 150.78 |
| PostgreSQL | tuned | 14.00 | 0.50 | 781.25 | 11.73 | 301.75 | 250.58 | 22.28 | 127.66 | 151.92 |
| SQL Server | default | 14.00 | 7.00 | 1195.31 | 145.35 | 4639.05 | 4800.07 | 233.25 | 1166.30 | 1263.49 |
| SQL Server | tuned | 23.50 | 24.50 | 1046.88 | 190.47 | 5068.73 | 6971.82 | 173.33 | 2455.95 | 544.76 |

Use the [load fixture](../../../../eng/qualification/ContinuationScheduling/Load.cs) as a starting point in a disposable provider certification build. The stock fixture lacks the control barriers and the [group-aware meter](../../bound-durable-continuation-grouping/artifacts/performance.md#repeating-the-comparison). The instrumented run used the following procedure.

1. Register a single worker with the selected provider and a forwarding outbox meter that advertises grouping only when supported. Submit four workflows together with inputs 0 through 3. Each has a one-second delay and a step blocked at entry. For each sample record the longest delay from an eligible timer's stored due time to physical step entry. Separately record the oldest observed continuation signal at claim receipt. Signal age can include time spent ineligible.
2. With all four inside the step, request cancellation of input 0 through its handle. Time the API response, delivery of the step cancellation token and observation of terminal cancellation from the same start. Check for terminal status every 20 ms. The three peers remain blocked.
3. Start host shutdown. Require the stop to remain pending for 120 ms, then release the three peers. Measure the entire stop including that hold. Record continuation claim calls, attempts above one, process CPU and managed allocations from host startup through shutdown. The CSV keeps request acknowledgement separate from token delivery, which can happen first. The meter requires a budget on every continuation read, tagged results and a successful disposition for every tracked attempt.
4. After the measurement, drive available successor records on the same store through the one-shot pump. Check one physical entry per workflow, one terminal fact each, one cancellation and outputs 1, 2 and 3. The CSV separates later deliveries from attempts during the measured window. Draining entered steps can leave finalization to a subsequent visit.

All 60 workflows entered once. The worker settled 250 measured deliveries. One-shot checks observed another 140 deliveries and verified the terminal results. On PostgreSQL the tuned profile traded three additional claim calls on average for shorter timer waits and earlier observed cancellation. SQL Server saw more redeliveries and longer waits for terminal cancellation despite faster token delivery. Keep the defaults until a representative workload justifies a change. SQL Server drain times also varied considerably, from 600 to 1,927 ms for the two measured default runs.

## Reading the database results

The broad relational runs began during implementation on top of `0a8bab2a`, with candidate manifest SHA-256 `aa594b12722519061128d0756e4e87970a0453a13823719765647964f75d2295`. The focused repeats used the runtime in `9f06dbd4` with the fixture changes in this checkpoint. Each original failure was matched by full test name and arguments to its passing repeat. Only the focused repeats qualify those cases at the revised source.

| Database | Broad run | Explicit entries outside ordinary execution | Focused repeats |
| --- | --- | --- | --- |
| PostgreSQL | 453 passed, four failed | Four worker methods and one resize exercise | 64 resource cases, six lane, process and promotion cases, 27 selection and recovery cases |
| SQL Server | 463 passed, four failed | Four worker methods and one resize exercise | 64 resource cases, 14 lane, grant, process and promotion cases, 15 selection and recovery cases |

- The process-loss test drove a promoted rival once and required immediate completion. A bounded visit could leave it running after the physical return. [ProtectedLeaseVisits](../../../../tests/OrcaCore.ProviderCertification/ProtectedLeaseVisits.cs) now requires a new pending wake for every additional visit after a yield. Both deadline outcomes passed on each database. The reserved-grant recovery test uses the same check and keeps its original terminal, ticket and history assertions.
- The [promotion probe](../../../../tests/OrcaCore.ProviderCertification/PromotionRecoveryCertification.cs) intentionally wraps the outbox without grouping. A released sibling can be claimed again. The old probe required exactly one lifetime claim. The revised probe checks every attempt from one through the final dispatch, matching payloads, one successful conditional release per earlier attempt and one final successful dispatch. Both cold promotion and competing notification cases passed on both databases. The PostgreSQL activity-session regression also passed.
- The grouped SQL Server lane case reached its 45-second discovery watchdog once. Both lane modes passed in three consecutive fresh database runs before diagnostic changes. The fixture now observes the continuation interval before stopping, reports the first logged service exception and includes the observed reads and periods on timeout. The 45-second deadline is unchanged. Both modes passed with these checks on every store. The original timeout has no confirmed cause and may recur.
- InMemory initially failed 26 settlement and confirmation cases after enforcing the one-command limit. A queue response could retain a pending checkpoint indefinitely. The driver now emits a successor and records queue membership in the next eligible segment. Both grouped and single-record wakes preserve the obligation. The completed provider suite includes those 26 cases.
- A declaration or a local pass cannot close [#126](https://github.com/dekrevedko/Workflow-orca/issues/126). Verify merged behavior first. A genuinely unknown external bank outcome still requires reconciliation. No retry or grouping setting supplies evidence that a third-party operation stopped.

## Reproduction

Use a Docker host for the relational cases. Run from the repository root with the pinned SDK and restored solution.

```powershell
$env:DOTNET_PROCESSOR_COUNT = '3'
dotnet test tests/OrcaCore.Engine.Durable.Tests -c Release
dotnet test tests/OrcaCore.ProviderCertification -c Release
dotnet test tests/OrcaCore.Hosting.Tests -c Release
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter 'FullyQualifiedName~HostedPolicyTests|FullyQualifiedName~ContinuationGroupingRegistrationTests|FullyQualifiedName~DurableHostPolicyRegistrationTests|FullyQualifiedName~LoadingBaysStayUsableWithTwoWorkers|FullyQualifiedName~ProtectedFanoutJoinsTwelve|FullyQualifiedName~AttestedRollbacks|FullyQualifiedName~OfflineBankCommitOrder|FullyQualifiedName~VerifiedStopRecovery|FullyQualifiedName~Issue77_RetryDisposition'
dotnet run --project samples/OrcaCore.Examples -c Release -- --real-world
openspec validate --all --strict
```

For a focused repeat, pass the following filter to either relational project's `dotnet test` command.

```text
FullyQualifiedName~ResourceGrant_Recovery|FullyQualifiedName~ResourceSettlement_ProcessDeath|FullyQualifiedName~ResourceConfirmation_Protocol|FullyQualifiedName~ResourceManagement_Protocol|FullyQualifiedName~ResourceSettlement_Protocol|FullyQualifiedName~ProtectedDisposition_RequiresExactAuthorityAndRecovery|FullyQualifiedName~ResourceAdmission_MultiPool
```

To repeat the lane and failure checks, use `FullyQualifiedName~LanePolicyTests|FullyQualifiedName~ResourceSettlement_ProcessDeath|FullyQualifiedName~PromotionRecoveryTests` and add `|FullyQualifiedName~ResourceGrant_Recovery` on SQL Server. Run `FullyQualifiedName~ReplacementUsesTheRecordedDueTime` separately for AC-690. This executed one case per database on the revised runtime. Both passed. For selection and recovery use the following filter.

```text
FullyQualifiedName~StartOrDeliverInbox|FullyQualifiedName~OperationalPressure|FullyQualifiedName~OperationalStatisticsAndMaintenance|FullyQualifiedName~GroupedContinuations_|FullyQualifiedName~ContinuationClaims_|FullyQualifiedName~ContinuationLease_|FullyQualifiedName~GroupedRecoveryTests|FullyQualifiedName~LanePolicyTests|FullyQualifiedName~DagPressureTests|FullyQualifiedName~ReplacementRejectsStaleTimerAndContinuationDisposition
```

Run the explicit hosting controllers with the xUnit v3 runner. The controllers invoke their child methods with the required per-test environment. A child entry point invoked in isolation does not qualify the scenario.

```powershell
$app = 'tests/OrcaCore.Hosting.Tests/bin/Release/net10.0/OrcaCore.Hosting.Tests.dll'
dotnet $app -explicit only -parallel none -class OrcaCore.Hosting.Tests.DagChildRecoveryTests
dotnet $app -explicit only -parallel none -class OrcaCore.Hosting.Tests.DurableStepOutcomeTests -class OrcaCore.Hosting.Tests.LeaseConfirmationRaceTests -class OrcaCore.Hosting.Tests.ProtectedStepLeaseRecoveryTests
```

After building the three provider test projects, run the explicit resize exercise separately.

```powershell
foreach ($project in 'OrcaCore.ProviderCertification', 'OrcaCore.Providers.PostgreSql.Tests', 'OrcaCore.Providers.SqlServer.Tests') {
    dotnet "tests/$project/bin/Release/net10.0/$project.dll" -explicit only -method '*.MeasureConcurrentResizeBurst'
}
```
