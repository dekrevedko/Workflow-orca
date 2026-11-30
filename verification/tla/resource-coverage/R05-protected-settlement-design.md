# R05 protected bodies and physical settlement

Entry: fdddb685db0538eab7a64d34a9cf29b3a1f46734, the R04 evidence checkpoint.
Integrated master: bc6f142b4381cf132b8584749f39727a52dd6805. Fetch before reviews,
commits and every30minutes; preserve the independent primary checkout. Astra6.2
reviews are commissioned same-authoring-session technical peers, not outside,
owner, merge or release acceptance. This design authorizes verification fixtures;
native baseline evidence and a reviewed repair design precede production changes.

## Existing authority and boundaries

Canonical durable-runtime requires an in-flight leased recovery to retain the
operation, ordinal, deadline, token and full tickets as AmbiguousHeld; a successful
retry cannot clear ambiguity. Exiting or exhausting an ambiguous scope transfers
Quarantined atomically before failed branch/item outcome, merge, parent or terminal
progression. Only truthful exact stop/fence disposition releases those tickets.
Same-process leased retry waits for physical return. HasRequiredLease additionally
binds the authored acquisition path, not just a true lease on the same fiber.

Use actual selected InMemory, PostgreSQL and experimental SQL Server services,
mixed X1/Y2 units and unequal pool generations. Record the full instance/generation/
fiber/scope/obligation/holder/token/request/ticket identity and current W/G heads.
Never substitute latest checkpoint version for the replayed stream head. Ordinary
completion with no ambiguity still releases normally; over-conservative first-call
quarantine is a regression, not a successful safety result.

R03's eight OS cuts precede physical body entry. Its legacy in-flight fixture cuts
after admission before body; no actual old submitter/job was observed. D04 physical
outcome proofs are unleased. The Section6 leased scenarios are real executed
foundations but use one-pool scenario backing; redispatch-coordinate observes one
execution and the no-overlap sample uses Task.Yield. Do not credit them as selected
mixed-pool retry, actual post-entry restart or failed-parent publication evidence.
DurableLeaseExecutionTests, DurableDeadlineExecutionTests and
DurableStepThrottleExecutionTests are compile-excluded and receive no coverage credit.

## New native inventory: thirteen rows

Three logical schedules run on each selected provider (nine rows):

1. LeasedRetryWaitsForPhysicalReturn. Use a real finite WithStepTimeout and
   WithRetry(2) without backoff. The first token-ignoring author invocation records
   an actual side effect and returns its own captured Task through ValueTask.
   Advance a timer-capable OrcaCore.TestSupport.Clock/FakeTimeProvider only after
   inspecting persisted admission, original D1 and entry. Positively observe timeout
   cancellation, hold that task across a real rival's mixed-pool queued workflow
   and independent capacity reads, then release it. Every actual proposed/committed
   :retry:2 boundary and ordinal-two physical entry records whether that exact
   first Task completed, plus a monotonic entry/physical-finally sequence. Assert
   return1 precedes proposal/commit retry2 and entry2; maximum live A calls is one.
   Freeze Task.IsCompleted at each actual proposal before forwarding it, independent
   of the desired lease phase. Rival queries/time do not guarantee scheduling order;
   a no-wait control is killed only by an actually observed named early-proposal or
   physical-entry violation. A passing/timeout run cannot be relabelled a kill.
   This catches no-wait faults even if elapsed silence or a one-time yield does not.
   Cancellation observation alone is not a durable timeout commit claim. At the
   actual retry checkpoint require AmbiguousHeld, same op/token/full X/Y, ordinal2
   and fresh finite D2 exactly equal to its actual admission timestamp plus configured
   timeout. Gate ordinal2 and re-read W/G. A late first
   state mutation/result has no commit authority. Successful ordinal2 does not clear
   ambiguity: exact scope exit quarantines, keeps full capacity, and B stays queued.
   Both calls return/join; actual external work finishes before trusted confirmation
   releases once and permits B's independently observed body and successor generations.
2. LexicalScopeImpostor. Use a definition containing two authentic compiled sequential
   acquisitions on the same fiber. Reach first lease's real admission and complete
   receipt, stop before first body, then use a native expected-W append to alter
   only that lexical obligation's AuthoredPath to the other acquisition's path.
   Preserve instruction/position, owner/holder/token/request/tickets, in-flight op,
   ordinal and original deadline. Label this explicit historical-corruption fixture
   preparation, not a state the product was observed generating. A fresh actor drives
   twice: exactly one stable position-fenced Poison park, zero protected entries or
   new admission/confirmation writes, no G release/regrant, preserved complete tickets
   and queued rival. Removing only the authored-prefix conjunct must reach a named
   physical-entry/ownership oracle; a decoder rejecting before that guard gives no
   source-control credit.
3. FailedOutcomeQuarantinesBeforeMerge. Use a real Parallel with a leased failing
   branch and a successful sibling, joined by WhenAllOutcomes. The leased invocation
   has finite timeout/maxAttempts1, a real side effect and controlled late return.
   Select the actual post-native child-Failed checkpoint independently of whether
   its desired quarantine exists. Stop before returning append acknowledgement.
   Another reader inspects the same W: original failed fiber/op/code and a detached
   Quarantined obligation/full X/Y must coexist atomically; G remains reserved, no
   stop/release evidence or released journal event exists for this token, no rival
   grant exists, and merge count/publication is zero. The earlier B4 active ownership
   confirmation can exist and is recorded; it is not stop evidence. Release the caller;
   observe actual later :merge W/new command and committed parent marker containing
   ordered failed branch identity/failure capture and successful sibling value.
   Require single merge and post-merge parent progression/Completed, with no ticket
   release/reuse while B is queued. The failed command is an execution-position
   event/checkpoint, not an invented FiberFailedEvent. Snapshot baseline behavior
   before repairing missing ownership or premature cleanup. After post-merge retention
   is established, finish/join the external effect, confirm truthfully and observe
   successful rival progress; do not leave a permanently stranded hold as the oracle.

Two real OS schedules run on each SQL provider (four controller rows):

4. TimelyPhysicalRedispatch. Independent seed process A actually enters under finite
   persisted deadline D and maxAttempts1, records a distinct physical-entry row and
   submits a positively observed active SQL job. Verify W admission, B4 and original
   X/Y from another connection, then live KillIssued, awaited nonzero exit/death.
   DB remains running and the job remains active. A new worker PID recovers the same
   instance at D-1s and physically enters under identical op/ordinal/deadline/token/
   ticket occurrence; its create-or-observe adapter reads that same active job and
   returns without finishing it. Require AmbiguousHeld at recovered entry and exact
   quarantine at scope exit; no release or B body. Two distinct physical entries
   (seed e1/r0, replacement e2/r1) are separate from the single deduplicated job row.
   After replacement returns/exits and real job completion/fence is independently
   observed, exact truthful confirmation releases the full set once and B progresses.
5. ExpiredPhysicalRedispatch. Same actual-entry/active-job/death preparation, but a
   fresh worker recovers exactly at D with maxAttempts1. Only dead PID's original
   entry exists; no replacement author invocation, renewed D, policy ordinal or
   fresh budget is allowed. Require one step-timeout failure/terminal under the
   original coordinate, detached quarantine and retained full G/job protection;
   this is step timeout, not CompleteWithin. Root status is Failed with WF-STEP-TIMEOUT, not workflow TimedOut. Job remains
   positively active and B queued until truthful finish/fence and exact confirmation. Late state cannot
   publish. Preserve independent entry/return/job ledgers, not absence inferred from
   a deduplicating external API's single submission record.

The existing Hosted SQL JobResource is a test-owned acceptance/active ledger, not
a SQL Server Agent/PostgreSQL background job and not physical-return evidence by
itself. New OS rows additionally run a test-controlled job actor outside both the
killed submitter and recovery worker (the surviving controller may own its Task).
It claims the accepted job, signals actual start/readiness, remains physically
incomplete across both submitter death and recovery, and can perform an independently
observed real SQL side effect afterward. Record ledger plus actor start/side effect/
return and await the actual actor Task (or genuine token fence plus drain) before
trusted confirmation. Snapshots occur before kill, after death before recovery, at
recovered entry/expiry, after replacement exit before stop, and after confirmation/B.
Namespace each physical/job record by fixture nonce, PID, token/op and ordinal; B
uses its own identity. State explicitly that the actor is fixture-owned and what
was physically observed; never infer external completion from an active-row update.

Use fixed persisted UTC T0 and finite D shared across processes, with recovery at
D-1s/D. Physical-entry ledgers include PID, op/ordinal, token, original W deadline
and recovered lease phase. Every recovery worker requires exact one passed native
XML row/counters/exit0; the intentionally killed seed has no passing-test credit.
Observe zero forbidden entries from independent ledger state and actual receipts,
not a marker that merely declares the intended protocol phase. Join/release every
task, worker and barrier in finally; do not kill unrelated processes or containers.
No SQL server restart, unbounded scheduling or global exactly-once claim.

## Reuse, models and design gates

Rerun twenty compiled explicit Hosting rows: sixteen LateProtectedStep (twelve
conformance plus four unsafe EmptyLookup caller controls) and four MissingObligation
Restart rows (both admission cuts on both SQL stores). Also select three existing
R03 ResourceOwnership_Protocol(schedule: ConfirmationCut) timed-first-entry/clean
lexical-release rows, one per provider, as
positive flanks for any redispatch repair. Thus R05 selects36 controller/test rows:
thirteen new plus23 existing, with subordinate worker evidence counted separately.
Read actual Compile and native discovery; pin every exact identity and all sixteen
TRX counters. Current source ledgers and authenticating pins get reviewed successors;
historical evidence/approvals remain at their actual sources.

Initially reuse all seven unchanged LateProtectedStep profiles: three normal,
two witnesses, one unsafe EmptyLookup mutation and one NoExternalResolution temporal
control for sole EventualReuse. Lock Progress/FairSpec's two properties
AfterProofProgress and EventualReuse, AfterProof/ServiceSpec's sole AfterProofProgress,
and NoExternalResolution/ServiceSpec's sole EventualReuse. EmptyLookupRelease uses
PausedUntilBStarts and fails exactly ExternalExclusion/native12. Require zero-queue
complete normals/native0, exact
named/native12 violations and real sole-property/native13 temporal trace/zeroqueue.
The model bounds one A admitted attempt, one submission, one B job and one fence/
confirmation; external resolution/service are liveness assumptions. It does not
prove two-ordinal retries, redispatch or the failed-branch composition. Cite earlier
D04/R03 only within their bounds; independent models are not a composed refinement.

G1 physical/lexical/parent design: approve the selected actual cuts, task-return
ordering, full ownership, stable poison, atomic quarantine/failed-child and committed
parent marker. G2 host-loss/deadline design: approve native physical ledgers, original
D and exact timely/expired dispatch and settlement oracles. A fresh runtime,
AttemptInFlight, last :attempt-admission, HasRunningStep=false or Now<D alone cannot
distinguish first local dispatch from crash redispatch; independently read committed
W AmbiguousHeld at recovered entry instead of trusting a worker phase self-report.
Ordinary admission itself
crosses a PolicyBoundary with fresh contexts. Do not blanket-mark every admitted
attempt as ambiguous or relax normal clean release to make a regression pass.

After a native red, obtain an explicit amendment/review for the actual minimal
conformance repair and its positive first-dispatch regression. If it introduces
an independent fresh-dispatch witness/authority protocol, review its persistence,
single-use identity, race/cleanup/legacy implications and a meaningful bounded
formal design before implementation. Explicitly reconcile R03 LegacyAttemptInFlight: it loses acknowledgement of
:attempt-admission before body, strips legacy provenance and expects fresh actor
one-entry clean release. Physically that differs from post-entry death, but an old
AttemptInFlight record has no distinguishing dispatch marker. Preserve that historical
f0 evidence, review any current conformance-test successor and true legacy behavior,
and do not use it as the ordinary first-dispatch positive. No public API, schema or rolling-upgrade
change is presumed. Any user-visible repair needs accurate prerelease/source
projection bookkeeping without rewriting previous evidence or normative semantics.

Provisional scoped controls: remove only leased physical wait; erase timeout
ambiguity/quarantine; remove only authored-path binding; remove failed-child
quarantine preservation; bypass repaired timely recovery ambiguity; and renew/skip
the expired leased deadline fence. Select actual source locations after baseline
inspection; drop or replace unreachable/redundant controls through review. Each
must fail at its immediate named durable/physical oracle, exact row/message/stack/
native1, pass both restored-source flanks, retain raw reversible patches, reject
empty/skipped/timeout/compile failures and finish byte-exact at clean HEAD/tree.

Commit coherent reviewed phases. Freeze final source then freshly run all declared
model/runtime/process/control/provider/guard/package gates, peer-review native
evidence, retain a compact packet and commit case closeout before R06. R08 remains
the final actual-head and hosted qualification gate; no merge or next-area work.
