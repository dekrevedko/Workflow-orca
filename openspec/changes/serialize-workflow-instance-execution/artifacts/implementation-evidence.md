# Execution ownership implementation record

This is the earlier implementation snapshot. See the [completion record](completion.md) for the seven follow-up tasks, current evidence and remaining rollout limits.

## Baseline and review boundary

[PR #74](https://github.com/dekrevedko/Workflow-orca/pull/74) was still open during verification. The proposal used 4224315b. The implementation integrated 8c2cd992 via 271d53b0, then [065cf1f4](https://github.com/dekrevedko/Workflow-orca/commit/065cf1f4f0a59ade0851dccff13f4b2a289a7a42) via 08ca8e27. The latter merge changed qualification materials and retained the reviewed product contracts. All implementation is on a separate branch. No release or deployment is implied.

The [contract review](contract-review.md) records independent approval before the product edits. See [the requirement and test inventory](contract-amendment.md) and [synchronization record](sync-openspec-provenance-2026-12-19.md). The implementation keeps the package graph and public surface. It shares decision ordering across both engines. The ephemeral lane also owns local settlement pins, producer shutdown and the control turn during detached work. Durable advancement additionally requires an authoritative provider grant. Neither engine promises physical thread affinity.

## Distinguishing controls and review findings

| Path | Control and observed result | Check on the implementation |
|---|---|---|
| Core | The prior transition table rejected workflow timeout from pending cancellation. Removing only epoch comparison admits the older equal-version result. Dropping only a recovery wake strands unpublished work. | InstanceDecisionTests, LifecycleMachineTests, InstanceLaneBoundaryTests and InstanceOwnershipModelTests. The bounded schedules explored 1,217 states and 3,419 transitions, with 488 states and 956 transitions in the late-return variant. Model progress assumes fair scheduling, available storage and eventual required physical evidence. |
| Ephemeral | Eight of twelve initial ownership cases failed on 271d53b0. Four already passed. Independent review of 08ca8e27 found rollback after timer claim or retry wake, wait failure winning at the workflow deadline, a provisional shutdown fence queued as ordinary work and a same-instance routing cycle. All nine added controls failed before their fixes. | InstanceControlTests and OwnerBoundaryTests. Independent re-review approved the four fixes on bdfe2db3. The final suite adds capacity rollback, cross-instance routing and unrelated early cancellation. Step spans and logical counters are checked at publication while a body can still be active. |
| Durable control | The time-five control already passed. At six the old owner failed to elect workflow expiry. A separate clock and held capacity distinguish retry eligibility from physical admission. | DurableOwnerElectionTests and WorkflowDeadlineObservationTests. Blocked callbacks, remote rollback and token delivery use live bodies. Distinguish the elected result, actual return, capacity and observer time. |
| Authority | Two red checks on cfef3c1f showed that a late reservation could lose its wake through release and that a copied history could still acknowledge activity from the old incarnation. | InstanceOwnerTests rejects old activity, unstamped writes, stale governance and result writes, same-boot old epochs, expiry equality, wrong partition, rollback and dispatch substitution. The grant can authorize the same write only when current. A fresh reader consumes a wake only after assuming its duty. |
| Delivery | In a local packaged worker-loss trial, a dead worker's five-minute continuation claim prevented a later runnable child from reaching its three-minute deadline. A repeat showed a ready fiber with no reader, a live older claim and pending continuation records. The isolated discovery check failed before the fix. | e24fa2aa persists the reader wake in the continuation transaction and carries pending work across unrelated commands. The old claim retains its own disposition rules. The same control passed on InMemory, PostgreSQL and SQL Server. |
| Version eligibility | Independent review identified an unbound full host consuming the wake on inline delivery. The new test failed with an empty discovery result on bdfe2db3. | UnboundInlineDriveCannotConsumeRecoveryBehindAnOlderClaim now matches a direct event, observes the wake, completes under a compatible host and settles the original held claim independently. The reviewer approved the correction on 0804bdb4. |
| Worker limits | The first combined #126 run after adding independent wake recovery reached nine concurrent bodies with an eight-worker budget. | 1b697f11 shares the limit across the two sources. Five targeted runs passed. The extended schedule holds eight bodies through the first periodic scan so startup ordering cannot mask a second worker pool. |

### Why the controlled schedules changed

* Prior D02 and D03 contenders could prepare competing writes under the same live position. The fixtures now advance provider time to the first grant's expiry before preparing the successor. The stale transaction and opposite commit order remain under test. Process-death fixtures wait for database-observed expiry instead of assuming that twelve immediate wake attempts expire a thirty-second grant.
* A fake outbox once made a DAG coordinator a scheduler-only host. An independent recovery scan could register the wait on that host, bypassing the remote worker probe. Two such schedules hit their 120-second watchdogs. The split-host fixture now omits the scheduler's continuation service when it explicitly injects the fake outbox. Worker discovery, remote join, FIFO, renewal, mapping counts and receipt assertions remain enabled.
* D06 still requires no post-stop claim or body on the stopping host. A live recovery owner can defer the survivor's delivery. Each re-claim must have the same bytes and a consecutive attempt, every earlier disposition must be Retryable, exactly one Dispatched disposition must apply and the body must enter once. The separate claimed-drain test stages the first claim before advancing the clock through shutdown. It retains the original exact plus-one reclaim and same operation checks. The delivery pump runs immediately at startup and the independent scanner starts at the first five-second tick.
* Protected-step tests separate actual body return from late submission. A missing external lookup is an unsafe control. A separate live rollback case must retain the physical slot. The companion replay and deadline fixtures install their common deterministic provider clock before the first grant and on every reopened host. This corrects an unintended clock skew in five SQL Server cases without changing the expected event or deadline.
* An intermediate integration run failed #125 using an ephemeral assembly built before the span fix. Fresh builds and the blocked-deadline tests are the relevant evidence. A separate earlier run had five startup failures while containers were competing for resources. Integration qualification uses two xUnit worker threads and the original scenario assertions.

## Issue scope

Use the [original issue investigation](../../../../docs/releases/1.0.0-rc.2/claims/architecture-review.md) for historical causes. Keep #76's unpaced DAG contention and #77's two-host protected-ledger quarantine separate. The local invoice profile and the multi-process worker-kill scenario exercise different aspects of those reports. Neither alone recreates every original incident. #78's invalid UTF-16 handling is protected by FixedCodec_RejectsUnpairedSurrogatesWithoutCollapsingValidInputs. #79's oversized initial state is protected by PumpParksAnOversizedFirstCheckpointOnceAndKeepsTheStartBinding. Neither codec nor size limits follow from exclusive execution.

The targeted architecture reduces duplicate dispatch, lost wake, stale commit, capacity and terminal-election races. It cannot eliminate invalid definitions, serialization failures, unsupported inputs, external effect ambiguity or provider outages. The historical regression reports measure observed coverage and are not a count of defects eliminated by this design.

The historical sources are the [#76 and #77 workload run](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989369241) and the [#78 and #79 run](https://github.com/dekrevedko/Workflow-orca/actions/runs/50212222464). The [case index](issue-coverage.md) maps the later 54 reports to the actual passing test methods. The 138 integration cases passed both before and after the final test-only clock adjustments. In #129 an earlier run observed the wait before the other reader had registered it. The snapshot test now waits for that registration and still requires a coherent snapshot. The #126 check retains the same worker limit across a full recovery scan.

## Final product and independent checks

Product source is `ce21afe61a7f450fe3ee6df6e273140e59ed8507`. Later changes are tests and evidence. The [local results](qualification.json) give SHA-256 digests of the package files and raw result files. Do not sum separate runs as unique tests. The runbook covers [caller obligations and cutover](ownership-operations.md).

* DR-033 had a second admission boundary. A claimed group waiting behind recovery on the shared permit could start after stop. The independent reviewer's real hosted-service schedule observed entries [1, 2] instead of [1] on 9f9b7c46. The admission token now closes that wait. An already admitted body keeps its drain token. The new regression passed on ce21afe6, in eight repeats and in a 32-case group. The 15 D06 and lifecycle cases pass with the revised delivery and startup schedules.
* In the restore drill a recursive historical path expression matched no records on PowerShell 7.7. Enumerating the release directories first matched ten. Independent re-review through 896a490e approved the fix and confirmed that incomplete and mismatched inventories still fail.
* The old binary from `7f4363730b86954f3a40f0dc6701cb4ca341ddd2` actually wrote the isolated InMemory compatibility fixture. It removed proof while leaving the original holders. The new writer must present current authority even to reconfirm. The fixture passed with that condition. Deployments must exclude legacy writers at the store boundary. This fixture does not demonstrate mixed-version safety.

| Release configuration on .NET SDK 10.0.403 | Passed | Scope |
|---|---:|---|
| Core | 424 | Includes the bounded model and its failing mutations. A wall-clock delay in the initial fixture failed the repository guard. The fixture now uses the clock abstraction. |
| Ephemeral | 721 | Includes shutdown, physical lifetime, failure provenance and control ordering. |
| Durable | 346 | Includes deadline election, retry admission and recovery. |
| Hosting | 177 | 64 additional cases were not executed by this run. Explicit provider runs are separate. |
| Provider certification | 344 | Two cases were not executed in this run. Historical writer evidence is separate. |
| Acceptance | 44 | Development and provider acceptance checks in the acceptance project. |
| Integration | 138 | Two xUnit worker threads. 125 cases across 54 numbered reports and 13 other cases. |
| Contract, public API and repository guards | 41 | Selected synchronization, OpenSpec, accounting, normative contract, API and repository checks. |
| OpenSpec | 50 | `openspec validate --all --strict --no-interactive` passed. All four proposal artifacts exist. This says nothing about remaining implementation tasks. |

### Provider faults

* With a real row lock held, each relational provider rejected renewal without entering the mutation callback. At expiry a successor acquired the next epoch. The old owner could neither renew nor release it. The disposable cold promotion test fixed two checkpoint versions, admitted an earlier transfer, rejected one after cancellation and admitted the same operation after removing the intent and revision. Deadline equality rejected the next transfer. That test exercises the guarded storage primitive on all three providers, independently of full FIFO and resize semantics.
* SQL Server's first isolated deadlock repeat exposed a race between the client timeout and the deadlock detector. Cleanup could also mask the original error. The fixture now completes the competing command and first forces a harmless read-lock conversion cycle. The second cycle must select the actual provider as victim with SQL error 1205. The retry observes the committed row, advances its epoch exactly once and rejects the prior grant's release. The revised schedule passed three isolated runs and the full 12-case SQL Server timer group. No provider timeout or lock budget was relaxed.
* The native abort suites initially flagged the new authority table as unrelated after a successful retry. The pre-abort and restored frames are still exact. The successful workflow retry must seed one matching epoch-zero authority. A guarded governance retry may advance only the monotonic time floor of its canary. All three domains passed on each database.
* Earlier R03 runs passed 46 cases per database and R05 passed 17 per database. Explicit protected-step runs on 1b697f11 passed eight cases per database, including late submission and live rollback. The subsequent startup and stop changes mean these earlier runs cannot qualify the full final matrix. A returned body, an empty downstream lookup and a retired owner remain three different observations.

### Package and process probes

The isolated solution Release build succeeded with warnings treated as errors and zero warnings or errors. Local packing and the release package validator checked all twelve identities, hashes and source at ce21afe6. The scratch feed used the version label `1.0.0-rc.2` for the existing scripts. No package was published.

The Windows preflight published JIT, trimmed and Native AOT consumers. Respectively 84, 56 and 56 cases passed with the verified package DLLs. The harness checkout was 21021014 with unchanged product files. The outer command returned a failing status for an unqualified native host. These results do not qualify this platform for release.

Three packaged PostgreSQL 17.10 trials killed a separate process holding a scoped wait. The survivor resumed it and a replacement drained the remaining work. Observed crash-to-terminal times were 6.105, 7.929 and 5.623 seconds. The separate operator probe verified bounded roles, the restored poison identity and rotation to a fresh store incarnation on an isolated target. It did not admit production traffic.

### Unpaced invoice workload

The [historical harness](https://github.com/dekrevedko/Workflow-orca/tree/7ef9c7fc8802b05e97c1a8806e88d2eae158ff94/eng/qualification/BusinessWorkflows) was recovered from Git. Each consumer restored the same ten package hashes from the validated set. The original `audit.py` load check verified all seven periods with limits and observed peaks of 1, 1, 2, 4, 8, 16 and 1. Each run started four warmup invoices and then six groups of 32. No sustained-duration interval was required. Each had 49 expected retries.

| Path | Invoices | Published | Sum of measured periods | Largest period p95 |
|---|---:|---:|---:|---:|
| Ephemeral | 196 | 0 | 12.82 s | 347 ms |
| Durable | 196 | 196 | 630.11 s | 12,990 ms |
| DAG | 196 | 196 | 1,157.08 s | 19,013 ms |

The ephemeral run used the Windows harness. The two database runs replaced Testcontainers startup with an existing local connection to a colocated PostgreSQL 17.10 container. Both ran the .NET 10 Linux consumer with ephemeral 2 GiB tmpfs database storage. The invoice plan, retry inputs and audit logic were unchanged. These runs overlapped other checks. They establish completion for this load shape only. The elapsed times and the Durable recovery-period p95 ratio of 1.28 warrant an isolated comparison before drawing capacity conclusions. No comparative speedup, sustained throughput, persistence or zero-contention result is established.

## Rechecking the source

Use a clean checkout of this change with the repository SDK and Docker available. These are focused source checks. The package, process and platform probes above have their own prerequisites. Do not run fault injection against an application database.

```powershell
openspec validate --all --strict --no-interactive
dotnet build OrcaCore.slnx -c Release -warnaserror
dotnet test tests/OrcaCore.Core.Tests -c Release --no-build
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --no-build
dotnet test tests/OrcaCore.Engine.Durable.Tests -c Release --no-build
dotnet test tests/OrcaCore.Hosting.Tests -c Release --no-build
dotnet test tests/OrcaCore.ProviderCertification -c Release --no-build
dotnet test tests/OrcaCore.Acceptance.Tests -c Release --no-build
$filter = 'FullyQualifiedName~BlockedOwnerRenewal|FullyQualifiedName~CompetingStoresRejectExpiredExecutionAuthority|FullyQualifiedName~ReplacementRejectsStaleTimer|FullyQualifiedName~DeadlockVictimReloads|FullyQualifiedName~NativeAbortAfterStaging'
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --no-build --filter $filter
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --no-build --filter $filter
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --logger trx -- xUnit.MaxParallelThreads=2
```

In the integration TRX count only passed UnitTestResult rows. Group the method names by the digits following `Issue` and compare them with the [case index](issue-coverage.md). A name match alone cannot establish that the original incident was reproduced. The deferred cases marked Explicit require their own opt-in runs.

## Open work at the earlier snapshot

The [task list](../tasks.md) keeps implementation and qualification together. These rows preserve the work that was outstanding at this snapshot. The bounds in document 11 are initial targets.

| Task | Implemented and exercised | Outstanding evidence or work |
|---|---|---|
| 5.3 | Durable control election, token notification, expiry, recovery wake, bounded drain and exact physical receipts. Live, paused and killed schedules are sampled. | Complete the separate-process matrix for stalled and deadline-free work, forced takeover, lost acknowledgements, duplicate or substituted receipts and live late returns on the final source. |
| 5.4 | Provider-side guarded transfer, exact dispatch identity, cancellation and deadline checks, protected ambiguity and quarantine. | Exercise a live submitter for every listed report through takeover and race actual multi-pool FIFO promotion and resize in both orders against stop and deadline on both stores. The cold storage control deliberately uses opaque governance bytes. |
| 5.5 | The command path carries the grant explicitly. Workflow writes, governance positions and per-attempt delivery dispositions have separate guards. | Finish an independent inventory of maintenance and reconciliation writers and prove equivalent coverage before removing any remaining compatibility paths. |
| 6.1 | Worker-loss probe, real row locks, native aborts and transaction retries, earlier process-death schedules. | Inject process loss on both sides of each dispatch, external submission, append, receipt, publication and acknowledgement. Resume the stale process and observe every rejection on both stores. |
| 6.2 | Combined unit, contract, integration, live cancellation, provider fault and package preflights above. | Complete all provider and explicit concurrency suites together on the final source and repeat native qualification on a supported host. Keep unsupported platform results separate. |
| 6.3 | Identical product packages across worker loss and the three invoice profiles. | Run an isolated before-and-after comparison including idle population, hot keys, renewal load, cancellation delays, unrelated-key latency, queue fairness and long histories on persistent storage. |
| 6.4 | Runbook and isolated PostgreSQL restore with a fresh incarnation. | Rehearse writer exclusion, full drain, external reconciliation, readmission and rollback on the deployment topology. Qualify applicable provider procedures and obtain independent release review. |

Keep the change active. No in-place migration, rolling writer upgrade, SQL Server support promotion, RC approval or archive is authorized by these results.
