# E03 — shutdown admission and stable quiescence design

Date: 2026-11-27. Status: implemented and independently reviewed by Astra 6.2.
The [pre-implementation verdict](E03-astra-design-review.md) retains the original
approved design hash. [Implementation evidence](E03-implementation-evidence.md),
[crosswalk](../ephemeral-shutdown-quiescence/crosswalk.md) and
[final review](E03-astra-review.md) record the refined atomic cuts, factored model
bounds, actual results and final artifact hashes.
Entry HEAD `df566d961ad463fa139fae4f851d74ceaebca864` on
`codex/ephemeral-tla-coverage-plan` integrates master
`2e1afcc2f70e71e6554074a785984c8ccb64b121` (DAG journey/idle worker changes).
The merge adds no ephemeral/core source changes; inventory totals are reconciled
to 434 physical files / 1,808 declarations and 278 active / 1,120 declarations.
The owner authorized automatic sequential E03–E08 completion, preserving review
gates, evidence and periodic master synchronization. Durable implementation stays
outside this area.

## Question, requirements and existing credit

Can Completed be observed in a transient ownership gap, while an admitted init,
physical attempt, entered callback, successor handoff or dependency-using timer
cleanup still needs the host? Can observer interruption or an accounting fault
discard the shared proof?

Owning requirements are [atomic admission closure](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-host-shutdown-closes-admission-atomically),
[stable host-wide quiescence](../../../openspec/specs/management-and-querying/spec.md#requirement-completed-ephemeral-host-shutdown-proves-host-wide-quiescence),
[truthful incomplete ownership](../../../openspec/specs/management-and-querying/spec.md#requirement-incomplete-ephemeral-host-shutdown-preserves-truthful-ownership)
and [one irreversible stop](../../../openspec/specs/management-and-querying/spec.md#requirement-repeated-ephemeral-host-shutdown-observes-one-irreversible-stop).

Current compiled fixtures already cover most runtime schedules. Credit their actual
assertions instead of cloning them:

| Existing declaration(s) | Existing credit |
|---|---|
| `HostShutdownTests.InitializedPendingStart_IsAcceptedDuringClosed_WithoutCancellingItsBody`, `QueuedPreInitStart_IsRefusedAtClosed_WhileInitializedStartDrains`, `ShutdownOwnershipTests.AdmittedInit_RemainsOwnedBeforeAnInstanceExists_AndOnlyStoppingAbortsIt` | Outer start admission, later Init gate, pre-instance ownership, Closed drain versus Stopping refusal/abort |
| `ShutdownDrainTests.Closed_*`, `DelayedApplicationStoppingCallback_StillClosesAdmission_WithoutStoppingAcceptedWork` | Closed is not Stopping; delay/retry/events and output waits can drain, application token closes admission even if its callback is delayed |
| `HostShutdownTests.Stopping_PreHandleAttempts_AreAbortedAndJoinedPhysically`, `ShutdownOwnershipTests.ALogicalTimeout_DoesNotLetShutdownForgetPhysicalWorkOrCapacity` | Root/branch/item and retention/capacity variants, late physical ownership after logical timeout |
| `AThrowingOrBlockedStepTimeoutHandler_CannotEscapeTheTimer_AndRemainsJoined`, `LogicalTimeout_CannotDisposeTheSourceBeforeAllQueuedCancellationHandlersReturn`, `FirstCancellationDispatch_IsJoinedAcrossRepeatedRequests_EvenAfterBodyReturn` | Real cancellation handlers, first dispatch lifetime, retained sources and throwing callback containment |
| `AnAdmittedPinnedOperation_IsJoinedThroughItsReturnOrNormalTerminalError`, `CommitNotificationAndLaneTail_AreOwnedUntilTheirCallbacksReturn`, `CompletionHandoffs_AreJoinedAfterTheirLogicalOperationEnded` | Pins, commit callbacks, lane tail, retry/resource/timer completion obligations |
| `CancellationOfOneObserver_DoesNotCancelOtherObserversOrTheSharedJoin`, `AdmittedObservationCancellation_IsDetached_AndDeadlineUsesMonotonicClock` | Observer isolation and deadline, repeated shared result |
| `ShutdownBoundaryTests.DependencyUsingObserverCleanup_IsOwnedBeforeCompleted_AndCannotEscapeAsAnException`, `AccountingFailure_IsStickyAndRetainsAPositiveFaultObligation`, `AdmissionBudgetClockFailures_ReturnStickyIncompleteInsteadOfLosingTheStop` | Cleanup/accounting/setup failure fails closed with positive fault obligation |
| `Completed_DoesNotReadTheClock_OrEnterStaleTimerCallbacks`, `Completed_RejectsStartsAndTypedIngressBeforeInvokingPayloadCode`, `HostShutdownTests.EmptyHost_CompletesAndCachesTheCompletedObservation` | Cached detached result and post-completion rejection before dependencies/payloads |

No existing fixture deliberately blocks a successful observer-timer Dispose at the
stable-zero handoff. Existing callback tests primarily exercise cancellation/step
handlers; add a controlled real retention sweep that entered before producer seal.
E02 supplies per-instance physical/callback/capacity-release correspondence; it is
not a whole-host completion proof.

## Source boundaries to preserve

* `EphemeralHostLifetime.AdmitStart` owns the outer call under the shared gate.
  Facade/engine check RequireOpen again on the lane before user Init. Init admitted
  before closure can finish afterward; initialized units may accept while Closed.
  `TryAccept` checks Stopping under that same visibility gate. An uninitialized
  refused start is distinct from an initialized provisional abort. Acceptance and
  abort cannot both win.
* Open → Closed → Stopping and direct Open → Stopping are valid. Stopping seals
  callback admission and execution gates, then one independently owned stop worker
  cancels/seals producers and snapshots/fences instances. That worker may return
  while a still-owned pre-instance init or late body exists. An empty registry is
  not quiescence.
* Gate admission and actual body entry are distinct. Already-admitted user code
  may enter after Stopping. A required cancellation dispatch can also begin after
  Stopping under its predecessor's ownership. Only new gated timer/sweep admission
  uses TryEnterCallback and is forbidden after Stopping.
* Every real host Lease release decrements, checks zero, takes registered observer
  timers and either marks done or acquires a timer-cleanup successor under ONE gate.
  Actual timer Dispose is outside the gate in QueueTimerCleanup. Do not split the
  real zero-test/cleanup-acquisition boundary into an invented race.
* Observer finally Remove/Take/Own competes for the same timer under the same gate.
  A timer is taken once. Armed observation timers are not lifetime-long host leases;
  their setup, reporting and dependency-using cleanup are temporarily owned.
  Waiting observers and the coordinator root do not count as join work.
* Fault() is idempotent and retains one permanent proof obligation. Returning from
  user handlers is not an accounting fault. Observation precedence after admission
  is fault, stable done, local cancellation, deadline. Pre-admission validation and
  precancellation remain separately covered by existing C# tests.

## Proposed finite protocol and independent contract

New `verification/tla/ephemeral-shutdown-quiescence/` with protocol module,
independent contract, profiles, README and source/test crosswalk. No production seam
or repair is proposed. Bound: one outer start and unit, one physical admission/body,
one gated entered sweep/timer callback, one terminal successor handoff, one finite
observation timer and two stop observers (one finite, one infinite). Normal and
accounting-fault safety profiles are separate. Safety only; no fairness or forced
callback/body/timer/cleanup return.

Track a set of actual abstract host leases separately from work-stage/history
fields. Derive required owners and dependency demand from those work stages in the
contract, rather than checking the counter against a copy of itself. Model counts
are conserved abstract obligations, not exact C# PendingWorkCount cardinalities.
Use distinct admission/Init return/accept-or-abort/start return; physical admission/
body entry/return; gated callback entry/return. Bind the terminal successor to
`SignalTerminal`: its gate-protected terminal publication acquires a handoff while
the active owner still exists; outside that gate DispatchCancellation acquires the
first-dispatch owner before handoff and active-owner release. A terminal-publication
state therefore already owns the handoff; the next interval selects/acquires the
dispatch successor under that predecessor, then releases handoff/active ownership.
The demanded dispatch remains independent of the lease set even if a mutation
releases its predecessor too early. This is one representative concrete handoff,
not a claim that all notification/cleanup implementations have identical stages.

Observer admission and first-stop selection temporarily own their setup; a single
worker is acquired before predecessor release. Timer setup is a separate owned
stage with an OwnUnlessDone fast path. The finite timer has armed, cleaning and
disposed states; either stable-zero release or observer-finally atomically takes
it and owns cleanup, and external Dispose return finally releases cleanup.
Observer reporting is temporarily owned; passive waiting is not. An observer's
decision records raw fault/done/cancel/deadline flags, and the contract independently
derives the required result from those flags. Cancellation cannot mutate shared stop.
Permanent fault history is separate from the mutable fault flag/sentinel.

| Property | Obligation / challenge |
|---|---|
| SQ01 structure and internal enabledness | Finite types, exclusive lifecycle stages, ownership domain and independently required local enabled work; explicit resting self-loop only after Completed or after faulted real work/observer reporting drains to the permanent sentinel; deadlock checks retained |
| SQ02 admission | New Init/start/callback gates only when permitted; distinguish body admission from later entry; no resurrection after done |
| SQ03 acceptance authority | At most one accept/abort outcome, Closed acceptance allowed, Stopping acceptance refused |
| SQ04 ownership conservation | Required physical/start/callback/handoff/setup/report/cleanup owners remain present at their source cuts |
| SQ05 stable completion | Completed implies no live dependency demand, producers sealed, worker returned, no outstanding actual leases/timer cleanup or lost proof |
| SQ06 observer decisions/isolation | Independent recorded-decision precedence; a local cancel/deadline cannot abandon/reopen the shared stop or affect another observer's flags |
| SQ07 sticky proof / irreversible stop | Fault history requires a permanent sentinel and no Completed; at most one stop worker; no transition reopens admission |

Essential ordered witnesses: Closed acceptance/drain; direct stop; admitted pre-init
work while registry empty and stop worker returned; acceptance before stop; physical
body entry after its earlier admission and later Stopping; entered callback survives
seal; successor becomes final owner; stable-zero timer-cleanup handoff; observer
detach timer cleanup; one cancelled and one live observer; stable Completed beats
an admitted observer's cancellation/deadline; finite Incomplete with held work;
sticky accounting fault. Witnesses prove reachability, not progress.

Model negative controls: predecessor release before successor ownership (must
actually expose premature Completed); omit entered callback accounting (same);
mark done despite owned timer cleanup; let local cancellation abandon shared stop;
clear fault/sentinel after proof loss; accept a provisional start after Stopping;
admit a fresh callback after Stopping. Check the named contract property plus types,
never credit parse errors, unrelated violations or timeouts.

## New deterministic C# schedules

New compiled `Shutdown/StableQuiescenceTests.cs`, two Theory declarations / six
expanded rows. Keep all dependency waits outside host/visibility gates, release all
barriers in finally and await actual callback/cleanup return before disposal.

| Test | Controlled schedule and assertions |
|---|---|
| T01 held observation-timer cleanup (four rows) | Real EphemeralHostLifetime with one held stop worker, finite observer and infinite live observer; controlled TimeProvider timer whose Dispose signals entry and blocks. Choose stable-zero timer taking versus cancellation-detached observer finally. Cross each with Dispose success/failure. Once Dispose is entered, release other work, require live observer pending and zero-budget observation Incomplete with positive ownership. Release Dispose. Success gives cached Completed without further dependency reads; failure gives sticky ShutdownFaulted with positive count, including a later observation. Exactly one timer Dispose, one stop invocation; both paths take timer under the real gate |
| T02 entered retention sweep (two rows) | Real EphemeralRetentionCoordinator with host, manual timer and clock whose first Enforce GetTimestamp signals entry and blocks. Fire on task, then stop/dispose producer; hold the real stop delegate after producer disposal with a separate barrier. With both worker and sweep held, a zero-budget observation must capture exactly two pending obligations before temporary reporting ownership; early callback-release mutation captures one. Release worker and wait, bounded by Guard, for repeated gate-synchronized zero-budget observations to show exactly one remaining callback owner (a count/completion predicate, not elapsed-time ordering). A later manual trampoline is rejected without another clock read/rearm. Release first clock call normally or throw. Normal callback return permits Completed; thrown dependency yields retained ShutdownFaulted. Callback task is awaited; rearm count does not increase after producer disposal |

Two isolated C# controls are required: (1) in stable-zero Release acquire cleanup but
incorrectly mark done immediately, detected by T01 stable-zero rows while Dispose
is held; (2) release the sweep's callback host lease before Enforce, detected by T02
normal row's exact two-owner cut while worker and sweep are independently held.
The latch inside the stop delegate alone is not credited as proof that its host
lease released; the later exact-one snapshot establishes that positive cut. Run only the discriminating positive
rows in a detached task-owned checkout, retain specific assertion diagnostics and
restore exact source bytes. No hangs/cleanup cancellation count as mutant success.
Sticky-fault and observer-isolation controls additionally exist in the model and
the actual failure paths are exercised by T01/T02 and credited existing C# tests.

## Review and closeout

Obtain Astra design approval before implementation. Add only justified evidence,
update exact inventory/task counters for the new compiled source, retain the retired
866-row ledger/digest, and extend runner provenance for this module. Fetch master
at design/review/checkpoint boundaries and every 30 minutes during active work.
After a coherent implementation checkpoint, run all normal/witness/mutation profiles,
the complete ephemeral suite, inventory/task/corpus plus relevant shutdown guards,
and both isolated production controls. Retain logs, copied model inputs, TRXs,
source/test digests and a portable case archive. Have Astra review source/action
correspondence, all expected traces, test identities/diagnostics and retained bytes.
Commit E03 closeout before starting E04. Model/coverage problems are corrected before
credit; an actual runtime defect requires a deterministic regression before repair.
