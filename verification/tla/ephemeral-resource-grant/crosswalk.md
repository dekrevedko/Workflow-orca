# E04 exact-grant source and executable crosswalk

Requirements: [exact owner parking](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-saturation-parks-the-exact-owner),
[resource ownership](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-resource-ownership-follows-fibers-and-scopes),
[step limits](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-hosts-may-cap-concurrent-step-body-execution)
and [typed step context](../../../openspec/specs/workflow-contracts/spec.md#requirement-steps-execute-against-typed-business-state).
Source is under `src/OrcaCore.Engine.Ephemeral/`. Five new compiled declarations /
sixteen rows are in `Governance/ResourceGrantAuthorityTests.cs`. Definitions use
public authoring with the existing internal typed router ingress; no public general
live event-resume API or unsupported WhenFirst policy is credited.

| Contract obligation | Actual source / model boundary | Compiled assertion and control |
|---|---|---|
| Physical capacity and exact authority | `Governance/ResourceGovernanceCoordinator` TryEnterStep debits exact type/pool under its gate. `Resources` captures the exact new FiberBlock and the grant's requested metadata | T02 uses old A/new B named throttles after actual timer rollback/re-entry; B must not execute while its own holder remains active. Both baseline runs execute B incorrectly; reference identity fix makes it wait. Model ValueEquality reaches that actual physical-capacity violation |
| One exact live block | `FiberReducer.Block` allocates a fresh immutable record. `ResumeTimerFiberAsync` restores activeExecution on exception; detached resource work survives and the same fiber/text can be recreated. Adapter checks object identity on the lane | T02 uses authored Delay→Parallel with throw-once control predicate, waits for real dispatcher exit/retry and both actual WaitDepth=1 snapshots before A release. No reused-generation assumption is invented. Model records the block at rejection to distinguish replacement from missing fiber |
| Exactly one grant owner / release | Private lease is transferred to map once; map cleanup runs in the same owning lane callback; outer finally touches only its private lease | T03 holds A producer after real enqueue while consumer advances A→parked B, holds B after installation, then permits A producer finally. B must remain counted 1 until consumption. Both baselines observed 0. Model LaterMap latches the same order; ForeignFinally fails at that intermediate loss |
| Resumed-event fidelity | ExecuteStepAsync consumes resumedEvents only after successful governance admission; failed TryEnterStep merely parks | T01 pool/throttle × contention controls assert exact exposed EventId, descriptor/version, correlation, occurrence and typed payload; next step sees no event. Repeated baseline failures lose both contended inputs while both uncontended controls pass. Model ConsumeEventEarly fails at first admitted context |
| Terminal fences at distinct layers | Outer check before queue; InstanceExecutionLane checks the actual item token; YieldContinuationScheduler rechecks terminal before invoking adapter; RunUntilBoundary also fences later body work | T04 eight pool/throttle × live/failure/cancel/terminate rows hold an actual earlier sibling lane item. Natural Return-selector failure leaves execution token unsignalled and must produce zero Transferred observations/body calls; live control produces one. Operator rows await cancellation of the exact captured queue token before lane release, and test pre-item cancellation separately |
| Actual outer resume failure | Transferred observer throws while unused map grant is owned on lane; callback finally releases it; outer resume catch publishes failure | T05 pool/throttle rows preserve selected code/message and stable failure across settlement, with zero body calls and zero capacity. Infrastructure failure has no promised business original-exception/type-text projection |
| Private/map cleanup provenance | Release exception is captured on lane, reported afterward through original :release boundary; an earlier resume failure retains priority | Source review preserves original ordering. Native release throws only for accounting invariant breach; no ordinary public release-failure test is fabricated |
| Per-instance settlement | ResourceContinuation remains lifetime-owned through private/on-lane cleanup and WorkCompletionPending | All new terminal paths await actual continuation return/settlement. Existing E02/E03 cover downstream physical/callback/host proof. Model receipt excludes tasks, private/map grants and physical bodies, while unrelated holder can remain active |

| ID | New declaration | Expanded rows |
|---|---|---:|
| T01 | `ResumedEvent_RemainsAvailableUntilPhysicalCapacityAdmission` | 4 |
| T02 | `ReplacedEqualTextBlock_CannotUseAnOlderTypesGrantAfterTimerRollback` | 1 |
| T03 | `PreviousContinuationCleanup_CannotDebitANewerTransferredGrantOnTheSameFiber` | 1 |
| T04 | `AcquiredGrant_IsRecheckedAfterTheEarlierLaneItemChoosesItsOutcome` | 8 |
| T05 | `TransferredGrantObserverFailure_ReturnsUnusedCapacityAndPublishesSelectedFailure` | 2 |

Existing compiled public structured tests already show a runnable sibling advancing
while another waits and a user failure after resumed execution. Existing ownership
resource rows and E02 cancel before holder release. They do not substitute for the
new acquired-grant-before-lane and repeated-block cuts. Similarly named non-Public
structured sources remain excluded and receive no execution credit.

## Observation and atomicity

Read-only GovernanceSnapshot delegates to the existing locked coordinator snapshot.
Optional internal ResourceGrantObserved runs at Acquired (with the actual token
passed into ResumeAsync) and Transferred (after installing the map entry, before
consumption). It runs outside visibility/governance gates; at Transferred the real
instance lane remains owned. With null default there is no added ordinary await.
These expose real instruction-preemption windows and do not add public API.

T03 intentionally holds a producer *after* its enqueue so the actual consumer can
advance. A holder release can synchronously run that producer via the availability
channel, so holder delivery is not joined until its producer gate opens. The newer
consumer is held by a separate actual post-transfer barrier. This avoids assuming
that an enqueue notification itself prevents the consumer from running.

T04 distinguishes terminal publication, cancellation signalling and propagation.
The acquired token is observed directly, not inferred from a separately linked
test token. Its sibling body ignores cancellation until its barrier opens. In the
failure variant, dropping only the scheduler terminal recheck could still hit the
adapter's inner terminal return: zero body/final zero slots alone are insufficient.
Zero Transferred observations checks the earlier boundary precisely.

The abstract outer check and enqueue are separate, as are prequeue token rejection,
dequeue token rejection, on-lane terminal check and map transfer. Normal witnesses
pin grant-private→failure→outer rejection, check→failure→queue→lane rejection,
and queued→failure→lane rejection. The dropped-outer positive control explicitly
sees terminal at its removed guard, queues afterward and is safely stopped on lane.
Thus its passing result is a reachable redundancy check, not a vacuous mutation.

The lease-map transfer and first consumption are distinct source instructions;
preemption may occur between them. All access to the per-fiber map now occurs on
the owning lane. Its cleanup finishes before the consumer returns; only the old
producer's private lease can remain for outer finally. Block object identity is
in-memory protocol authority, not a durable generation ID or new persisted format.

## Frames and exclusions

The three [README frames](README.md) factor Single, Replacement and Consecutive work,
with at most two block/continuation identities and two resource kinds/holders.
The full timer/join state machine is imported only through the actual C# retry
witness. B stays held until second-block creation in two-generation frames. The
inbox is a single ingress marker; codec details are asserted through C# values.
The availability latch allows rechecks rather than modelling individual channel
tokens; physical guard safety remains independent of that projection.

The operator action denotes an already-propagated cancellation cut, not a claim
that CancelAsync propagates synchronously. CompleteOnLane represents `.End()`;
the separate later completion represents a later parent/command boundary. No
user-controllable gap is invented inside an actual serialized End/merge turn.

ForeignFinally is judged immediately when an installed B grant is lost. There is
no credit for a subsequent unbacked body dispatch: source would recheck capacity
when its map entry is absent. The normal model requires a backed map for consumption.
No unbounded/FIFO/fair-progress, durable/quarantine, process-recovery or external
effect claim is made. Broad timer rollback frame/payload composition remains E06.
Public EventEnvelope has no causation member despite the canonical requirement;
only exposed metadata is tested, and the plan records that required E06 reconciliation.
