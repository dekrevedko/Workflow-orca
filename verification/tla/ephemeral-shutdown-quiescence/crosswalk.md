# E03 source and executable crosswalk

Owning requirements: [admission closure](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-host-shutdown-closes-admission-atomically),
[stable quiescence](../../../openspec/specs/management-and-querying/spec.md#requirement-completed-ephemeral-host-shutdown-proves-host-wide-quiescence),
[truthful incomplete ownership](../../../openspec/specs/management-and-querying/spec.md#requirement-incomplete-ephemeral-host-shutdown-preserves-truthful-ownership)
and [repeated observation](../../../openspec/specs/management-and-querying/spec.md#requirement-repeated-ephemeral-host-shutdown-observes-one-irreversible-stop).
Source symbols are under `src/OrcaCore.Engine.Ephemeral/`. Existing tests are in
compiled `Shutdown/HostShutdownTests`, `ShutdownDrainTests`, `ShutdownOwnershipTests`
and `ShutdownBoundaryTests`; exact case names are retained in the evidence TRX.

| Obligation | Actual source / model boundary | Executable evidence |
|---|---|---|
| SQ01 structure and required enabled work | `Hosting/EphemeralHostLifetime` uses shared gate and conserved Lease; model separates setup, reporting, observer finally and queued cleanup; resting fault sentinel cannot conceal required local work | New controlled component cases and existing shutdown guards; final normal profiles retain independent internal enabledness and deadlock checks |
| SQ02 admission | Facade/engine AdmitStart, lane RequireOpen before Init; RequireExecution before physical dispatch; TryEnterCallback rejects Stopping. Actual user entry can follow successful gate admission | Existing queued/pre-instance Init tests, Closed drain tests, Stopping_PreHandleAttempts matrix and post-Completed stale trampolines; new sweep tests assert no clock read/rearm by rejected callbacks |
| SQ03 accept or abort | `EphemeralInstanceLifetime.TryAccept` shares visibility gate, rejects Stopping, permits Closed; `TryBeginAbort` and owning-lane terminal fence protect unpublished units | InitializedPendingStart and AdmittedInit rows distinguish Closed acceptance from Stopping abort; existing authoritative-error test preserves caller error when shutdown races |
| SQ04 ownership conservation | Instance Initialize, Own/WorkLease/CallbackLease; lane admission/tail; SignalTerminal acquires handoff under active owner, DispatchCancellation owns successor before predecessor release. Model keeps demanded dispatch separate from actual leases | Existing commit/lane-tail, completion handoff, first cancellation dispatch and physical/late-work rows; new component tests verify actual last-owner counts |
| SQ05 stable completion | Host Release decrements, checks zero, takes observer timers and acquires cleanup under one gate. QueueTimerCleanup disposes outside gate; ReleaseObservationTimer has separate Remove/Take/Own section | New `ObserverTimerCleanup_RemainsOwnedAcrossEitherTakePath` four rows hold Dispose, assert Incomplete with one cleanup owner, then cached Completed or sticky fault. PrematureTimerDone C# mutant fails both stable-zero rows; both observer-finally controls pass |
| SQ05 entered callback remains joined | Retention Sweep owns TryEnterCallback lease before clock Enforce, seals rearm after disposed; stop worker's return cannot stand in for callback return | New `EnteredRetentionSweep_OutlivesProducerSeal_AndOwnsItsFinalReturn` two rows prove worker+sweep count two while independently held, then exact one after worker release, no stale trampoline read/rearm, then Completed or retained fault. IgnoreEnteredSweep mutant reports one instead of two in both rows |
| SQ06 observer isolation and precedence | StopAsync validation/cancellation precede admission. ObserveAsync one shared worker, independently owned setup/reporting, observer-local interrupted signal and cancellation registration; fault/done/cancel/deadline order under gate | Existing observer-cancellation/deadline/isolation rows and cached fast-path validation; new finite/infinite observer cleanup cases. Model oracle uses separate external input histories; cross-observer and invented-deadline reds challenge it |
| SQ07 irreversible stop and fault | Fault idempotently retains sentinel; host closed/stopping state is irreversible; loss of registry/sealing/cleanup proof is distinct from returned user callback error | Existing sticky accounting, clock setup and timer-disposal fault tests; new held cleanup/sweep fault rows; all final fault-mode safety searches plus sticky-fault witness |

New tests have two Theory declarations and six expanded rows in
`tests/OrcaCore.Engine.Ephemeral.Tests/Shutdown/StableQuiescenceTests.cs`. They use
real internal lifetime/coordinator objects and controlled dependencies. They are
not described as authored public host flows. Existing 135 shutdown rows supply
complementary public/engine schedules and remain compiled; no excluded suite is
re-enabled.

The exact-two sweep cut holds the stop delegate after producer disposal and the
sweep inside its first clock call. StopAsync(Zero)'s captured count precedes its
temporary reporting lease, so exactly two real host owners must exist. A latch
inside a delegate is not proof its worker lease released. The subsequent bounded
count predicate waits for a gate-synchronized snapshot of exactly one; only then
is the final callback-owner cut credited. The intentional mutation fails at the
earlier exact-two assertion, independent of worker scheduling.

The timer tests create one finite observation timer and one passive infinite
observer. Stable-zero taking and cancellation-detached finally taking are controlled
separately. Dispose is held outside the host gate, so a zero-budget observer can
inspect positive ownership and the live observer cannot complete. Releasing Dispose
permits completion, or its deliberate failure becomes a permanent proof obligation.
On successful completion, repeated stop rejects any subsequent clock read.

## Projections and exclusions

The lease set is an abstract host ledger, not a copy of PendingWorkCount nor a
count of unique bodies. Independent work-stage demand includes a pending dispatch
even when a mutation drops its predecessor before acquiring successor ownership.
SignalTerminal's terminal publication and handoff Own remain atomic. The final
handoff and active-owner releases are projected to the last predecessor release;
dispatch ownership already exists, so their intermediate count cannot enable a
new stable zero. Physical completion stands for the E02-owned wrapped work, not
merely a business method return.

Observer timer registration and later setup-lease disposal are distinct actions.
The reporting notification lease disposes before outer finally, through a separate
gate acquisition. Its last release can take all registered timers and acquire a
cleanup lease; outer finally then safely observes a previously taken timer. All
zero-test/Take/cleanup-Own operations within a single source gate section remain
atomic. This distinction is present in both source paths and the report-zero witness.

Three layouts retain each of start/physical/gated-callback work with a finite timer
and two observers, with and without injected accounting failure. They do not cover
simultaneous physical plus gated callback. Worker return before a visible unit fence
is a conservative model overapproximation; real StopOwnedWorkAsync awaits visible
fences. Pre-instance ownership after a registry snapshot is source-reachable.
The model does not require fairness, worker scheduling or eventual callback/user
return, and its positive witnesses never imply liveness. A permanently faulted
rest state is intentionally Incomplete, with a retained sentinel.

Cached Completed observations return directly without temporary ownership or local
observer setup. The precedence witness instead interrupts an already admitted
observer before stable zero, then observes completion. External interrupt inputs
are independent of the protocol's mutable cancel/elapsed fields, and a Deadline
result requires an actual delivered deadline. This models post-admission precedence;
public pre-cancelled validation is credited to existing C# tests separately.

The [README](README.md) lists every profile, witness/control class and finite limit.
Exact local test evidence and artifact hashes belong to the E03 case record.
