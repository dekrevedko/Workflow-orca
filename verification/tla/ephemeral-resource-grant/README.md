# E04 exact resource-grant authority

This small safety model covers the seam between asynchronous capacity acquisition
and the owning instance lane. The [reviewed design](../ephemeral-coverage/E04-resource-grant-test-design.md)
and [source/test crosswalk](crosswalk.md) bind it to three reproduced implementation
defects: premature resumed-event consumption, accepting a replacement block by
equal text, and an older producer releasing a newer map-held grant.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-resource-grant -ModuleName EphemeralResourceGrant
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --filter 'FullyQualifiedName~ResourceGrantAuthorityTests'
```

`profiles.json` has 27 profiles: three exhaustive normal frames, one positive
redundancy control, fifteen ordered witnesses and eight intentional mutations.
Normal/positive searches check type/internal enabledness and seven contract
properties, with deadlock detection. A witness/mutation must fail exactly its named
invariant; parse errors, wrong violations and resource limits earn no credit.

| Frame | Bounds and source input |
|---|---|
| Single | One requesting fiber, one resource continuation, capacity-one A, an unrelated B holder, one resumed event and an earlier real lane item; live/failure/operator outcomes |
| Replacement | Timer rollback leaves old A resource work alive; a retry creates a fresh block with equal text on the same fiber for B. Two distinct capacity-one holders and at most two continuation tasks |
| Consecutive | The same root fiber parks first at A then B. Producer A can remain delayed after its lane consumer returns while B installs a newer grant |

Each resource holder releases once. A is saturated until the first block is created;
in two-generation frames B stays saturated until the second block exists. These
are the controlled test environments, not unbounded arrival or universal composition
claims. The Replacement frame imports an actual authored Delay/Parallel/throw-once
predicate timer retry; it does not model the full timer machine. Physical completion
stands for the wrapped work established in E02. Host-wide shutdown remains E03.

The model separates actual grant, private outer check, ready-to-enqueue, queue,
pre-item token cancellation, on-lane terminal check, exact-block check/transfer,
first physical consumption, on-lane cleanup and producer finally. A terminal
publication can precede the grant, fall between grant and outer check, between check
and enqueue, or after enqueue but before the consumer gets the lane. Removing only
the outer precheck is safe: a separate positive control and ordered witness exercise
that changed edge and prove the retained on-lane fence still protects the result.

Block identities 1/2 denote freshly allocated immutable FiberBlock objects, with
equal textual obligation IDs in the Replacement frame. Grant resource is the
captured request type, while the actual body resource follows the live instruction.
The contract independently checks both capacity-ledger counts and real body/holder
demand. A wrong A grant driving B therefore violates physical B protection even
when A's counter itself still looks balanced.

The contract derives release conservation from granted/released sets and requires
private/map/body ownership to be pairwise disjoint. A mapped grant must remain
backed until consumption or its own cleanup. The resumed-event oracle reads the
external Single-frame ingress, rather than treating loss on a failed acquisition
as correct. Settlement excludes every owned continuation/private/map/body obligation,
and can complete while an unrelated holder still executes.

| Witness | Required order / cut |
|---|---|
| WakeOnly | Releasing unrelated B wakes a still-saturated A waiter, without a grant |
| QueuedPrivate / LiveTransfer | Actual private grant queues behind the earlier lane owner, then exact live transfer is reachable |
| OuterPrivate | Acquire private grant, fail earlier lane item, outer check rejects and private cleanup returns it |
| CheckQueueGap | Outer check passes, earlier item fails, then enqueue occurs and lane terminal check rejects |
| DroppedOuter | Positive-control mutation sees terminal at outer check, nevertheless queues, then the retained lane check rejects safely |
| TerminalReject / TokenReject / PrequeueCancel | Natural failure after enqueue, propagated cancellation checked at dequeue, or propagated cancellation checked before enqueue; each returns the unused private grant |
| ReplacedReject / MissingReject | Old callback records seeing fresh block 2 or no block 0, then rejects/releases; later re-entry cannot falsely qualify an earlier missing-block rejection |
| LaterMap | B is already map-held when A's old producer actually finishes; B remains held afterward |
| Payload / ResumeFailure | First admitted context receives ingress; a post-transfer observer failure releases the unused map lease and becomes selected failure |
| ReceiptWithHolder | Victim settlement is published while an unrelated resource holder still owns its capacity |

| Mutation | Required violation |
|---|---|
| ConsumeEventEarly | `EventPreserved` at first physical context |
| ValueEquality | `CapacityProtection` at an actual B body using the old A grant while holder B still runs |
| ForeignFinally | `MapLeaseRetained` immediately when old producer cleanup releases the newer map lease |
| LeakPrivate | `GrantConservation` when private cleanup loses the exact release |
| WakeIsGrant | `CapacityProtection` when an unrelated wake is mistaken for authority |
| SkipLaneFence | `TerminalFencing` at post-terminal map transfer; the inner adapter fence still prevents body entry |
| SkipBothFences | `BusinessTerminalFence` at actual body entry after terminal, explicitly a combined bypass |
| PrematureReceipt | `SettlementSound` while a continuation/private/map obligation remains |

ForeignFinally ends at the map-loss violation. The model does not claim an unbacked
body dispatch afterward: the real ExecuteStepAsync would fall back to TryEnterStep
when the map entry disappeared. Consume requires a real map-held grant. This
intermediate zero is the C# regression's actual asserted defect.

Availability is a persistent abstract recheck latch after a release, not a channel
token count or a grant. It overapproximates scheduling safely because ordinary
acquisition still checks exact capacity; no FIFO or progress conclusion follows.
OperatorRequest projects a cut where the execution token has already propagated;
it does not assert synchronous linked cancellation. C# observes the actual queued
token. Completion can occur on the lane, or at a later parent/command boundary;
the latter is not a manufactured user gap inside `.End()`.

The explicit resting loop requires a settled victim and no remaining victim grant
or work. Required-internal enabledness is independently checked when its real
prerequisites hold. No fairness, eventual resource availability, unbounded producer
stream, durable lease or external-effect guarantee is assumed. Native coordinator
release failures are invariant-breach handling, not an invented ordinary failure
injection. Typed codec/metadata and exception-message behavior remain executable
C# evidence. Public resumed causation metadata is a recorded E06 discrepancy,
not covered by these tests.
