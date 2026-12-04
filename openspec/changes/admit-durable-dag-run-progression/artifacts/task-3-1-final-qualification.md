# Task 3.1 durable DAG qualification

The tested checkout is local integration commit
`abc8d42094ffe829a1cd69e13148f86b546d6812`, tree
`61de7d1543686c077ba6fe2aeee1d0668424f309`. It combines the reviewed
follow-through based on master `a9f0a25e` and the child-start cancellation
evidence from PR #44. The local merge has no production source delta from its
first parent. The [source closeout](task-2-1-2-3-source-closeout.md) and
[November approval inventory](task-2-4-3-1-source-evidence-closeout-2026-11-15.md)
retain the earlier approval objects and describe the scope credited at each
checkpoint.

## Compiled qualification

The [Section 8.10 catalog](../../reshape-developer-facing-interfaces/artifacts/task-8-10-compiled-acceptance-map.md)
maps all 34 acceptance criteria to 53 named scenario entries and records 94
passed compiled rows at its qualification checkpoint. The
[Section 8.4 and 8.5 closeout](../../reshape-developer-facing-interfaces/artifacts/task-8-4-8-5-compiled-closeout.md)
binds the child protocol and progression to the shipped Hosting assemblies.
The package journey restores the 12 phase-0 packages through
`PackageReference` and executes the public typed dependent-output and
cancelled-child paths. The companion package consumer verifies stale and
nonterminal reports and trusted stop confirmation. The real companion
probe used Docker Desktop Kubernetes and PostgreSQL.

| Scenario | Compiled or model evidence |
| --- | --- |
| DG-P01 | `DagStreamIdentitySliceGuards` pins the typed identity and codec surface. Shared `CrossAggregateIdentityAsync` rejects workflow/DAG identity overlap and mixed or wrong-stream effects. |
| DG-P02 | Shared `CreationAndReplayAsync` and the shipped public facade certification exercise exact reattachment and conflicts for changed binding, graph and input. |
| DG-P03 | Shared `FencedAppendAndObserversAsync`, Core DAG codec tests and startup/load guards cover the snapshot, tail, record discrimination and tamper cases. The observer cleanup and crash suites retain poison and live nonterminal data. |
| DG-P04 | Shared `FencedAppendAndObserversAsync`, `DagFirstUsableWake_CollidingCandidateRollsBack` with both collision sources, and the [healthy process cuts](task-3-1-healthy-child-handoff-qualification.md) exercise replay, no effects on rejection, late rollback and durable commit on either side of process death. The shared [relational append](../../../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.cs) opens one connection and transaction, enlists the provider workflow adapter, saves journal/checkpoint/observer state, inserts outbox data and commits once. Transaction rollback covers interruption between these statements. The pre-existing outbox collision exercises late rollback after the state writes. The process cuts exercise the stated handoff boundaries. In-memory validates and publishes under its store lock. |
| DG-P05 | Shared `LeaseQueueAsync`, `DeadWaiterExpiresAsync`, `ConcurrentLeasesAsync` and `TurnPurposeRejectsForeignRecordsAsync` cover FIFO, expiry, absolute deadline, consumed requests, purpose and stale-fence rejection. |
| DG-P06 | [Parked children under a lower replacement limit](task-3-1-replacement-limit-qualification.md) and the [captured child-turn case](task-3-1-captured-child-turn-qualification.md) verify retention of admissions, direct deferral and stopped outcomes, and no extra input or start commit. The follow-through adds the direct `AdmissionStopped` result under a live turn in `Admission_RejectsCopiedReceiptAndRetainsTheOriginalAcrossOrdinalDeferral`. |
| DG-P07 | `DagOutboxPumpTests`, the dedicated child pump cases and the Section 8.10 mixed-outbox fixture exercise lane partitioning and real role-free child recovery. The fixture asserts external dispatch without handing the dispatcher an internal work item. |
| DG-P08 | [Declared-output materialization](task-3-1-dependency-output-qualification.md), [detachment](task-3-1-dependency-detachment-qualification.md), and [mapper exception and host stop](task-3-1-mapper-exception-qualification.md) cover unused corrupt output, present null, detached values and mapper/local-stop outcomes. |
| DG-P09 | [Five healthy process cuts](task-3-1-healthy-child-handoff-qualification.md), [child-start cancellation integration](task-3-1-child-start-cancellation-integration.md), the child-start identity/collision cases and the mixed-outbox journey cover exact replay, both sides of intent, child append, join and acknowledgement, and independent binding checks. |
| DG-P10 | Shared `FailureClosureAndTerminalAsync`, `LastNodeRequiresAtomicRunClosureAsync` and the Section 8.10 terminal outcome and authored-order scenarios cover transitive blocking, also-runnable roots, one slot release and same-append terminality. |
| DG-P11 | The [child-start cancellation integration](task-3-1-child-start-cancellation-integration.md) adds two process restart schedules and two attempt overlap schedules per SQL provider. [Remote public cancellation](task-3-1-public-cancellation-lane-qualification.md), poison and protected lease cases cover barrier and uncertain ownership behavior. A previously admitted body may execute physically after cancellation. Committed results and authoritative join are fenced. |
| DG-P12 | Provider first-usable-wake ordering and claim controls, shipped subscribe/recheck tests and [addressed process death](task-3-1-addressed-observer-crash-qualification.md) cover boot-host recipient isolation, expiry, positive original-recipient claim and a replacement terminal wait with one read and zero subscribes. |
| DG-P13 | Exact public API, runtime-view and admission guards plus the shipped Hosting/package journeys cover method, package, type, codec and provider boundaries. The compiled source closeout enumerates reflection, UnsafeAccessor and expression restrictions. |
| DG-P14 | [Slow mapping without a turn](task-3-1-slow-mapping-clock-qualification.md) and [renewing while a remote join queues](task-3-1-short-turn-renewal-qualification.md) compose provider-clock activity with the shared FIFO and absolute-deadline tests. |
| DG-P15 | [Public two-host cancellation](task-3-1-public-cancellation-lane-qualification.md) checks late mapped input rejection, role-free cancellation and join, and retention of the parked slot through authoritative join. |
| DG-P16 | [Replacement ceilings](task-3-1-replacement-limit-qualification.md), [captured turn](task-3-1-captured-child-turn-qualification.md) and [mixed FIFO](task-3-1-mixed-turn-queue-qualification.md) cover owner-local limits, remote acquisition after release, abandonment and stale capture. The captured-bridge witness uses the in-memory provider. The replacement witness runs on all three. |
| DG-P17 | [Unsubscribe isolation](task-3-1-observer-unsubscribe-qualification.md), shared `ObserverCleanupAsync` and [ready process loss](task-3-1-ready-crash-qualification.md) cover purge scope, expired/claimed notices and retained progression, poison and child work. |
| DG-P18 | Shared compact-event, snapshot/tail and canonical value cases plus the [public Running projection](task-3-1-running-projection-qualification.md) cover changed-node payloads, committed value presence and public admission time. |
| DG-P19 | [Slow turn-free mapping](task-3-1-slow-mapping-clock-qualification.md), [late result rejection](task-3-1-late-mapper-qualification.md), and retained receipt after [version conflict](task-3-1-retained-receipt-version-qualification.md) and [capacity deferral](task-3-1-retained-receipt-capacity-qualification.md) cover progress and once-only mapping in the observed schedules. |
| DG-P20 | [Exact outbox pressure and meters](task-3-1-outbox-pressure-qualification.md), [live cancel and join pressure](task-3-1-public-cancellation-lane-qualification.md), and shared observer expiry check associated counts, states and preservation of business work. |
| DG-P21 | [Mixed-purpose 1,024-waiter saturation](task-3-1-mixed-turn-queue-qualification.md) covers local/remote FIFO, coalescing, abandonment, LocalQueueFull and parity after drain. Shared LeaseQueueAsync asserts provider OwnerBusy. At reviewed test checkpoint da1f98e4, the same compiled saturation method adds local broker OwnerBusy, unchanged journal and pressure, and a same-request grant under a newer fence after release. The [captured-turn proof](task-3-1-captured-child-turn-qualification.md) covers the related owner-local limit. |
| DG-P22 | [Authored order on one and two hosts](task-3-1-authored-order-qualification.md) and [stale-rank receipt invalidation](task-3-1-stale-authored-rank-qualification.md) exercise competing ready roots and lower-ordinal priority. |
| DG-P23 | [10,000-dependent fan-out](task-3-1-large-fanout-qualification.md), [healthy progress beside a live retired mapper](task-3-1-public-cancellation-lane-qualification.md) and [three finite FIFO waves](task-3-1-round-robin-qualification.md) exercise isolation, zero look-ahead and one admission request per run in each observed wave. |
| DG-P24 | [Four physical scheduler process cuts](task-3-1-ready-crash-qualification.md) cover before/after acknowledgement, poison and an elapsed delivery lease while mapping. Replacement discovery completes with ready claims withheld and makes one committed input. Section 8.10 separately binds the public notify-and-recheck behavior. |

## Current checkout results

| Lane | Reviewed checkout | Result |
| --- | --- | --- |
| Release rebuild and phase-0 feed | abc8d420 | Zero warnings and errors, exact 12 packages |
| Ordinary Hosting including Docker | abc8d420 | 171 passed, no skipped rows counted |
| Infrastructure | abc8d420 | 329 passed |
| Packed consumers | abc8d420 | Fresh 12-package restore, ephemeral output 42, DAG dependent output 42 and cancelled child, companion terminal validation and trusted stop |
| Dedicated DG-P11 PostgreSQL and SQL Server cases | Staged merge tree 61de7d15 | Four cases per database. Independent rerun of four PostgreSQL cases |
| TLC child-start cancellation | Staged merge tree 61de7d15 | Source profile passed with 174 distinct states, all ten expected counterexamples detected |
| TLC child-join regression | Staged merge tree 61de7d15 | Six normal profiles passed, all thirteen expected counterexamples detected |
| Ordinary Hosting excluding Docker | da1f98e4 | 161 passed with the extended OwnerBusy case and updated exact source pins |

The previous clean run at 1d54fcbe also passed Core 408, Ephemeral 691,
Durable 264, Acceptance 37, in-memory provider certification 315 and
Integration 11. The local merge and the OwnerBusy regression add only
verification and evidence to that runtime. The ordinary Hosting receipts
bind their checkout, exact compiled test names and result file. Their result
file SHA-256 values are:

- abc8d420: 46ea645ff1bfea00bd82e0d1815de48a60f3dbde93afab893f2540cb267b30db
- da1f98e4: 7d98fccfca1445a5cbdb4ede60527e8b53faddf4997dc7838a3a95594883d2c8

SQL Server is certified against the experimental provider's current contracts.
Its production support tier and mixed-load performance remain separately
deferred. Verification of the companion on Docker Desktop leaves EKS IAM,
authentication and discovery to deployment qualification. Task 3.2 owns registry promotion. Release and deployment qualification are tracked separately.
