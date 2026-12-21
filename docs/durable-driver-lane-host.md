# Durable execution, recovery and scheduling

Ephemeral runs in one process. Durable runs each instance on one eligible owner
and can recover it on another host. DAG coordinates independent child workflows
across hosts. The [driver requirements](specs/16-requirements-durable-driver.md)
govern continuation scheduling and the [execution requirements](specs/06-requirements-durable-execution.md)
govern ownership and recovery.

## Advancement model

- A segment runs from the persisted position to suspension, terminal state or
  its budget. The [ordinary limit](../src/OrcaCore.Engine.Durable/Driver/DurableDriverModels.cs) is 64 commands or 30 seconds. Under contention
  the smaller shared segment allows 32 commands or one second.
- Inline execution, delivery and expired-owner recovery share a
  [visit limit](../src/OrcaCore.Engine.Durable/Driver/DurableDriveVisit.cs).
  Up to three extra single-command segments can keep work local. At most two
  can offer dispatch and one can admit an immediate retry. Conflicts, reloads
  and generation changes consume this same allowance. Hard exhaustion ends
  the visit even if a newly admitted operation still needs dispatch.
- Every runnable commit preserves a durable recovery path (DR-034). The local
  wake coalesces timer commits that wrote a runnable continuation. A duplicate
  or dropped wake cannot settle a delivery. Ordinary scans run every second,
  and expired-owner discovery runs on a separate five-second clock.
- The continuation pump reserves up to eight workers across both sources.
  One ordinary read can claim at most the free permits. Multiple deliveries for
  one key share a worker and retain their individual attempt IDs. A returning
  slot can refill while other bodies remain busy. A continuous supply of local
  hints cannot turn off the recovery scan. Independent host pumps have separate
  budgets. The external dispatcher excludes internal continuations.
- Repeated engine drive failures back off before parking for operator review
  (DR-036). An application policy retry instead advances the ordinal and uses
  the new admission deadline. Recovery of a possibly entered operation requires
  the existing redispatch policy and preserves its ordinal and deadline.

## Multi-host contention and handover

A claim reserves a delivery. Only current provider-fenced authority permits
execution. The owner checks the persisted version, generation, binding,
admission, deadlines and controls before entering business work. A local lane
serializes mutations on that host. A new owner can fence a stale writer across
hosts. Losing authority does not prove an external operation stopped.

The [adopted worker policy](specs/17-selected-mode-capability-matrix.md#174-concurrency-and-resource-lifetimes)
preserves the current defaults and adds bounded grouping. Provider support
and worker options need to ship before operators can enable it. For mixed
versions, verify [claim compatibility](specs/10-provider-model-and-extensibility.md#pr-084-bounded-continuation-claims)
before overlap. Existing delivery attempts retain their recorded expiries.

A cold wait can release ownership. After a crash a compatible worker can
consume the existing continuation or discover expired ownership. Keep the
original operation identity when reconciling an interrupted attempt. For
protected work preserve uncertain effects and quarantine until the required
return, death or rollback evidence is available. See the
[worker sizing guide](developers/durable.md#size-a-worker-and-plan-shutdown).

### Scoped resource grants during host replacement

A workflow grant and its governance reservation commit separately. If two hosts observe the
same ticket, the host that loses its workflow append leaves the ticket in place. A replacement
can drive a live occurrence using the original ticket. For an occurrence that closed before
activation, the operational sweep can finish cleanup even when the pool has no holders or
waiters. If governance already transferred capacity, the sweep uses the existing receipt
to finish the workflow release. Uncertain work after activation follows the quarantine rules.

Drain every host that can write grants before deploying the updated writers against the same
partition. Older writers can release a shared ticket on conflict. Custom providers and decorators
must support `ICheckpointGuardedResourceGovernanceStore` for scoped admission and FIFO promotion.
[Provider contract](specs/10-provider-model-and-extensibility.md#pr-017-durable-resource-governance-store)
· [Failure and recovery schedules](../verification/tla/durable-resource-grant/README.md)

## Shutdown

Admission stops when application shutdown or pump stop begins, whichever comes
first. Entered work has up to 25 seconds to commit. The pump then signals
cancellation and allows conditional cleanup through second 29 within the
default 30-second host shutdown window. Slow callbacks and late results are
observed separately. A stalled provider can leave a claim for lease expiry.
A late release can affect only the original dispatch attempt. Stopping a host
does not request business cancellation.

For a scheduling-only upgrade from the previous fenced build, deploy one
eligible worker first. Watch claim calls, oldest queue age, worker occupancy,
timer delay and retry ordinals. To roll back, stop new admission, let the
worker drain and resume the previous compatible binary on the same store.
Do not reset claims or replay business events. Mixed-version evidence and
limits are in the [source comparison](../openspec/changes/unify-durable-continuation-scheduling/artifacts/results.md).
The procedure below still applies to older writers without claim fencing.

### Upgrading hosts and providers for outbox claim fencing

Stop and drain all existing outbox writers before starting updated hosts against the same store. Rebuild custom providers, pumps, decorators and hosts against the updated `IWorkflowOutboxStore`. Existing records retain their dispatch attempts and lease deadlines. An outstanding claim can be reclaimed at its original expiry.

Pass the record ID and the **original positive dispatch attempt** to `MarkAsync`, `MarkPoisonedAsync` and `ReleaseAsync`. Keep both values for each record in a batch. Implement the state check, attempt comparison and write atomically. Return `true` only when the row was claimed by that attempt and the write applied. A `false` result leaves the current owner's work intact. Discard the stale disposition. Gate any acknowledgement-dependent work on `true`. Store poison code and detail in the same write and expose them through `GetDispatchSnapshotAsync`.

Use a fresh ID for every new record, including after retention deletes an old row. Appending a duplicate retained ID fails the entire workflow batch. The dispatch fence protects the retained record. Workflow commits still use their stream-version check, and external effects still need idempotency.

<!-- dag-run-contract-proposal:start -->
#### Durable DAG run contract: reviewed source slices checkpointed (2026-11-15)

The internal slices implement a role-independent child runtime pump and DAG-role-only readiness. Internal IMessageDispatcher remains disjoint; role-free hosts never claim ready; terminal waits subscribe/recheck.

Full exact independently approved contract: [Task 1.1 RC-3](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Final qualification remains incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 retain their full real-storage ordering, isolation and wake/death criteria; the checked-in evidence is scoped to the assertions it runs. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b.

Transition addendum: [1.3/1.4 P3 dispositions](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.


Checkpointed internal slices: typed identity and provider persistence (c93411e, f62b0aaf), pumps (2fd7a7d), bridge/scheduler (e955f3a) and scheduler/schema follow-up (3f6d11bf). The registry remains ApprovedPending: full certification and public Task 8.6 are not complete. See the [Task 2.4/3.1 evidence inventory](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-4-3-1-source-evidence-closeout-2026-11-15.md).
<!-- dag-run-contract-proposal:end -->
