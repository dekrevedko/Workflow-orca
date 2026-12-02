# E02 — retry authority and physical capacity design

Date: 2026-11-27. Status: implemented and independently reviewed by Astra 6.2.
The [pre-implementation approval](E02-astra-design-review.md) records the original
design hash; [implementation evidence](E02-implementation-evidence.md) and the
[final review](E02-astra-review.md) record the merged checkpoint and qualification.
The public cancellation API shorthand below has been corrected to its actual name.
Branch `codex/ephemeral-tla-coverage-plan`, HEAD
`11c87c20310923c8b548a997a8e70e8bfb718024`. Initial fetch/merge found master
`a8c89472d3f87c550b8489eebdb546d29893562b` already integrated. Recheck master
at review/checkpoint boundaries and at least every 30 minutes during active work.

## Question and existing credit

Can an expired attempt publish into its retry, release a different owner's capacity,
consume retry budget while waiting for capacity, or make settlement appear complete
while its old body, wrapper, cancellation handler or release continuation remains owned?

E01 already verifies local result/deadline election; E02 consumes that selected outcome
as an abstraction and models only the retry/ownership seam. It does not multiply
the full election state space by the new protocol. Deterministic authored C# schedules
exercise the actual election and retry together. This is a safety-only case; arbitrary
user work, callbacks, timer delivery and competing waiters need not progress.

Current compiled tests provide useful but narrower evidence:

| Existing test | Credit / gap |
|---|---|
| `PhysicalOwnershipTests.RetryWinner_DoesNotHideTheTimedOutOlderPhysicalAttempt` (two retention rows) | A retry completes while the older body remains active; eviction is refused. Does not assert stable exact operation ID, ordinals, old/new state markers after late return |
| `PhysicalOwnershipTests.TimedOutPhysicalAttempt_HoldsItsSlotUntilAnotherInstanceCanEnter` | Another instance waits for old physical capacity after timeout; E00 records its actual asserted behavior. No inferred retry-vs-wrapper or release-wrapper boundary credit |
| `ResourceGovernanceTests.StepTimeout_DoesNotRunWhileWaitingForNamedStepPermit` | Acquiring capacity precedes computing attempt timeout; capacity wait is not a step timeout |
| `ContinuationOwnershipTests.TerminalUnit_WaitsForRetryGrantOrTimerCompletion_ThenCannotBeResurrected` retry rows | Termination during delayed failed backoff prevents another dispatch and waits for the real retry continuation. Does not replace a public RequestCancellationAsync schedule |
| `OriginalStepFailureTests.FinalRetry_SelectsActualObjectAndPreservesUserInvocationWrapper` | Timely failed policy retries preserve the selected original object; no stable-coordinate/late-timeout marker assertion |
| E01's 81 election / six settlement rows | One-attempt election and cause, late body fencing and receipt. Does not establish retry admission or physical capacity conservation |

Excluded `DeadlineExecutionTests` and legacy reducer fixtures receive no execution
credit. Public scope is root/branch/item business steps, transient pools and exact
step-type throttles. Durable leasing, FIFO, replay after process death, item-admission
conservation, global host shutdown and external-effect exactly-once are excluded.

## Authority and source cuts

Requirements: [retry and timeout semantics](../../../openspec/specs/workflow-authoring/spec.md#requirement-workflow-wait-and-step-timeouts-have-distinct-authoring-scopes),
[stable operation identity](../../../openspec/specs/workflow-contracts/spec.md#requirement-step-operation-identity-is-stable-and-opaque),
[deadline verification](../../../openspec/specs/quality-and-verification/spec.md#requirement-deadline-and-operation-identity-semantics-are-executable),
[physical capacity protection](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-saturation-parks-the-exact-owner),
[exact step throttles](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-hosts-may-cap-concurrent-step-body-execution),
[physical settlement](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-physical-settlement-is-independently-observable).

| Boundary | Source and model meaning |
|---|---|
| Physical admission | `InMemoryExecutionStateAdapter.ExecuteStepAsync` acquires governance before creating context, next ordinal and deadline. Failed acquisition parks the exact fiber and does not invoke the body or increment policy budget |
| Detached attempt | The current committed state is copied into the admitted attempt; only selected successful result can replace committed state. A returned/thrown failure or expired body cannot publish marker 99 |
| Retry transition | `BlockForRetry` retains LogicalOperationKey, stores the completed ordinal and either requeues immediately or creates an exact blocked retry with fixed not-before. A later successful admission exposes ordinal two, same ID; no ordinal is allocated by a mere wake |
| Ordinary result return | Adapter awaits the physical wrapper. It can compute a retry/advance before await-using disposal, but that same lane cannot dispatch the next body before the method returns and its local lease is disposed |
| Timeout transfer | Timeout can be consumed before or after physical wrapper completion. `GovernanceLease.RetainUntil(physicalAttempt)` transfers disposal to that exact lifetime-wrapped task, which includes WorkCompletionPending(PhysicalAttempt). Already-completed tasks may release synchronously |
| Physical capacity release | `ReleaseAfterAsync` decrements the exact granted pool/throttle under the coordinator gate after the wrapped task settles, swallowing an already-fenced physical error. Repeated Dispose is idempotent and cannot release a successor owner's slot |
| Release continuation lifetime | WorkCompletionPending(CapacityRelease) happens after decrementing the slot. It may remain owned while a retry/rival acquires the freed slot. It must not be modeled as physical occupancy |
| Cancellation callback | CancellationScope and DispatchCancellation own handler execution independently. A callback may outlive body/wrapper and slot release. Body teardown must use registration.Unregister rather than synchronously disposing a held callback registration |
| Empty governance lease | Empty.RetainUntil does not await a physical task. Project its empty release wrapper out of the capacity-free model; do not impose a false physical-before-empty-wrapper ordering. Real physical ownership still prevents settlement |
| Notification / cancellation | Governance availability is permission to recheck, not a grant or FIFO guarantee. GovernanceWaitStarting fires after a failed acquisition but before wait-depth accounting: it proves failure, not a stable WaitDepth sample. Public cancellation of a queued retry fences later dispatch |

Source paths above are in `src/OrcaCore.Engine.Ephemeral/Execution/` or
`Governance/ResourceGovernanceCoordinator.cs`. No new production seam is proposed.

## Small finite model

Proposed separate `EphemeralRetryCapacity.tla` and independent contract module under
`verification/tla/ephemeral-retry-capacity/`. Reuse E01's verified selected-outcome
contract, not its detailed lock/hook machine. Profiles choose budget one/two,
zero/delayed backoff and capacity-free/capacity-one layouts. A capacity-one profile
may include one distinct rival. No unbounded request stream or fairness is required.

One logical victim occurrence has at most two admitted policy attempts with distinct
result markers (initial 17, successful attempt one 11, successful retry 22, stale
physical marker 99). Record admitted context IDs/ordinals, selected outcomes, accepted
logical decisions and detached input markers. Include returned ineligible failure
and timely success as single-attempt budget-two controls. Body return, physical wrapper settlement,
exact local/retained lease disposal, release-wrapper completion and callback return
are separate transitions. Elected timeout may occur with body running or wrapper held;
timely failure/success is consumed only after physical wrapper settlement. A queued
retry may be cancelled before second physical admission. Rival work is independent
of victim settlement. Progress by the rival is never required.

Keep an explicit grant-owner set, active physical count and per-owner grant/release
history; a counter equaling its own copied counter is not an oracle. Protection checks
also require a real admitted governed attempt's lease while its wrapped task remains
unsettled. Model ordinary await-using lane return so another attempt on that lane
cannot dispatch before local disposal. Track physical and callback/release lifetime
obligations separately; receipt may be published only after terminal logical state
and disappearance of every modeled victim obligation.

| Property | Independent obligation |
|---|---|
| RC01 Types/structure | Bounded types and legal ownership/phase relationships; no unexpected internal wedge masked by a general idle loop |
| RC02 CoordinatesAndBudget | One stable victim operation ID; admitted ordinals are one then two; second admission follows one committed eligible failed outcome and budget permits it; failed grant/wake consumes no ordinal or policy budget |
| RC03 AuthorizedState | Derive the oracle from the E01-selected outcome input and admitted trace, independently of the implementation's accepted-history or committed marker. Committed state and each detached input agree with that oracle; failed/expired physical work never publishes. Terminal outcome cannot be replaced by stale return |
| RC04 CapacityProtection | Capacity-one count never exceeds one and equals actual unreleased grant identities; every protected admitted attempt owns its exact lease until wrapped completion. No physical overlap with a shared capacity-one slot |
| RC05 ExactRelease | Each grant releases at most once; old disposal cannot decrement or remove another owner's reservation. Empty layout promises no slot ownership |
| RC06 SettlementSound | Receipt implies victim terminal and no owned body/wrapper/cancellation/release-continuation work; idle or logical success alone is insufficient |
| RC07 QueuedCancellation | Once cancellation commits before attempt two admission, that retry cannot dispatch or publish, including delayed/stale wakeups |

Witnesses must preserve order, not just coexistence: free-layout retry wins before old
return; governed retry fails admission while old body is running; old body returns but
wrapper is still held and retry remains blocked; grant releases then retry/rival enters
while release-wrapper or callback remains owned; delayed backoff opens without old
physical settlement; cancellation beats a ready retry; ordinary failure retries from
17; budget-one timeout fails without attempt two; old late throw preserves winner.

Seeded model faults: replace operation ID on retry (RC02); allocate budget on failed
grant (RC02); stale/failed state publication (RC03); release before wrapped completion
while keeping the ledger internally consistent (RC04); old second disposal stealing
successor occupancy (RC05); logical-terminal-only receipt (RC06); ignore queued
cancellation and dispatch (RC07). Restrict controls only as necessary to isolate their
named fault; never restrict normal profiles to make them pass. Each must produce the
specified property violation and intended trace; parse errors or unrelated violations
do not qualify. Add a direct capacity-limit-bypass control if it independently probes
RC04 beyond the early-release fault.

## Deterministic C# schedules

Use a new compiled `RetryCapacityTests` fixture, existing internal observation seams,
controlled time and task/barrier rendezvous. Await the actual admitted/parked boundary
before advancing a delayed retry clock. Release all held work in finally, observe old
faults and await passive settlement before dependencies are disposed. Timeouts guard
hangs only. Exact data expansion may be reduced when assertions are redundant, with
the final crosswalk recording every credited row.

| Test | Proposed schedule / assertions |
|---|---|
| T01 free overlap | Root/branch/item × zero/delayed backoff × late return/throw × old return before/after retry success. Attempt one mutates its detached marker to 99 after timeout; attempt two must start from 17, expose same operation ID and ordinal two, commit 22 exactly once. Hold retry body as needed to reach both orders. Final state/output, cause and receipt remain correct after old settlement |
| T02 governed retry | Exact-type throttle and transient pool × zero/delayed backoff × late return/throw. Timeout old attempt, observe real failed next grant, hold old body then WorkCompletionPending(PhysicalAttempt). Retry does not enter in either interval. Release wrapper, retry enters with same operation ID/ordinal two from 17 and commits 22. Existing timeout-before-grant clock rule remains credited |
| T03 rival conservation | Governed victim retry waits; commit its public cancellation before adding a distinct rival so no FIFO assumption chooses the next owner. Rival stays blocked until old wrapped task releases; stale Dispose/release cannot disturb rival. Assert all observed context identities differ across distinct instances; use direct coordinator Snapshot checks for exact lease bookkeeping |
| T04 ownership component handoffs | Use the real lifetime, CancellationScope and coordinator/lease with references to the actual PhysicalAttempt, CapacityRelease RunAsync and CancelAsync tasks. Initialize and accept before terminal; use a separately controlled parent token. Register a held handler; body returns with Unregister. Hold physical wrapper, then release it and acquire a distinct rival once the slot is free. Two rows isolate the final owner: await the capacity-release task before asserting callback-only settlement pending; conversely await CancelAsync before asserting release-wrapper-only settlement pending. Release last owner and await FinalSettlement while rival still owns its separate grant. These are component assertions, complemented by public engine retry schedules, not a claim that an in-hook notification proves its wrapper returned |
| T05 queued cancellation | Public RequestCancellationAsync during delayed backoff and during governed retry parking (zero/delayed). Commit cancellation before wake/release; advance time/release old work; no second body, no new ID/ordinal or state publication, terminal cause remains cancellation and receipt tracks remaining physical work |
| T06 budget / failed-state controls | Budget one/two × first returned eligible failure/thrown eligible failure/timeout × zero/delayed backoff. Add budget-two returned SFE-TYPE-E02 (actual IsRetryEligible prefix exclusion) and timely-success controls. Record every context; excluded failure/success must stay at one invocation after time advances, with unchanged selected cause/state. Budget one has one policy attempt; budget two has one eligible retry with same ID/ordinal two. Failed 99 never becomes retry input; original failure and synthesized timeout remain distinct |
| T07 exact lease component | Real coordinator/lease, capacity one. Transfer lease to a held task; automatic and repeated Dispose do not release early. After task settles, acquire successor lease, then old repeated Dispose changes neither successor occupancy nor ability to grant. Snapshot + per-owner independent entry/release observations check conservation, not just returned booleans |

The public engine cases and direct lifetime/coordinator cases complement each other; do not
claim the component owns the engine's private coordinator. Logical path/item slots
are not measured by a physical occupancy Snapshot. Existing root/branch/item E01
tests remain intact.

At least two isolated production-source negative controls should prove the assertions
can detect early RetainUntil release and replacement of LogicalOperationKey on retry.
Use a task-created detached checkout, preserve exact test/source hashes, inspect the
named failure diagnostics, and restore source bytes in finally. These deliberate
faults are not claims of product defects. Any real defect requires a minimized failing
C# schedule before a scoped fix; involve the existing owning requirements.

## Review and completion

1. Astra 6.2 approves this design against synced source before implementation.
2. Implement the bounded model, named profiles, crosswalk and missing tests; extend
   the shared runner's E01 provenance branch to include E02, its requirements and
   changed inventory inputs. Update active file/declaration accounting without
   changing retired evidence/disposition policy.
3. Freeze an implementation checkpoint after syncing master. Complete normal TLC
   searches, ordered witnesses and expected-property mutations; run complete ephemeral
   suite and affected inventory/task/corpus guards. Keep normal and seeded red results
   separate and retain exact expanded test identities and source inputs.
4. Astra reviews source correspondence, traces, C# schedules and seeded diagnostics;
   resolve material findings and rerun affected checks. Retain a portable archive,
   compact evidence manifest, case report and independent review under this case area.
5. Sync again, mark E02 complete only after approval, commit, and leave E03 pending.
   No hosted CI, liveness or broader product-support qualification is inferred.
