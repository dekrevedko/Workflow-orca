# R05 repair amendment - admission acknowledgement and scoped quarantine

Entry design 200acc78743aea8c65a21cc20166bef43e5039d3, product unchanged since R04.
Master bc6f142b4381cf132b8584749f39727a52dd6805 fetched 2026-11-30T12:29:20Z.
This proposal needs Astra6.2 design approval before any runtime repair. Reviews
are same-authoring-session technical peers, not owner/outside/merge acceptance.

## Native findings and fixture qualification

The three-row InMemory baseline and three-row PostgreSQL baseline each pass retry
and lexical binding but fail FailedOutcomeQuarantinesBeforeMerge at the named
R05.ChildFailureOwnsQuarantine assertion. At actual W9/G6, child Failed with
WF-STEP-TIMEOUT/ordinal1 precedes merge, owned obligations are empty, and the full
X1/Y2 governance reservation remains held. This proves lost workflow ownership;
that snapshot alone does not prove subsequent release.

PostgreSQL process baseline 2 demonstrates actual live submitter kill after entry,
nonzero seed exit and joined replacement. Timely recovery reenters at original
op/ordinal1/D with the byte-identical Held envelope. Expired recovery has only seed
entry and fails with original WF-STEP-TIMEOUT. Both later release/promote both
pool tickets to B while a separate controller job Task remains physically alive
and has performed a real SQL side effect after submitter death. Baseline2's expired
assertion was generic; baseline3 reaches the named R05.RecoveredScopeQuarantine.
Baseline3 also adds a durable create-or-observe job keyed nonce/token/op with a
single actor claim and a controller-observed blocked recovery cut. The earlier
StructuredExecution-null fixture failure earns no product evidence.

Before source qualification, fixtures must compare exact owner/request/ticket
fields, actual failed op/ordinal and native parent merge marker, Poison position,
independent entry/failure W/G and typed expiry failure. Retain earlier development
failures as uncredited evidence. Same-process rows have a separately observed
fixture-owned effect and completion; OS rows supply independently surviving SQL
job actor proof. Do not equate deduplicated jobs with actual invocation counts.

## Repair A - host-local single-use admission witness

A persisted AttemptInFlight cannot prove whether the author previously entered.
Preserve current persisted format and public API. Introduce only engine-internal,
process-local acknowledgement witnesses owned by the existing shared
DurableCommandRuntime. They never survive a process or a different runtime root;
absence is conservative ambiguity, not permission to release.

A witness gains authority only after the driver receives a successful native command
result for its own newly admitted still-clean coordinate: initial attempt-admission,
zero-backoff retry yield and positive-backoff retry timer registration are included.
Ordinary pre-effect failure is not timeout ambiguity; clean retry still releases
normally. Already-ambiguous timeout retries never gain clean authority. Lost acknowledgement, exception, NoOp or CAS
loss creates none. The witness identifies instance, generation, fiber/scope,
instruction, loop occurrence, op, ordinal, D, lexical obligation/holder/token and
complete ticket/requirement identity, together with that actual acknowledged W.
No checkpoint field, elapsed time, HasRunningStep=false, diagnostic callback or
G-confirmation is an alternative source of freshness.

Keep at most one slot per instance/fiber in the shared runtime. Reserve a private
pending slot/reference *before* submitting its expected-W admission command; it
carries zero dispatch authority. Only a successful acknowledged commit may promote
that exact still-installed slot/reference to Ready. Slot dictionary operations and
Pending/Ready/Claimed/Retired transitions share one short synchronous runtime-local
lock; no await or provider operation occurs under it. Publish, consume, mismatch
retirement and terminal cleanup compare exact reference and ordered observed W.
An older expected-W registration cannot replace a newer slot. At equal expected W,
only the first reservation owns Pending: a matching duplicate defers/reloads,
issues no second native admission and cannot retire or share the original handle.
A same-runtime reader observing its newly committed coordinate before native ack
also yields while that exact Pending remains live; Pending grants no body authority
and never itself causes ambiguity. Only its original success acknowledgement may
promote it; exception/cancellation/abort retires it, after which recovery is
conservative. Native/model schedules force equal-base prepare competitors and a
post-native/pre-ack reader, then one winning acknowledgement/clean entry/release;
also force owner exception/retirement followed by no-proof recovery. A stale old-W
observer cannot remove a newer coordinate. Consuming invalidates Ready authority
but retains a unique Claimed local invocation handle through the pre-EnterStep gap
and actual physical execution. Duplicate same-runtime drives seeing that positively
claimed coordinate yield without ambiguity or another body, including at/after D.
This positive local claim check precedes the expired/no-proof path: the original
owner still enforces physical return before any retry or timeout publication. Claimed is not a new
freshness proof and is never transferred. Dispose the exact claim after the body
and its result commit/conflict handling. A clean next admission conditionally
supersedes the previous claim; old disposal cannot remove the new slot. A no-proof
independent runtime still follows conservative recovery.

Retirement invalidates the exact handle before removal. Delayed ack cannot
reinsert a removed handle into an empty map after consumption or terminal cleanup;
no indefinite per-instance tombstone is necessary. An old drive reserving after
terminal cleanup has no authority: its stale native expected-W command cannot
commit. Abort/conflict retires only its own installed pending handle. Stable
identity includes ID/pool/units/generation, holder/owner/scope and review deadlines;
mutable ReviewMarked is independently checked by R03, not a freshness mismatch.

Atomic claim matches all stable coordinates and acknowledged W <= current replayed
head. Unrelated sibling W progress preserves a matching witness. Claim occurs only
after throttle acquisition immediately before dispatch selection. Expiry bypasses
body/throttle but still transfers recovered no-proof ambiguity. Never restore
Ready after body exceptions or cancelled dispatch. Clear superseded/mismatched
handles only at equal/newer observed W; retire all instance slots on observed
terminal/result. Required pump PolicyBoundary and fresh contexts preserve valid
local slots through shared runtime. Mandatory native lifecycle schedules cover
competing claims, active same-runtime duplicate drive, stale reader vs newer slot,
late ack after newer consumption and ack after terminal cleanup. Model two detached
readers and pending/claimed handles independently.

For a Held/ReviewMarked leased AttemptInFlight with no matching fresh witness,
commit an expected-current-W checkpoint changing only that obligation to
AmbiguousHeld before invoking user code. Keep original op/ordinal/D/full ownership.
If CAS loses, do not enter; reload. Continue after committed ambiguity with existing
B4 ownership revalidation bracketed by current expected-W before actual entry.
An existing B4 receipt retains original W/G; valid replay appends nothing. A witness
is not a current ownership fence. Both result/ambiguity CAS orders are mandatory:
if ambiguity wins, stale clean result cannot commit/release; if clean completion
wins, stale recovery cannot overwrite/enter. Ambiguity is never
cleared by later acknowledgement, B4, retry success or a late body result. Existing
AmbiguousHeld never needs or consumes a freshness proof to remain ambiguous.
At now>=D, issue original timeout without reentry or renewed D/ordinal; exhaustion
uses the quarantine transfer below. A new normal admitted first call with a valid
witness still reaches clean lexical release; no blanket first-call quarantine.

Retry admission already carries ambiguity after a timeout; never grant it fresh
release authority. Untimed admitted leased calls also need this host-loss rule.
Current R03 ConfirmationCut positives (all providers) remain clean first-call
release. Add explicit Required-mode policy-boundary and two-driver/shared-runtime
flanks plus sibling W drift/competing claims, lost ack and mismatch tests. Add clean
ordinary failed-to-successful ordinal2 positives for zero and positive backoff;
physically observe timer delivery. These authority flanks are mandatory.

## Repair B - atomic failure transfer and exact holder preservation

Before terminal-fiber obligation cleanup, transfer only terminal owners' existing
AmbiguousHeld scoped obligations to detached Quarantined, preserving every identity
and full ticket tuple. Persist that transfer in the same failed-child/item/root W
that publishes failure; parent merge or after-merge code follows only later.
Do not quarantine unaffected live siblings or normally released holders.

Failure commands and later terminal-fiber cleanup must suppress release events
for exact Quarantined holder keys in their committed envelope while retaining
legitimate waits/timers/other holders cleanup. Reuse the existing precise holder
preservation pattern; do not set blanket PreserveOwnership merely to keep one
holder alive. A later cleanup of the same terminal child must not reintroduce a
release. A failure before ambiguity keeps existing ordinary semantics. Only exact
trusted stop/fence confirmation can close Quarantined full G groups and advance B.

## Legacy and compatibility

No new persisted field, schema, public API or mixed-writer capability is proposed.
R03 LegacyAttemptInFlight cuts after admission before body and loses its ack, then
strips G metadata. Its old f0 evidence remains immutable. Update only the current
fixture successor to require conservative same-coordinate redispatch, quarantine
and truthful stop/confirmation before capacity reuse; it is not a fresh admission
positive. Truly old in-flight records likewise lack local proof and are ambiguous.
This user-visible conformance correction gets a prerelease note and an exact
reviewed successor of the current historical note projection guard. Do not weaken
canonical obligations or rewrite old evidence as if rerun. R01-R04 authenticating
current source pins get exact reviewed successors after implementation.

## Meaningful bounded formal gate before runtime implementation

Add a separate LeaseDispatch model, explicitly not composed refinement with R03
or LateProtectedStep. Bounds: two possible consumers/runtime roots, one active
mixed-pool ownership group abstracted as an indivisible tuple, one operation with
two possible coordinates, two physical author entries, one parent failure/merge,
one rival and one external actor. Native tests retain concrete X1/Y2/generations.

Model admission W commit and acknowledgement independently, including lost ack,
late ack after competing recovery, unrelated W drift and stale expected-W CAS;
local pending-slot reserve/success-ack promotion/claim/retirement and host-root
loss; delayed ack after retirement/terminal, stale reader vs newer slot, duplicate
claimed local drive and both detached-result/ambiguity-CAS orders; actual entry only after
fresh or persisted-ambiguity authority; deadline expiry without replacement;
body return versus external actor stop; child failure+quarantine atomicity,
parent merge, exact confirmation and rival reuse. Cleanup consumes/clears local
witnesses; W/G are separate abstract commits. Finite bounds reject further new
admission versions rather than asserting unbounded retry/liveness.

Normal safety explores interleavings, not only one scripted winner. Invariants:
EntryAuthority (each entry is fresh once or already committed ambiguous at its W),
NoFreshReuse (one ack cannot authorize two clean entries), OriginalCoordinates,
FailedOwnerQuarantined (child failure retains quarantine before merge),
ExternalExclusion (B cannot own while original actor remains alive),
ExactConfirmation (including wrong-token/group input) and locally observed
terminal retirement/ineligibility, not omniscient remote cleanup. Normal healthy
return explicitly drains its external effect; ExternalExclusion covers the
independently surviving ambiguous workload. Add witnesses for fresh normal
release, lost-ack conservative recovery, actual post-entry loss, sibling W drift,
late ack and failed-child parent progression. Isolate mutations for reused witness,
omitted ambiguity, missing recovery-W CAS overwriting a newer coordinate/terminal
snapshot (a separate preservation oracle), coordinate rebinding, missing failure transfer,
release after failure and false external completion, each exact named property.
Only selected fairness assumptions can claim progress; initial model is safety
and bounded reachability witnesses, leaving existing seven LateProtectedStep
profiles to qualify their separately stated external-stop/service liveness.

Native controls select reachable source mutations after repair. A baseline red,
compile error, timeout or an earlier unrelated assertion cannot count as a killed
mutant. Freeze all final source/input pins, rerun36 baseline controller/test rows
plus justified witness flanks, formal profiles, exact source controls, current
packages/guards, and get Astra implementation/evidence reviews before R05 closeout.
R06-R08 remain pending, including actual final-HEAD hosted CI.
