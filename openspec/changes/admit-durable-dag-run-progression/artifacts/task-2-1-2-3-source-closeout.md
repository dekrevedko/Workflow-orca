# Durable DAG source closeout and qualification status

The candidate starts from merged master `a9f0a25e` and binds the source and
compiled follow-through through `05c390ae`. The
[November source inventory](task-2-4-3-1-source-evidence-closeout-2026-11-15.md)
retains the five independent source approvals and their exact historical
checkpoints. The [RC-3 contract](task-1-1-run-contract-rc-3-remediation-2026-10-05.md)
defines the broader qualification scenarios.

## Source tasks

| Task | Evidence |
| --- | --- |
| 2.1 | The typed identity and provider checkpoints bind the distinct DAG stream, exact ports and first-create schemas on PostgreSQL and SQL Server. `DagStreamIdentitySliceGuards` and the real creation, replay, fence and identity cases pin the boundaries. `DagFirstUsableWake_CollidingCandidateRollsBack` covers the relational rollback with an unchanged run and outbox under an injected collision. |
| 2.2 | The approved pump and scheduler checkpoints fix the role split. `ChildPump_RecoversDeterministicStartAndAtomicTerminalJoinWithoutDagOrDispatcher`, `ChildPump_PoisonsTerminalOutputWithWrongSchemaAndKeepsAdmission` and `ExternalOutboxPump_RejectsDagKindsEvenIfTheProviderOrCallerSelectsThem` bind child recovery, poison and the external lane boundary. The real [mixed outbox and process recovery](../../reshape-developer-facing-interfaces/artifacts/task-8-10-compiled-acceptance-map.md) and [remote cancellation](task-3-1-public-cancellation-lane-qualification.md) cover the shipped lane composition. |
| 2.3 | The [shipped bridge and progression closeout](../../reshape-developer-facing-interfaces/artifacts/task-8-4-8-5-compiled-closeout.md) binds the typed decoding, committed input and restart evidence. `Admission_RejectsCopiedReceiptAndRetainsTheOriginalAcrossOrdinalDeferral` checks the actual `CapacityDeferred` and `AdmissionStopped` outcomes with valid turns. The stopped case retains the cancelling run's full journal. The [worker qualification](phase-f-idle-worker-qualification.md), live lane gauges and FIFO waves bind worker retirement and dispatch, and the implementation retains idle reuse. The compiled runtime-view guards cover the shipped member, codec, reflection, UnsafeAccessor and expression boundaries. |

## Current evidence

| Scope | Evidence | Remaining qualification |
| --- | --- | --- |
| DG-P01–P05 | The approved provider checkpoints and current tests cover stream identity, idempotent creation, checkpoint and tail validation, stale fences, durable FIFO and relational rollback on collision. The public handle has typed start and binding cases. | Bind the exact before-append, after-append and rollback witnesses into the final freeze. |
| DG-P06 | [Lower-limit replacement](task-3-1-replacement-limit-qualification.md) with two durable parked children and a lower current limit across the three providers. The direct bridge test distinguishes `AdmissionStopped` from `CapacityDeferred`. | Bind the reviewed cross-provider rows into the final freeze. |
| DG-P07 | Dedicated pump controls and real [mixed outbox and lineage](../../reshape-developer-facing-interfaces/artifacts/task-8-10-compiled-acceptance-map.md) cover child, ready, continuation and external lanes. | Production broker delivery is outside this internal partition certification. |
| DG-P08 | [Declared output materialization](task-3-1-dependency-output-qualification.md), [detachment](task-3-1-dependency-detachment-qualification.md), and [mapper exception and host-stop controls](task-3-1-mapper-exception-qualification.md). | Bind their scope and raw results into the final freeze. |
| DG-P09 | [Five healthy handoff process cuts](task-3-1-healthy-child-handoff-qualification.md), earlier child-start and output handoff cuts, cancellation join replay and mixed-outbox recovery. | Bind the independent healthy, cancellation and binding-conflict results into the final freeze. |
| DG-P10 | Provider atomic failure closure and the compiled child-outcome matrix preserve independent progress and terminal ordering. | Bind the reviewed failure schedules into the final freeze. |
| DG-P11 | Public mixed cancellation, deterministic replay, cancellation before the start barrier and preservation of uncertain admission. | [PR #44](https://github.com/dekrevedko/Workflow-orca/pull/44) carries separate child-start and late-body evidence at `a2cdb584`. That branch still needs reconciliation with master. |
| DG-P12 | Compiled subscription recheck races, first usable wake on all providers and [addressed process loss and replacement](task-3-1-addressed-observer-crash-qualification.md), with waiter-attributed reads and positive claim control. | Bind registration, recipient isolation and expiry evidence into the final freeze. |
| DG-P13 | Shipped [packed DAG journey and public API](../../reshape-developer-facing-interfaces/artifacts/task-8-10-compiled-acceptance-map.md) and exact bridge and dependency-direction guards. | Bind the results to the final Task 3.1 checkout. |
| DG-P14 | [Lease-free slow mapper](task-3-1-slow-mapping-clock-qualification.md) and a [short turn that renews while a remote join queues](task-3-1-short-turn-renewal-qualification.md). | Bind the reviewed renewal, release and provider expiry evidence into the final freeze. |
| DG-P15 | [Public cancellation from a second host](task-3-1-public-cancellation-lane-qualification.md), real role-free cancel and join, and slot retention until join on each provider. | Bind the reviewed cross-provider rows into the final freeze. |
| DG-P16 | Lower-limit replacement and [captured child-turn proof](task-3-1-captured-child-turn-qualification.md) at the host boundary. | Bind the provider fence and captured-turn assertions and their limits into final review. |
| DG-P17 | [Observer unsubscribe](task-3-1-observer-unsubscribe-qualification.md), controlled expiry and claim ownership, and [unaddressed ready-hint recovery](task-3-1-ready-crash-qualification.md). | Bind the reviewed cross-provider rows into the final freeze. |
| DG-P18 | [Public Running snapshot](task-3-1-running-projection-qualification.md) plus provider compact record, checkpoint, tail and canonical-data checks. | Bind the reviewed cross-provider rows into the final freeze. |
| DG-P19 | [Cancelled late result](task-3-1-late-mapper-qualification.md), controlled provider time and a real join while mapping is blocked, plus shipped receipt reuse after a [changed version](task-3-1-retained-receipt-version-qualification.md) and [full capacity](task-3-1-retained-receipt-capacity-qualification.md). | Bind the hosted retry witnesses and directly asserted bridge outcomes into the final freeze. |
| DG-P20 | [Exact provider and BCL pressure](task-3-1-outbox-pressure-qualification.md) for internal ready and start, addressed observer and external lanes. [Live cancellation and join pressure](task-3-1-public-cancellation-lane-qualification.md) and stuck-run refresh add composed evidence. | Bind the state, lane, expiry and live gauge results into the final freeze. |
| DG-P21 | [Mixed-purpose queue](task-3-1-mixed-turn-queue-qualification.md) at the 1,024 request boundary, coalescing, abandonment and remote FIFO. | Bind the saturated local/remote queue, lower replacement limit and captured-turn cases into the final review. |
| DG-P22 | [Authored order](task-3-1-authored-order-qualification.md) on one and two hosts, [stale rank](task-3-1-stale-authored-rank-qualification.md), and provider rejection of skipping a lower ready ordinal. | Bind the reviewed cross-provider results into the final freeze. |
| DG-P23 | [10,000-dependent fan-out](task-3-1-large-fanout-qualification.md), healthy completion beside a [physically live retired mapper](task-3-1-public-cancellation-lane-qualification.md), and the [three-run FIFO witness](task-3-1-round-robin-qualification.md). | Bind the finite wave and lane results into the final freeze. |
| DG-P24 | [Four real scheduler process-death cuts](task-3-1-ready-crash-qualification.md), later discovery without ready delivery, one committed input, and prior notification-only wait controls. | Bind the reviewed cross-provider results into the final freeze. |

## Related closeout

Task 8.10 has a [compiled catalog for all 34 criteria](../../reshape-developer-facing-interfaces/artifacts/task-8-10-compiled-acceptance-map.md).
The candidate closes the reshape Section 8 ledger, including the
[shipped bridge and progression](../../reshape-developer-facing-interfaces/artifacts/task-8-4-8-5-compiled-closeout.md).
The broader Task 3.1 freeze still needs the reconciled cancellation and late
child-entry evidence plus a final review of the entire qualification
checkout. Task 3.2 owns the independent registry promotion.

## Deferred work

- SQL Server remains experimental. A supported tier requires native indexed
  ordinary-workflow and governance storage and a measured mixed-load
  envelope. The observer study reports a 3,912.57 ms terminal append and
  claim/read pair at 64 registrations in one 11-pair cohort.
  [Support tier](../../scope-sqlserver-provider-support/artifacts/qualification.md) ·
  [Observer qualification](../../bound-dag-observer-admission/artifacts/qualification.md)
- The governance FIFO resize stall was repaired in PR #35. Exhausting 32
  conflict retries preserved holders, waiters and capacity on both databases.
  The same operation applied from a fresh host. Sustained-contended latency
  and fairness need a workload target.
  [Resize and contention validation](../../grant-fifo-waiters-on-pool-upsize/validation.md)
- The ephemeral index improves steady-state eligibility selection. The
  measured 80,000-entry expiry wave held the shared gate for about 64–71 ms.
  A deployment admission latency target would define whether to revisit bulk
  expiry.
  [Retention measurement](../../../../tools/measure-ephemeral-retention/README.md)
- The live companion probes used Docker Desktop Kubernetes and PostgreSQL.
  EKS authentication, IAM and discovery remain deployment-specific
  qualification. The six native-package cells cover the specified public
  ephemeral recipe on Windows Server 2025 and Ubuntu 24.04.
  [Production readiness](../../../../docs/production-readiness.md)

Release documentation, packaging and final source review remain in Sections
9 and 10 of the
[developer surface ledger](../../reshape-developer-facing-interfaces/tasks.md).
