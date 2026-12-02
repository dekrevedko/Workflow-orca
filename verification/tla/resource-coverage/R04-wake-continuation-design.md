# R04 grant wake and continuation design

Entry: c9c83e9bb09029d4a6912a4b2d07dd70057537b0, the R03 evidence checkpoint.
R03 runtime/model proof remains at f0a24648 and metadata qualification at f6eea6eb. Master is fetched before entry/reviews/commits and every30minutes.
All reviews are commissioned same-authoring-session Astra6.2 technical reviews.

## Authority and reuse

Use the existing resource governance, workflow-contracts and wait ownership rules.
A grant is governance capacity; a public event is a hint identified by event ID,
fingerprint and correlation; a workflow match, pending resume, acquisition,
confirmation, durable logical attempt and physical body entry are separate facts.
ResourceLeaseRequest has requirements only. Its cold ResourcePoolGranted wait has
no independent timeout timer or protection-token ingress field. Deadline schedules
use the real enclosing CompleteWithin policy and a shared controlled TimeProvider.

Retain GrantWake.tla and all10 profiles byte-for-byte:2 normal,4 witnesses,3 safety
mutations and1 missing-service temporal assumption. Require normal complete zero
queues and native0; exact named invariant/native12 for witnesses/mutations; sole
configured ResumeEventuallyConsumed with native13 and a genuine temporal trace
for UnscheduledWork, with complete zero queue and no invariant violation. Normal
Progress has two temporal properties, intentionally; check both copied config entries.
The model covers one event/wait/promotion and two executors; fair scheduler/store/
publisher service and continued execution are assumptions. It does not model the
new E1/E2 rearming or deadline composition. Native schedules establish selected
actual compositions; independent D02 EventTimeout/DurableWaitHandoff and D03
ContinuationLease models do not prove a composed refinement.

Rerun all16 compiled explicit Hosted ProtectedStepLeaseRecoveryTests SQL rows,
with their exact8 names per provider. Six directly anchor both real W-CAS orders
and premature requeue; they do not identify the later consuming executor or prove
a cold owning pump. A's process boundary does not establish B's OS replacement.
DurableDriverHostAcceptanceTests.ResourcePoolGrantAfterRelease is compile-excluded
and receives no credit. Do not reenable archival tests or change existing semantics.

## New native inventory: four logical schedules on three providers

1. RearmDuplicateTransfersNextEvent: A holds all required X/Y capacity. Correlation
   E1 matches B's real blocked wait before promotion. Hold an actual consume+queue
   append and let a competing actor commit the winning rearm at the same version.
   Verify original WaitId/sequence/fiber/scope/holder/token; E1 Applied, no pending
   resume, no B tickets/confirmation/admission/body. Redeliver the original inbound
   E1 object: Duplicate and no W/G change while E2 is absent. Promote B and persist
   E2 Received after the real public inbox acceptance commit. Pause or interrupt the
   original E2 acceptor before delivery/response and keep it quiescent; independently
   inspect Received/no E2 match/no W change. Redeliver E1:
   receipt belongs to E1, but actual match/pending resume belong to E2. The held
   stale E1 append must return the real provider version conflict and leave E2's
   pending resume, winning Continue and original G tickets unchanged. Fresh owning
   pump consumes E2 and acquires exactly those tickets in one command; prove B4
   before controlled first body entry and one durable operation/ordinal. Bind
   consumption to matched-event identity through pending state and journal order;
   WorkflowResumeConsumedEvent has its own journal EventId, but no MatchedEventId
   carrying the original inbound identity.
2. MatchedWakeTransfersToFreshPump: after real X/Y promotion, definition-less public
   ingress commits Direct E1 without inline drive. Inspect the actual match batch,
   exact Applied inbox identity, pending resume and physical Continue ID before
   recovery; zero acquisition/admission/body. Before this match, isolate earlier B
   Continue signals through actual provider claim/mark semantics; record exact
   eligible IDs and claim/dispatch attempt, and require the matched Continue to be
   B's only eligible claimed signal at the decisive drive. Otherwise credit is
   coalesced only and cannot kill the missing-Continue control. Duplicate E1 is
   Duplicate, a changed
   fingerprint conflicts, wrong correlation never matches. Dispose ingress, use
   only a new definition-owning pump (no StartOrGet, broker resubmit, inline/manual
   fallback or background pump). Inspect exact winning continuation ownership,
   consumption/acquisition command, complete original tickets and B4. Hold controlled
   first body entry; late E2 with former correlation and repeated E1 cannot add a
   match/acquisition/admission or move W/G; E2 remains Received at that cut. Settle
   once and join all work. A controlled single entry is not a global exactly-once claim.
3. DeadlineWinsPreparedMatch: promote at queued W, persist a Direct grant event and
   hold its actual match append. At CompleteWithin deadline a fresh owning driver
   commits TimedOut and compensates the exact promoted X/Y set once. Release the
   stale append, inspect the actual provider ownership-conflict discriminator and
   terminal direct-target inbox disposition. Preserve the prepared ExpectedVersion,
   ExpectedState=Received and route revisions; independently show current terminal
   W and Poisoned(TargetTerminal) before the loser runs. InMemory/SQL Server check
   invalid inbox state before W; PostgreSQL checks route revisions then W, so with
   unchanged Direct route revisions it can report ExpectedVersionMismatch instead.
   Pin each actual native error without stripping an inbox fence or requiring every
   conflict to report W. Assert zero losing match/Continue and unchanged W/G/inbox
   on rejection. The rearm case and existing Hosted races separately prove W-CAS.
   No acquisition/B4/durable attempt/body; zero remaining holder
   capacity, exact release outcome and a subsequent fresh borrower can acquire.
4. MatchBeforeDeadlineRecoveredAfter: Direct ingress commits match at T-1 and stops
   with exact pending resume/Continue, no journalled acquisition. Replace host at
   >=T; fresh owning pump observes workflow timeout, preserves E1 Applied, releases
   exact promoted capacity once and creates no acquisition/B4/attempt/body. No
   stranded runnable work; a distinct new Direct event is rejected after terminal
   with no new inbox record. Terminal cleanup may retire pending state without an
   ordinary consume/acquire; keep Applied inbox history separate from physical
   continuation acknowledgement as terminal/no-op.

Expected new12 plus existing16 =28 selected rows, with fixed exact FQN sets and all
sixteen TRX counters. Include actual Compile/discovery/exclusion records. Use real
provider stores, immutable inbound objects, unequal pool requirements and generations,
and raw native W/G/inbox/outbox observations. Hold actual append boundaries outside
transactions; finally release every barrier and observe all tasks. No sleeps or
test hook that merely declares the intended outcome. Freeze the persisted absolute
workflow deadline T and shared controlled clock. Independently observe terminal W,
subsequent G release receipt and compensated W positions; repeated recovery must
not release twice. Prevent a losing runtime's automatic retry from consuming E2
before fresh-pump observation. Match public ingress with driveAfterAcceptance:false
and explicitly disabled background progression. Every decisive cold-pump schedule
must isolate its exact matched Continue ID and record the real claim/dispatch
attempt and mark; any clearing of earlier known-stale signals is explicit fixture
preparation through native provider Claim/Mark, not credited execution evidence.
No SQL database restart claim.

## Design gates and controls

G1 persistence/ownership: review the actual rearm/E1/E2, stale W, atomic inbox+
Continue identities, complete ticket binding and fresh-pump lifecycle above.
G2 deadline/body: review actual workflow policy clock and terminal compensation,
accepted Direct event disposition, zero forbidden physical entries and both deadline
orders. No new production gate or behavior change is preauthorized by a green test;
implement conformance repair only after a deterministic baseline failure and peer
review of its precise existing requirement.

At least five selected InMemory source controls: omit queued resume consumption;
suppress continuation creation for the actual matched-grant decision (merely
removing IsUnblockingEvent can survive status Running); skip delivery on Duplicate
correlation ingress;
omit terminal direct-target inbox cleanup; omit timeout settlement for promoted
scoped ownership. Each requires its immediate named durable assertion, exact native
failed row/message/stack, no timeout/compile/empty/skip credit, passing before/after
flanks, raw patches/reverse checks and byte restoration. Revise a control only with
review if the actual owning code differs; avoid global fences or fabricated outcomes.

Before implementation freeze: pin model/config closure, runtime inventory/source
inputs, controls and wrapper; add hosted R04 lanes and current source capture; review
current test accounting changes without touching retired evidence. After freeze run
clean actual-commit model/runtime/control/native qualification and relevant predecessor
regressions. Save compact evidence, peer-review source and executed evidence, commit
the coherent case, then proceed to R05. Final area actual-HEAD/hosted gates remain R08.
