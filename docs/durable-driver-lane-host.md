# Durable execution, recovery and scheduling

Ephemeral runs in one process. Durable runs each instance on one eligible owner
and can recover it on another host. DAG coordinates independent child workflows
across hosts. The [driver requirements](specs/16-requirements-durable-driver.md)
govern continuation scheduling and the [execution requirements](specs/06-requirements-durable-execution.md)
govern ownership and recovery.

## Advancement model

- A segment advances from the persisted position to suspension, terminal state
  or a budget boundary. The [ordinary defaults](../src/OrcaCore.Engine.Durable/Driver/DurableDriverModels.cs)
  are 64 commands and 30 seconds. Required shared segments use at most 32
  commands and one second. Smaller configured limits still apply.
- Inline execution, delivery and expired-owner recovery share a
  [visit limit](../src/OrcaCore.Engine.Durable/Driver/DurableDriveVisit.cs).
  Up to three extra single-command segments can keep work local. At most two
  can offer dispatch and one can admit an immediate retry. Conflicts, reloads
  and generation changes consume this same allowance. Hard exhaustion ends
  the visit even if a newly admitted operation still needs dispatch.
- Every runnable commit preserves a durable recovery path (DR-034). The local
  wake coalesces timer commits that wrote a runnable continuation. A duplicate
  or dropped wake cannot settle a delivery. The default ordinary scan runs
  every second. Expired-owner discovery has an independent five-second tick.
- By default the continuation pump reserves up to eight workers across both
  sources. An ordinary read returns at most eight rows. The store selects
  eligible instances before adding extra rows for those instances. Up to
  three deliveries for one workflow share a visit and retain their individual
  attempt IDs. Four extra permits shared across the pump allow up to twelve
  records locally. Stores without grouping support use one worker reservation
  per possible row and the pump releases duplicate reminders before dispatch.
  A returning slot can refill while other bodies remain busy. Local hints
  cannot disable recovery scans. Independent pumps have separate budgets.
- Repeated engine drive failures back off before parking for operator review
  (DR-036). One failed group counts once. Provider time governs durable retry
  dates and replacement workers honor the recorded date. An application policy
  retry advances the ordinal and uses the new admission deadline. Recovery of
  a possibly entered operation requires the existing redispatch policy and
  preserves its ordinal and deadline.

## Multi-host contention and handover

A claim reserves a delivery. Only current provider-fenced authority permits
execution. The owner checks the persisted version, generation, binding,
admission, deadlines and controls before entering business work. A local lane
serializes mutations on that host. A new owner can fence a stale writer across
hosts. Losing authority does not prove an external operation stopped.

The [worker settings guide](developers/durable-worker.md) shows how to set
grouping limits and operating policy per host. A changed claim lease affects
new attempts. Existing attempts retain their recorded expiries. Lowering the
scan interval cannot remove an active lease or override execution authority.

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

The first application shutdown or pump stop closes admission immediately,
including new inbox starts. By default the pump signals cancellation of entered
work at 25 seconds and allows conditional cleanup through second 29.
Set `OperatingPolicy.ContinuationDrainTimeout` for the drain period and
allow an additional four seconds plus host overhead. An earlier outer
deadline can cut this short. A stalled provider can leave a claim for lease
expiry. A late release can affect only the original dispatch attempt.
Stopping a host does not request business cancellation.

Use one engine build per store. Drain and fence existing workers and all
other writers before switching builds. Different hosts on that build may
serve different workflow versions. Keep the definitions, event decoders and
binding proofs required by outstanding work. A one-record limit cannot
prevent an older reader from claiming a sibling with a missing worker target.
See [claim compatibility](specs/10-provider-model-and-extensibility.md#pr-084-bounded-continuation-claims)
and the [cutover and recovery procedure](developers/durable-worker.md#switch-worker-builds).

### Upgrading hosts and providers for outbox claim fencing

Stop and drain all existing outbox writers before starting updated hosts against the same store. Rebuild custom providers, pumps, decorators and hosts against the updated `IWorkflowOutboxStore`. Existing records retain their dispatch attempts and lease deadlines. An outstanding claim can be reclaimed at its original expiry.

Pass the record ID and the **original positive dispatch attempt** to `MarkAsync`, `MarkPoisonedAsync` and `ReleaseAsync`. Keep both values for each record in a batch. Implement the state check, attempt comparison and write atomically. Accept only `Dispatched`, `Retryable` and `Poisoned` as outcomes. For any other value return `false` and leave a live claim unchanged, so its holder can still settle or release it. Return `true` only when the row was claimed by that attempt and the write applied. A `false` result leaves the current owner's work intact. Discard a stale disposition. After an unsupported value, submit a supported outcome or release the claim while it is still live. Gate any acknowledgement-dependent work on `true`. Store poison code and detail in the same write and expose them through `GetDispatchSnapshotAsync`.

Earlier versions stored any requested value. Before upgrading, use the [outbox inventory guide](developers/outbox-inventory.md) to find such rows. The current providers keep them, never dispatch them again and refuse cleanup that would delete them.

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
