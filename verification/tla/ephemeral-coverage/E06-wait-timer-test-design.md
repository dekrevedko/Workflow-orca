# E06 — current wait/timer ownership and committed continuation boundaries

Date: 2026-11-27. Status: awaiting Astra 6.2 design review; no implementation.
Entry HEAD `d53c91130c9d3bacc8adf377cce82af3cdf8c6b0`, integrated master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`, unchanged at entry fetch.
Existing focused wait/timer/context baseline: 39/39 passed, zero skipped.

## Existing proof and present gaps

Preserve the historical wait pilot: literal observers 1 and 2, six normal profiles,
finite two-instance/two-occurrence/two-event/two-submission/one-escape bounds,
fair internal progress conditional on eventual return, 28 focused qualification
profiles, and the six original joint searches remaining inconclusive. Model
modules/configs/profile manifests and target runner semantic pins match that
qualification. Common runner source-capture scope and later reports differ;
those differences require classification, not a claim of byte-identical runners.
Reuse the completed historical state searches only with explicit unchanged-input
hashes and refreshed current-source correspondence. Freshly run the 28 focused
profiles and six runner self-test classifications on the frozen E06 tree. Add a
small timer-commit model only for the newly exposed ownership seams below.
The joint-to-projection frame/action proof is unchanged; a smaller duplicate
joint experiment would not establish C# refinement. The new gaps concern runtime
side effects outside that projection and are checked by the new timer fragment
and direct current-source schedules instead. Historical searches stay historical.

Current compiled coverage includes WaitOwnershipModelTests, DeliveryRecoveryTests,
TimerEventRaceTests, StepContextPublicContractTests and EphemeralTimerTests.
Excluded wait matching, interpreter, timer-record and old structured tests earn
no passing credit. Existing automatic Delay retry, lower-level pre-commit generic
rollback, successful event/timeout races and unrelated live waits must remain covered.

Audit candidates needing deterministic red evidence before repair:
1. Shared EventEnvelope omits required causation even though WorkflowInboundEvent
   supplies it; ephemeral conversion drops the value. Sequential router identity
   also ignores now-observable causation. No global/durable fingerprint claim.
2. A failed Delay continuation restores its execution graph but leaves speculative
   waits, reservations and successor delays from the discarded graph.
3. An already committed structured timeout can restore its old event arm after a
   later escaping structural fault/cancellation, although that wait's fiber no longer
   owns a blocked wait.
4. Wait -> Delay -> completed step -> throwing If rewinds only the graph, replays
   the committed business step, and supplies null instead of its consumed event.
   A completed merge can likewise be replayed. Restoring all payload/state dictionaries
   would replay committed work and is not an acceptable repair.

## Contract amendment required before code

Canonical workflow-contracts already requires preserved resumed causation. The
normative selected-mode matrix lists exactly four EventEnvelope properties and
one five-argument internal constructor, so explicitly amend that matrix before
source implementation. Proposed public addition: get-only `EventId? CausationEventId`.
Retain the existing five-argument internal constructor for binary friend compatibility;
add a six-argument internal overload ending in `EventId? causationEventId`.
The old overload delegates with null. No public constructor, setter or ingress API.
A dated E06 amendment record must identify predecessor/successor signatures,
canonical authority, internal ingress evidence and exact Astra approval. Preserve
historical reviewed document digests via predecessor reconstruction, following the
existing corpus guard pattern rather than replacing an old approval hash.

Durable code is outside implementation scope. Its existing five-argument friend
call remains compatible and supplies null; its pending-resume cause/timestamp gap
is explicitly carried to the next-area plan. Shared API/source and package peer
builds are checked; this does not qualify durable behavior or add a native claim.

Capture all 12 public API candidates and source provenance via maintained scripts,
independently review the precise originating package/signature deltas, then apply
only those deltas. Update exact reflection shape guards. Do not change immutable
historical review/approval artifacts or silently refresh source fingerprints.

## Runtime design (six declarations, planned 24 rows)

T01: structural/dynamic wait × typed/payloadless event × null/non-null causation
= 8 rows. Public authored handles, existing INTERNAL Router.RouteAsync and public
normalized WorkflowInboundEvent values. EventId and causation must differ. Assert
all exposed descriptor/version/id/correlation/cause/time/payload fields, fixed-codec
materialization and first-step-only visibility, then settlement. Initial red probe
uses reflection only to compile against the missing field (four non-null failures,
four null controls). Final tests use the strongly typed property. Preserve red inputs.

T02: five distinct cause-pairs (null->value, value->null, A->B, two distinct accepted
UTF-16 code units, and delimiter-containing values). After one accepted event leads
to a same-key successor, exact repeat is Duplicate; changed causation is EventConflict;
no second continuation and successor WaitId unchanged. A fresh event completes the
successor. Internal per-target sequential value-consistency only. Hash input must
frame typed fields/lengths/null explicitly and preserve accepted code units; a raw
newline concatenation is not sufficient. No router-global concurrent admission claim.

T03: three Delay rollback rows: speculative timed Wait, speculative child Delay,
and an already parked sibling control.
Root Delay -> public Parallel (first child parks; second child If throws once).
Use controlled time, first-throw notification and !IsTimerDispatching before the
100ms retry. Wait row inspects actual instance snapshot/index, not only a stale
published snapshot: discarded wait/reservation must be gone. A competitor with the
same definition/key can park via an initial input-selected dynamic wait; terminate
it before retry, require one fresh victim wait, then complete once. Delay row uses
different first/retry deadlines: at the old speculative deadline no child proceeds;
at the new exact deadline it proceeds once. The third row starts sibling A on a timed
wait before sibling B's Delay -> throwing-once If. First rollback must preserve
A's exact WaitId/key/deadline, then B's retry and A's event complete the scope.
This control detects indiscriminate adapter cleanup; lower-level unrelated-wait
and E04 equal-text resource-grant rollback tests remain separately credited.

T04: three committed wait-timeout rows (ordinary later structural fault, public
cancel, public terminate). A timed child plus a successful sibling joins via
WhenAllOutcomes, then enters a controlled root selector. Record exact single merge.
The ordinary fault must publish the owning boundary failure without resurrecting
old wait/event eligibility. Cancellation rows queue an observation lane item before
the terminal command while the selector holds the lane. After token signal release
the selector; the observer holds the actual interval before terminal command commit
and asserts no restored wait/reservation, then releases. Finally require the public
terminal status, no late-event replay, exact merge count, settlement and host Completed.
Generic lower-level pre-commit timeout rollback must still restore its wait/pending data.

T05: three irrevocable-progress rows, post-step, post-merge and post-child. Step row:
Wait(typed/cause) -> Delay -> Then(record full resumed event and increment state) ->
If(throws once) -> next step/End. Merge row: Delay -> empty ForEach -> merge
(state replacement/counter) -> If(throws once) -> next step/End. No child/step progress
can mask the merge stamp. Child row: Delay -> Parallel with one successful Return
and one throwing-once selector; retain that child fact instead of evaluating it twice.
Observe first dispatch,
advance retry time and assert exactly one committed step/merge, preserved state/event,
no following business work, terminal owning failure and settlement. Existing bare
Delay -> If(throws once) remains a two-attempt successful retry control.

T06: two manual timer-dispatch cancellation cuts through the INTERNAL engine/friend
route (FireDueTimersAsync is a public member of an internal type, not an exported
application operation). A passive clock supplies two same-time due timers. Before
delegate entry: hold a real earlier lane item, enqueue dispatch, cancel its caller,
then release; neither callback has started and the next dispatch fires each once.
After entry: gate the first admitted body, cancel only its observer, require its
actual execution token stays live, release it and retain one committed result.
The second timer remains claimable; repeated dispatch completes it once without
replaying the first. Use None for admitted instance callback execution (still linked
to instance/host), discharge the exact successful timer before cancellable later
observation, and release only unprocessed claims. Observe caller cancellation and
all actual work; assert final settlement and completed host shutdown.

All new defects must reproduce twice. Every asynchronous gate opens in finally;
observe all admitted operations and stop the host even if a command faults.

## Proposed repair boundaries for review

Metadata: preserve the old internal constructor and add a cause-carrying overload;
router passes incoming cause, private fingerprint frames all existing matched fields
and nullable cause. No durable ingress or constructor export.

Delay pre-commit retry: snapshot actual wait/timer maps before the timer turn. On
an eligible rewind, cancel/remove only current exact records not identical to those
in the pre-turn inventory, then restore the graph and original trigger timer. Use
actual instance CancelWait/CancelTimer so reservations, loser timers and scheduled
callbacks are released. Preserve unrelated existing records. Off-lane resource tasks
retain E04 lifetime/exact-reference fencing; do not forge capacity release.

Irrevocable progress: add a lane-owned progress stamp captured at timer entry and
advanced at actual step-attempt admission after physical capacity is acquired (the
cut that consumes resumedEvents and admits an attempt), child terminal facts,
merge replacement, event commitment and structured timeout commitment. If a later
ordinary structural fault escapes after that stamp changed, fail its current owning
fiber/instruction through the accepted boundary instead of retrying completed work.
Pre-step structural failure retains the old retry behavior. An ungranted resource
park does not advance this stamp, preserving the E04 retry/re-entry schedule.
This is a conservative attempt-admission fence even if a later attempt setup fails;
it prevents replaying consumed event/attempt authority, not an assertion of physical
body invocation. Exact increment sites must be reviewed against successful and
failed/timeout attempt handling. Do not
call physical settlement equivalent to this logical checkpoint.

Committed timeout: mark the exact RuntimeWaitRecord at the graph failure cut.
FireWaitTimeout restores event eligibility only if it has not committed; committed
paths release the reservation exactly once in finally even if cancellation escapes.
Ordinary post-commit structural faults publish through accepted FailExecutionBoundary.
Keep the lower-level uncommitted callback rollback behavior.

Manual dispatch: keep caller cancellation at lane admission. For an accepted instance,
link callback execution only to instance/host tokens. Complete its exact fired timer
before any observer-cancellable read, and release only unprocessed batch claims.
T06 establishes both cuts; it adds no exported application operation.

## New finite timer fragment and controls

Model one original trigger with one retry, one unaffected held record, one speculative
wait/timer generation and a fresh replacement. Separate speculative registration,
exception, exact cleanup, graph rewind, retry, captured stale callback, irreversible
step/merge/event/timeout cut and release. Source lane turns remain atomic against
same-instance commands; reservation release may be observed by another instance.
Contract derives no orphan on rewind, unchanged unaffected owner, no early replacement
callback, no restored committed event arm, no replay of committed step/merge and
release after completed callback cleanup. Separate pre-commit rollback from committed
fault and cancellation; no fairness/liveness guarantee. Use smallest normal layouts
covering wait rollback, delay rollback and committed-progress kinds. Ordered witnesses
must reach each runtime cut and stale rejection; mutations omit either cleanup,
restore committed timeout, rewind committed progress or release the unaffected owner.
No direct C# value/codec modeling. No shrinking of the historical wait pilot bounds.

Freeze source, run the complete ephemeral/core suites, targeted API/source-provenance,
contract/reflection/corpus/inventory guards and 12 package comparisons. Re-run current
focused wait controls plus new timer model, retain exact positive/negative TRXs and
source inputs. Challenge at least lost cause, missing exact cleanup, committed timeout
rollback and post-progress rewind in detached production checkouts. Required assertion
failures must match each intended oracle; retain adjacent passing controls.

Refresh declaration inventory only; keep all retired dispositions unchanged. Keep
resumable records and a portable verified archive. Sync master before review/checkpoint,
classify any incoming changes, obtain Astra implementation/evidence approval and commit
before E07. No durable implementation and no push/PR as part of this case.

## Post-progress Delay cancellation supplement (review before implementation)

The outer WorkflowInstance.FireDelayAsync catch also restores its RuntimeTimerRecord,
even if the adapter correctly keeps the progressed graph. Add one compiled Fact:
Delay -> completed step -> held selector; queue a real observer lane item, then public
cancellation; release the selector. While the observer holds the real interval
before terminal command commit, require the actual instance has no unresolved
runtime wait/pending/timer record. Release the observer, await Cancelled, one body
invocation, no later business work, settlement and host Completed. The red runtime
retains the original timer. Use an exact RuntimeTimerRecord progress marker so the
outer precommit restore also bypasses a committed callback on exceptional unwind.
This supplements T05's ordinary post-progress faults; it is not covered by T04's
distinct wait-timeout marker. Revised inventory: seven declarations / 25 new rows.
Retain the original approval hash and a separately pinned supplemental verdict.

## Host-gate and token-observation qualification supplement

Review before its additional case: extend the delay-cancellation Fact to a two-row
Theory (instance signal / host marked gate). In the host row a test clock wraps the
original scheduled delay ITimer and holds its synchronous Dispose while host stop
seals timerService, before StopInstance signals the linked token. With the post-step
selector still held, queue an observer lane item, start stop and await that Dispose
gate, then release the selector. The next RequireExecution must recognize the
host's marked OCE even while the callback token remains live. After observing the
unwound timer record, release disposal and observer; require Cancelled, one body,
preserved state and host Completed. A targeted removal of IsStoppingCancellation
must select Failed and be rejected. This adds one row, no declaration: seven / 26.

T04 cancellation rows may use a held named step immediately after the committed
timeout merge to capture and await the ACTUAL callback token signal. A completed
step's disposed child token, or a newly linked observer token, cannot prove that
signal ordering. The ordinary fault row retains the throwing root selector and
asserts its exact authored location. The event-arm/record rollback cut remains
after timeout/merge and before the queued terminal command, observed on the real
lane. All gates, work and settlement remain explicitly drained.

## Indexed timeout outcomes and ordered aggregate supplement

Review before implementing these added cases: timeout currently calls the generic
FailFiberAndAncestors/RecordChildTerminals path even for ForEach, bypassing its
indexed outcomes, failure policy and bounded refill. A timeout that closes a fixed
failing scope can also bypass FailScope's ordered aggregate. Add two declarations:
one ForEach.WhenAllOutcomes Fact with timed item0, cap1 and pending success item1;
after timeout require Waiting with only item1's fresh key, then deliver item1 and
require one index-ordered [timeout0, success1] merge/continuation and exact timeout
code/location/item occurrence. Do not wait on a merge notification that bad source
cannot reach: assert the actual post-dispatch state/index.

Add a four-row ordinary WhenAll Theory: Parallel/ForEach(cap2) × timeout-first or
event-released step-failure-first. Timed child0 and failed step child1 must remain
Waiting until the second finishes, with no merge or parent work. Final failure must
be SFE-JOIN-FAILED with exactly two authored/index-ordered causes, exact codes,
messages, locations and BranchId/itemIndex. Clear reservations and await settlement.
The existing correct Parallel timeout-first route supplies an adjacent control.

Repair only the timeout's ordinary child-outcome admission: choose the same
shape-specific RecordForEachTerminal/RecordChildTerminals semantics used for step
failure; mark the exact wait committed at authoritative graph assignment; failed
scope publishes through FailScope, otherwise drive the normal join/refill boundary.
Root timeout keeps its single failure behavior. This maps timeout to the existing
E05 child-terminal action rather than adding a new join policy or another join model.
Current numbered and canonical structured/wait requirements already require this
behavior. Revised total: nine declarations / 31 new runtime rows.
