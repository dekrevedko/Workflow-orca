# E04 — queued resource grants, exact obligations and terminal fences

Date: 2026-11-27. Status: complete; design approved before implementation at
`dece83a7`. The original design approval is retained in
[E04-astra-design-review.md](E04-astra-design-review.md); final results and limits
are in [E04-implementation-evidence.md](E04-implementation-evidence.md).
Entry HEAD `4a6cce73` on `codex/ephemeral-tla-coverage-plan` includes master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`. Fetches confirm no incoming change.
E00–E03 are complete. The owner authorized automatic sequential E03–E08 work,
retaining design and final evidence reviews. The diagnose skill is being applied
to audit-discovered defect candidates: establish deterministic reds before fixes.

## Requirements and exact existing credit

Owning requirements: [exact-owner parking](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-saturation-parks-the-exact-owner),
[physical step limits](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-hosts-may-cap-concurrent-step-body-execution),
[portable step context](../../../openspec/specs/workflow-contracts/spec.md#requirement-steps-execute-against-typed-business-state)
and [terminal/physical ownership](../../../openspec/specs/management-and-querying/spec.md#requirement-completed-ephemeral-host-shutdown-proves-host-wide-quiescence).
The contract explicitly requires the resumed event's descriptor/version,
event/correlation/causation identity, occurrence time and fixed-codec payload.

| Compiled evidence | Credit / remaining gap |
|---|---|
| `HostGovernanceExecutionTests` / `ResourceGovernanceTests` shared throttle/pool rows | Limits are shared and timeouts start after permit; not a held grant-before-lane window |
| `StructuredFiberExecutionPublicTests.SelectedParallel_SaturatedPoolReleasesTurnForRunnableSiblingAndResumesOwner` | Public sibling advances while another fiber parks, then exact owner resumes |
| `StructuredFiberExecutionPublicTests.SelectedRoot_ResourceGrantBackgroundFailureFailsInstanceObservably` | Resumed user body throws and the failure is observable; not isolated outer resume/release catch evidence |
| `ContinuationOwnershipTests.TerminalUnit_WaitsForRetryGrantOrTimerCompletion_ThenCannotBeResurrected` resource rows | Termination before holder release; real continuation lifetime/settlement and no late body |
| E02 retry/capacity and E03 shutdown | Physical/callback/cleanup ownership downstream; not exact block identity across rollback/re-entry |
| `StepContextPublicContractTests.ResumedEventPayload_IsDetachedThroughTheFixedCodec` / `ResumedEvent_IsVisibleOnlyToTheFirstResumedStep` | Uncontended typed materialization and one-use visibility; no resource parking |

The similarly named non-Public structured fixture is compile-excluded. Current
public authoring has WhenAll/WhenAllOutcomes, not WhenFirst. Do not use an unsupported
WhenFirst loser as a public stale-obligation witness. Native governance Release
throws on invariant breach, not an ordinary supported disposal-failure mode; no fake
normal release-failure credit is proposed.

## Source audit and reproducible candidates

`BlockForResourceGrant` records one exact FiberBlock and launches a lifetime-owned
continuation outside the lane. `EnterStepAsync` acquires a real exact-type/pool grant;
availability is only a wake to recheck. The acquired private lease then crosses an
outer terminal check, queued lane admission and `YieldContinuationScheduler`'s
terminal recheck. Inside the lane the adapter checks active fiber/Blocked/obligation,
transfers the lease to the per-fiber map and runs to the next boundary. Unused grants
must release even when terminal, stale or failed. No FIFO or fairness is assumed.

Three source-backed candidates require actual compiled reds before repair:

1. `ExecuteStepAsync` removes `resumedEvents[fiber]` before failed TryEnterStep;
   parking may consume the event before physical admission. Compare contended and
   uncontended authored Wait→governed-step schedules with identical typed ingress.
2. The lane guard compares FiberBlock by record value, while timer rollback restores
   `activeExecution` and can recreate the same scope-entry sequence/fiber ID. Resource
   continuations launched before the rollback survive independently. Actual public
   Delay→Parallel and a throw-once control predicate (existing timer retry pattern)
   can leave an old A waiter and new B waiter with the same textual
   `transient:global:<fiber>` obligation. With B's holder still active, releasing A
   must not authorize physical B using an A lease. This is a concrete replacement
   schedule, not an invented same-ID concurrent grant.
3. The old continuation's off-lane finally unconditionally removes a map entry by
   fiber ID. Its lane consumer can already have advanced to a second parked step.
   A newer callback can install its lease before the older producer returns/finally
   runs. Old cleanup must not release the newer owner's grant.

Minimal candidate repairs, only after reproduction: consume resumed event after
successful physical capacity admission; capture the exact immutable FiberBlock
object created by FiberReducer.Block and compare reference identity (it is fresh
per block, outside rollback replay), rather than adding persisted generation IDs;
remove map-held unconsumed leases in a finally inside the owning lane callback,
leaving only the callback's private untransferred lease for outer finally. Existing
public semantics are preserved; this is an implementation correction under current
requirements, not new authoring policy.

Two narrow internal observation aids are proposed for deterministic evidence:
an engine read-only governance snapshot delegating to the existing coordinator
Snapshot, and an optional `ResourceGrantObserved` asynchronous observer with Acquired
and Transferred stages. Acquired receives the actual `instanceCancellation.Token`
that will be passed into ResumeAsync; Transferred runs after map installation but
before first consumption while the real lane is still owned. Default null changes
no ordinary scheduling. The latter exposes a
real instruction-preemption window and keeps ownership held, like existing
WorkCompletionPending; it must not invoke code under governance/visibility locks.
Both are internal, not public API. No reflection, timing sleeps or invented unsafe
state mutation is needed. Observer failure is a separately tested resume failure.

## Deterministic compiled schedules

New compiled `Governance/ResourceGrantAuthorityTests.cs`, proposed five declarations
/ sixteen expanded rows. Authored public definitions use existing internal typed
event-router ingress, explicitly labeled; no general public event-resume API is
claimed. Guard timeouts detect hangs. Every gate opens in finally; await real
continuation completion/settlement before disposing the engine.

| ID | Schedule / discriminating assertions |
|---|---|
| T01 resumed event (four rows) | Pool/throttle × contended/uncontended Wait→named-step. Victim's first physical call must receive exact event metadata and typed payload; next step must see no resumed event. Contended rows rendezvous at actual failed grant before holder release. Expected initial red: two contended rows lose context, two adjacent controls pass |
| T02 replaced block after timer rollback (one row) | Separate A/B named-type holders each saturate capacity one. First timer dispatch parks resource branch on A, sibling control predicate throws once and timer restores pre-scope state. Await actual dispatcher exit. Change the external selector to B and advance the real fake-clock retry delay; new B block reuses the old textual fiber obligation. Release only A. The first target ResourceContinuation completion observer proves old A cleanup ran; B holder is still blocked. Assert victim B calls zero, A slots zero, B slots one; then release B and require exactly one victim B call and normal parent continuation. No public WhenFirst required |
| T03 old cleanup versus new transfer (one row) | Same root fiber has consecutive saturated steps A and B. Hold generation A's producer after its actual resume enqueue using the existing enqueue hook; allow its lane consumer to finish A and park B. Release B holder and hold B after actual map installation with the new observation aid. Release A producer and await its real completion observer. B physical calls are still zero and B active slots must remain one. Then allow B consumption and require normal result. Expected initial red: old off-lane finally decrements B to zero |
| T04 queued grant versus terminal/live lane (eight rows) | Pool/throttle × live/failure/public-cancel/public-terminate. Public Parallel WhenAll: first branch resource-parks; sibling body owns and holds the actual lane. Release holder, await the unique queued resource resume (grant already acquired) while sibling remains held. For failure, release sibling then its Return selector throws and FailExecutionBoundary publishes Failed without signalling the execution token; require zero target Transferred observations (not only zero body/final slots) while live control requires exactly one. For public cancel/terminate, enqueue the real request while sibling stays held, and await cancellation of the exact acquired execution token captured at Acquired before releasing that earlier lane item. These rows test pre-item queue-token cancellation and unused private return, not the scheduler's terminal recheck. Assert the selected terminal status stays stable, no victim body/map transfer, slots zero and continuation settlement. Live adjacent case dispatches once. A notification alone is never used as consumer hold |
| T05 actual outer resume failure (two rows) | Pool/throttle; throw a known error in the held post-transfer observer on a live grant. On-lane cleanup releases the still-unconsumed map lease, outer catch publishes the selected failure, slots return to zero and receipt settles. No unsupported normal release-failure injection |

For T02 the parent parks at a final real event boundary so wrong early B dispatch
does not cancel the still-pending new B waiter and obscure the intermediate oracle.
The first completion is unambiguous because holder B has not released. Read-only
coordinator snapshots complement invocation counts. For T03 the producer hook is
deliberately held after enqueue while the consumer advances; a separate real lane
owner/post-transfer hold prevents the newer consumer from passing the tested cut.

Public cancellation before grant remains credited to E02/ownership cases. The
terminal Return-selector schedule isolates actual terminal publication after the
outer precheck while the queued resume's execution token remains unsignalled, thus
tests the source's lane recheck rather than merely queue-token cancellation. Record
that token's cancellation state and require zero Transferred observations: dropping
the scheduler recheck can otherwise install a map lease yet still hit the adapter's
separate terminal return, leaving body/final-slot oracles falsely passing. The
operator rows instead prove actual linked execution-token propagation using the
exact token passed into the queue; a separately linked test token is not equivalent.

## Finite protocol and independent contract

Add a small `ephemeral-resource-grant` model only for the remaining seam: one fiber,
one/two concrete block objects, one/two resource kinds, a holder for each required
resource, old/new continuation tasks, at most one private or map-held grant per
continuation, and an optional terminal lane item. Separate availability notification,
actual grant, outer check, queue, owning-lane block check, map transfer, first physical
consumption and private/on-lane cleanup. Record the old continuation's producer
return separately from completion of its lane work. Include a saved old block and
a freshly allocated replacement with equal text but distinct generation identity.
The abstraction imports the actual compiled rollback/re-entry witness; it does not
model the full timer or join machine.

Independent properties derive exact grant resource/block authorization from raw
request/admission history; physical protection from actual body plus holder demand;
event fidelity from external ingress and actual first admitted context; conservation
and single release from grant/release owner sets; terminal fencing from actual
terminal-before-lane order; and settlement from remaining private/map/work owners.
Normal profiles include original and replacement/consecutive-generation layouts.
No fairness/progress assumptions, arbitrary arrivals or durable/FIFO guarantees.
Preserve deadlock checks and independent required-internal enabledness. Witnesses
must pin actual ordered intermediate cuts, not state coexistence.

Targeted model controls restore the three candidate defects, omit unused private
grant release, treat a notification as a grant, bypass terminal fences at their
source-reachable cuts, or publish settlement with an owned continuation. Named
property violations only. Isolated C# controls restore each repaired statement and
rerun the discriminating T01/T02/T03 rows, retaining specific red diagnostics and
adjacent positive controls, source/test hashes and exact restoration.

## Validation and closeout

The outer IsTerminal prequeue check is an optimization with downstream fences;
removing it alone may correctly preserve all safety properties. Retain a positive
control for that redundancy. Distinguish cancellation before LaneWorkItem invokes
its operation, scheduler terminal rejection before map transfer, exact-block
rejection inside the callback, and RunUntilBoundary's terminal return after transfer.
The model's no-map-transfer-after-terminal property checks the scheduler boundary;
a business-after-terminal red must bypass both relevant downstream fences and be
labeled as a combined control. Do not credit a redundant guard removal as an
externally observable dispatch defect. The Transferred observer counts provide
the precise intermediate C# oracle.

Astra reviews this design before implementation. Establish actual deterministic
reds, then show ranked falsifiable hypotheses and test one source change at a time.
Any infeasible candidate is reclassified from evidence, not asserted as a defect.
If a new seam or bound is needed, return that change to Astra. Broader timer rollback
payload/producer composition remains E06; this case covers exact resource block and
grant authority across the concrete re-entry it exposes.

After fixes and model correspondence review, sync master at coherent checkpoints
and every 30 minutes. Maintain the exact compiled inventory and package/source
provenance required by guards without rewriting historical approval artifacts.
Run full ephemeral tests, relevant guards (including shutdown), focused model
profiles, and all actual regression/negative controls on a coherent checkpoint.
Retain exact source/results/TRXs and portable evidence. Obtain Astra's final review
and commit E04 before E05. Record any supported residual explicitly under its owning
later case; the area cannot close with an unresolved required safety gap.
