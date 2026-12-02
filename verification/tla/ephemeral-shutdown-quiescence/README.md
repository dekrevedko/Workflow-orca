# E03 shutdown admission and stable quiescence

This finite safety model examines the host ledger and shutdown observation, building
on E01 election and E02 per-instance physical ownership. It asks whether a real
dependency-using operation can survive a claimed stable zero, whether an observer
can interfere with the shared stop, and whether lost accounting proof can disappear.
The [design and pre-implementation verdict](../ephemeral-coverage/E03-shutdown-quiescence-test-design.md)
and [crosswalk](crosswalk.md) distinguish existing runtime evidence from new tests.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-shutdown-quiescence -ModuleName EphemeralShutdown
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --filter 'FullyQualifiedName~.Shutdown.'
```

`profiles.json` defines 29 checks: six complete safety searches, fourteen ordered
witnesses and nine intentional protocol mutations. Normal searches check all seven
properties together with deadlock detection. A witness must violate exactly its
configured `No*` invariant. Each mutation checks type/internal enabledness and its
named contract property; parse/resource failures and unrelated violations earn no
mutation credit. The runner retains exact input copies, raw logs and source hashes.

The final layouts factor independent actor combinations:

| Work layout | Maximum work, plus one finite and one infinite stop observer |
|---|---|
| Start | One outer start, admitted Init, one unit's accept/refuse/abort and terminal-to-first-cancellation-dispatch handoff; one observation timer |
| Physical | Start layout plus one independently admitted physical attempt, later body entry and physical return |
| Callback | One gated timer/sweep callback and its return, one observation timer; no instance is needed |

Each runs with accounting faults disabled and enabled. Timer/start, timer/physical,
timer/callback and two-observer/shared-owner interactions are retained. Physical
attempt and gated callback do not occur simultaneously in these final TLC layouts;
no full Cartesian composition or unbounded proof is claimed. Source-level ledger
correspondence and compiled shutdown suites complement the finite searches.

Open, Closed, Stopping and Completed are distinct. Closed permits an already
initialized unit to accept and accepted work to drain. Init/physical admission is
distinct from later user-code entry: already admitted work can enter after Stopping.
An uninitialized refused start is not a provisional abort. The stop worker may
return while admitted pre-instance work remains outside the registry. The model
also conservatively permits it to return before an existing unit's fence; real
StopOwnedWorkAsync awaits the fences in its visible snapshot.

SignalTerminal's gate-protected publication already owns a handoff under its active
owner. The first cancellation dispatch acquires its successor before predecessor
release. Such required cancellation can begin after Stopping; fresh gated callbacks
cannot. Work stages independently describe unfinished dependency demand. A contract
module derives required owners from those stages, distinct from the actual lease
set used by the protocol's zero check.

Every ownership drop atomically debits, checks zero and either marks done or takes
the armed observation timer and acquires cleanup. Actual Dispose return is later.
Armed observation timers are not permanent ledger leases. Admission, timer setup,
reporting and cleanup are temporarily owned; passive observers and the root are not.
Timer registration and setup-lease release are separate. Report-lease release and
outer observer finally are also separate: the former may itself win stable-zero
timer taking before the latter can remove it. Both take paths are single-winner.

The result oracle records external per-observer cancel/deadline inputs separately
from the flags consumed by the protocol. It derives fault > done > cancellation >
actual delivered deadline, and requires positive ownership for incomplete results.
A cached Completed call returns atomically; it cannot manufacture an in-flight
observer. The completion-precedence witness requires an actual interruption before
the stable-zero proof, followed by observing Completed. Sticky fault history is
independent from the mutable fault bit and permanent sentinel.

`TypeAndReachability` checks independently required internal enabledness. An explicit
resting self-loop is limited to Completed or a permanently faulted host whose real
work and observer reporting have drained to the sentinel. Semantic stuttering
permits an uncooperative body, callback, timer cleanup or scheduler to remain blocked.
There is no fairness, liveness or eventual-completion claim.

| Witness | Required ordered cut |
|---|---|
| ClosedAcceptance / DirectStop / AcceptedBeforeStop | Acceptance after Closed; actual Open-to-Stopping origin; acceptance and caller return before Stopping |
| PreInstance | Stop worker returned while admitted Init still runs and no unit exists |
| LateBodyEntry | Physical admission before Stopping, actual body entry afterward |
| EnteredCallback | Callback entered before seal and remains owned after stop worker returns |
| SuccessorLast | Terminal dispatch is the last actual host owner after predecessor release |
| ZeroCleanup / ObserverCleanup / ReportZeroCleanup | Timer cleanup is held after stable-zero taking, observer-finally taking, or last reporting-lease release winning zero before observer finally |
| ObserverIsolation / CompletedPrecedence | One interrupted observer detaches and a separate observer joins the still-running shared stop; interruption-before-done still yields Completed when observed afterward. Existing compiled tests additionally hold both observers before interruption |
| HeldIncomplete / StickyFault | Finite deadline with a physical body held; all real work drained but two observers see the permanent fault obligation |

| Mutation | Required violation |
|---|---|
| GapHandoff / IgnoreCallback / PrematureTimerDone | `StableQuiescence`, with an actual premature Completed state and independent unfinished demand |
| CancelShared / CrossCancel / InventDeadline | `ObserverDecisions`: local interruption reopens shared execution, affects another observer without its input, or invents a deadline |
| ClearFault | `StickyProof` after lost-proof history exists |
| AcceptAfterStop / CallbackAfterStop | `AcceptanceAuthority` / `AdmissionSafety` |

Compiled tests deliberately hold successful/failing timer Dispose through either
take path, and a real retention sweep through producer seal and callback return.
The C# negative controls mark done despite cleanup ownership, and release the
entered sweep lease early. Exact diagnostics and passing adjacent controls are
retained in the E03 evidence. The pre-existing 135 shutdown rows cover broader
public admission, draining, physical work, pins, cancellation and post-completion
surfaces; the new six rows are explicitly internal component evidence.

Clock arithmetic, arbitrary callback multiplicity, unbounded arrivals, all ownership
categories' Cartesian product, process recovery, durable leasing, external effects
and raw abortive provider disposal are outside this model. Existing C# tests retain
their exact narrower credit. Later ephemeral cases audit resource grant races,
structured joins, wait/timer and start/retention seams, then CI and area closeout.
