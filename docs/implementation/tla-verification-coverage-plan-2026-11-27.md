# Engine protocol verification coverage plan

Created: 2026-11-27. Roadmap refreshed: 2026-12-05. E00–E08, D00–D07 and
R00–R08 are merged. The DAG G07 owning campaign passed at `9c25a67f`; earlier
DAG cases retain their recorded evidence sources. G08's final
checkpoint is accepted only by its own live hosted gate and read-only attestation
in [PR62](https://github.com/dekrevedko/Workflow-orca/pull/62).
Each area's qualification retains its recorded source, finite bounds and executed
boundaries. Commissioned Astra 6.2 reviews are technical reviews within authoring
sessions; no outside-author approval or release acceptance is asserted.

Branch: `codex/ephemeral-tla-coverage-plan`. Initial base: `origin/master` at
`960c0383c6eef477d97630d39cb55ef4844a1f36`. The dedicated worktree is
`X:/oc-ephemeral-tla-plan`; use the branch and this document to resume elsewhere.

The owner requested important cases one at a time, organized by engine area,
starting with the ephemeral engine. An **Astra 6.2 agent reviews plans and test design** (owner correction, 2026-11-27).
The owner also has parallel work: keep checking master and reconcile changes as
described below. This document records the execution order and the remaining
questions; canonical OpenSpec requirements remain the source of product semantics.
On 2026-11-27 the owner authorized automatic sequential completion of the remaining
ephemeral cases E03–E08 without pausing between cases. Keep each design/review gate,
master synchronization, validation and committed evidence; do not begin durable
implementation as part of this authorization.

## Resume and synchronize

1. Read the current area's linked plan, case ledger and last evidence/review record.
   Inspect branch status and worktrees before editing. For G08, read its completion
   rule and PR62's actual-head attestation; the detailed ephemeral ledger below is
   historical and does not reopen completed cases.
2. Fetch `origin master` on resume, before starting each case, before handing a case
   to Astra for review, and before committing it. During longer active work, check at
   least every 30 minutes. These are work-session checks, not a background automation.
3. Record the fetched master SHA and the current branch SHA in the case record.
   Inspect incoming changes to the engine, shared core, contracts, tests, models,
   runner and CI. A fetch alone is not integration or validation.
4. Merge a newer `origin/master` into this dedicated branch at a coherent checkpoint.
   If local work is unfinished, preserve it in a local checkpoint before merging.
   Never overwrite or clean another worktree, rewrite another branch, or silently
   discard unrelated edits. Resolve conflicts against current owning requirements.
5. After integration, revisit affected source mappings, atomic boundaries, bounds,
   expected outcomes and test discovery. Rerun the affected checks. Evidence from an
   earlier tree remains historical; repeat review if a reviewed assumption changed.
   If incoming work already covers a case, credit its actual assertions and avoid
   implementing a second version. If master advances during review, synchronize
   again and send the changed parts back for review before closing the case.

## Area order

| Area | Current scope | Entry condition |
|---|---|---|
| Ephemeral engine | Detailed cases E00–E08 below | Merged; [area verdict](../../verification/tla/ephemeral-coverage/E08-astra-review.md) and [master integration review](../../verification/tla/ephemeral-coverage/E08-master-sync-astra-review.md) retain their sources and limits. |
| Durable execution and messaging | [D00–D07 plan](tla-durable-verification-plan-2026-11-27.md): competing commits, recovery, leases, waits/timers and step outcomes | Merged in [PR51](https://github.com/dekrevedko/Workflow-orca/pull/51); [recorded closeout](../../verification/tla/durable-coverage/D07-closeout.md). |
| Durable resource governance | [R00–R08 plan](tla-resource-governance-verification-plan-2026-11-29.md): grants, closure, resize, adoption and execution seams | Merged in [PR54](https://github.com/dekrevedko/Workflow-orca/pull/54); [recorded closeout](../../verification/tla/resource-coverage/R08-closeout.md). |
| DAG orchestration | [G00–G08 plan](tla-dag-verification-plan-2026-12-05.md): admission, child facts, cancellation, joins, observation and installed recovery | G07 owning campaign passed at 9c25a67f; G00–G06 retain their case sources. [G08 closeout](../../verification/tla/dag-coverage/G08-closeout.md) specifies the actual final checkpoint's hosted gate; [PR62](https://github.com/dekrevedko/Workflow-orca/pull/62) will record its read-only completion attestation after that gate. |

These are separate area campaigns, with separate branches, scope and evidence.
The remainder of this document preserves the original ephemeral plan and ledger.
Shared changes must account for their other consumers. Cross-mode fixes use the
existing owning change or a focused OpenSpec change when required.

## Method for every case

* **Audit first.** Identify the authoritative requirement, current source boundary,
  compiled tests and existing model coverage. Distinguish a gap in evidence from
  a suspected defect. A case may close by confirming existing coverage; a new TLA+
  model is justified only by a remaining ordering/ownership question.
* **Write the test design before implementation.** Map each safety/progress property
  to source symbols, locks/lane boundaries, deterministic C# schedules and evidence.
  Use existing authoring/facade paths where available. Internal ingress evidence
  must remain labeled internal; the selected ephemeral packages do not export a
  general live event-delivery/resumption API.
* **Use Astra.** Request a separate `gpt-6.2-astra` agent to review each case's plan and
  test design before implementing it. Provide the exact tree, requirements,
  assumptions, bounds, properties, schedule assertions and mutation expectations.
  Resolve blocking findings in the design. Record the verdict and limitations.
* **Keep the model small and honest.** Model competing operations separately when
  source exposes them separately. Use the smallest finite domain that reaches the
  risk; describe excluded generations, arrivals and failures. Check safety without
  fairness. State external assumptions separately from internal scheduling fairness.
  Retain deadlock checks. `[Next]_vars` permits semantic stuttering everywhere;
  add an explicit terminal/quiescent Next self-loop only where needed for TLC's
  deadlock check. Check enabled internal work separately so a self-loop cannot
  conceal an unexpected local deadlock.
* **Challenge the oracle.** Keep properties independent of the transition being
  checked. Include a reachable witness for each essential schedule and targeted
  mutations that violate the named property. For a progress claim, include a
  positive control and an assumption-removal trace. Wrong violations, parse errors,
  timeouts, skipped tests and unfinished temporal analysis earn no passing credit.
* **Connect to execution.** Use controlled clocks, barriers and notifications; guard
  timeouts only detect hangs. Assert the intermediate ownership boundary as well as
  the final state, exact occurrence/attempt identities and forbidden side effects.
  Release blocked work in `finally`, observe late failures and await settlement.
  Do not equate terminal output/status with physical settlement.
* **Classify counterexamples.** Distinguish contract contradiction, abstraction
  error, implementation defect and unsupported assumption. Reproduce an actionable
  implementation defect in a deterministic failing C# test before repairing it.
  Use the existing owning change, or create a focused OpenSpec change if needed;
  do not weaken the property to make the implementation pass.
* **Close one case.** Run appropriate focused checks and affected regressions; run
  broader suites when shared behavior changes. Have Astra review final correspondence
  and evidence. Record exact revisions, actual test identities/counts, outcomes,
  limits and review. Commit a coherent case before starting the next. A planning
  review does not establish runtime correctness or completion of any case.

Each case record belongs under `verification/tla/ephemeral-coverage/` once case
execution starts. Use `E01-...md` etc.; include: status, last master sync, checked
tree/diff hash, requirement anchors, source/actions, compiled test names, gap
decision, bounds/fairness, commands/results, controls/witnesses, Astra review and
next action. Reuse current runner manifests and ignored `.codex-run` outputs;
retain compact reviewed evidence rather than copying large state databases.

## Existing evidence to preserve

| Protocol | Existing evidence | What it does not settle by itself |
|---|---|---|
| Start ownership | [Start model](../../verification/tla/start-idempotency/README.md): retained bindings, four single-attempt callers, open host | Host close/stop and provisional cleanup internals |
| Start-key retirement | [Retirement model](../../verification/tla/start-key-retirement/README.md): pins, captured decisions, replacement, old-handle identity | Repeated generations, count-pressure selection, shutdown progress |
| Wait ownership | [Full-bound qualification](../../verification/tla/wait-ownership/full-bound-results.md) and [composition argument](../../verification/tla/wait-ownership/composition.md) | Host shutdown, physical resource accounting, complete scheduler/retention behavior |
| Attempt winner | `StepDeadlineElectionTests` and `Execution/StepAttemptDecision.cs` | A new finite model is a candidate; test files with similar names may be excluded |
| Structured execution | Compiled `StructuredFiberExecutionPublicTests` includes public completion-permutation reference checks; excluded core reducer/reference fixtures are historical design input only | End-to-end ownership across every late callback, retry and terminal barrier |
| Host ownership and settlement | `ShutdownOwnershipTests`, `ShutdownBoundaryTests`, `ShutdownDrainTests`, `HostShutdownTests`, `Ownership/SettlementReceiptTests` | A finite transition model of stable quiescence is a candidate |

The wait pilot's earlier failing/timeout reports are historical. Its later
qualification completed both literal observers at the recorded finite bounds;
the original joint searches remain inconclusive. Keep these claims distinct.
No existing results are newly rerun merely by writing this plan.

## Sequential ephemeral case ledger

| Order | Case | Status | Next deliverable |
|---|---|---|---|
| 0 | E00 — current-source and executable-coverage inventory | Complete; Astra reviewed | [Inventory and current evidence](../../verification/tla/ephemeral-coverage/E00-coverage-inventory.md) |
| 1 | E01 — attempt deadline election and publication | Complete; Astra reviewed | [Implementation, bounded results and review](../../verification/tla/ephemeral-coverage/E01-implementation-evidence.md) |
| 2 | E02 — retry authority and physical capacity | Complete; Astra reviewed | [Implementation, bounded results and review](../../verification/tla/ephemeral-coverage/E02-implementation-evidence.md) |
| 3 | E03 — shutdown admission and stable quiescence | Complete; Astra reviewed | [Implementation, bounded results and review](../../verification/tla/ephemeral-coverage/E03-implementation-evidence.md) |
| 4 | E04 — queued resource grant versus terminal cancellation | Complete; Astra reviewed | [Exact-grant fixes and evidence](../../verification/tla/ephemeral-coverage/E04-implementation-evidence.md) |
| 5 | E05 — structured joins, item admission and residual work | Complete; Astra reviewed | [Public joins and evidence](../../verification/tla/ephemeral-coverage/E05-implementation-evidence.md) |
| 6 | E06 — wait/timer handover against current execution | Complete | [Implementation/evidence](../../verification/tla/ephemeral-coverage/E06-implementation-evidence.md) and [Astra review](../../verification/tla/ephemeral-coverage/E06-astra-review.md) |
| 7 | E07 — start, retention and settlement seams | Complete | [Implementation/evidence](../../verification/tla/ephemeral-coverage/E07-implementation-evidence.md) and [Astra review](../../verification/tla/ephemeral-coverage/E07-astra-review.md) |
| 8 | E08 — CI, evidence and area closeout | Complete; Astra reviewed | [Implementation/evidence](../../verification/tla/ephemeral-coverage/E08-implementation-evidence.md), [area record](../../verification/tla/ephemeral-coverage/area-coverage-2026-11-27.md) and [final review](../../verification/tla/ephemeral-coverage/E08-astra-review.md) |

### E00 — establish the actual coverage baseline

Inventory canonical requirements in `quality-and-verification`, `workflow-authoring`,
`structured-fiber-execution`, `runtime-resource-governance`,
`event-routing-and-waits`, `management-and-querying` and
`wait-ownership-model-verification`. Map the current compiled-plan execution path,
not the removed legacy interpreter. Inspect the ephemeral/core `.csproj` compile
exclusions and test discovery; retain exact executed identities for credited cases.
Reuse the [post-interpreter-removal coverage inventory](../../openspec/changes/reshape-developer-facing-interfaces/artifacts/phase-g/coverage.md),
then confirm its mappings on the current tree. Include the DeveloperSurface behavior
scenario hosts where they supply the actual public runtime assertion. Core reducer
files also have exclusions; inspect them before assigning any execution credit.

Classify each planned assertion as covered, partially covered, missing, intentionally
unsupported, or blocked by an unresolved contract. Start with existing test/model
results and rerun only what is needed to establish current correspondence. Record
the old evidence SHA, the current SHA, and relevant source changes separately.
Do not award execution credit to excluded `DeadlineExecutionTests`,
`StructuredFiberExecutionTests`, `WaitMatchingTests` or other excluded files.

**Done when:** Astra has reviewed the matrix and E01's test design, the first gap has
an explicit question, and no baseline claim depends only on a test file's presence.

### E01 — attempt deadline election and publication

**Question:** Can a timer, a result/exception observation, or a wrapper failure change
an already elected winner or admit a result observed at/after its deadline?

Source: `Execution/StepAttemptDecision.cs` and step execution in
`Execution/InMemoryExecutionStateAdapter.cs`. Separate the election under its lock,
timeout/cancellation callback, decision notification, physical return and state
publication. The observer's clock sample, rather than an unknowable producer
timestamp, determines eligibility. Existing requirements already define the boundary.
The source samples `TimeProvider.GetUtcNow`; the first model's ordered time regions
must be an explicit abstraction. It must not silently claim a monotonic wall clock
or coverage of clock jumps. Audit the existing clock contract and record that limit.
The adapter explicitly rearms early timers, including after a backwards UTC
adjustment. Map this to an active C# assertion or retain it as an audit gap; the
initial model's ordered clock regions cannot discharge that behavior.

Candidate bound: one occurrence, one attempt, clock regions before/at/after deadline,
one result or failure observation, one timer path and optional wrapper failure.
Safety: one immutable winner; no new success at/after deadline; no re-election during
the callback-to-notification gap; committed state comes only from an authorized result.

Tests: reuse `StepDeadlineElectionTests`; include synchronous/async return or throw,
early/rearmed and deferred timers, pre-deadline election with delayed publication,
and wrapper failure while timeout publication is held. Run representative authored
root/branch/item paths. Use distinguishable old/new state and preserve original errors.
Mutation candidates: ignore the clock, overwrite a winner, treat notification absence
as absence of election. Each must violate its named property. Reach both legitimate
winners. Progress, if claimed, assumes the relevant callback/observer returns and runs.

**Done when:** completed normal/control searches and named C# assertions support the
same election boundary; late failure cannot replace the winner.

### E02 — retry authority and physical capacity

**Question:** Can a logically expired attempt publish into a retry, release another
attempt's capacity, or make settlement appear complete while its body is still active?

Extend E01 only with the necessary retry seam. Source: adapter retry/step paths,
`EphemeralInstanceLifetime.cs`, `Governance/ResourceGovernanceCoordinator.cs`.
Candidate bound: one logical occurrence, two policy attempts, distinct result markers,
one optional competitor, one physical throttle/pool with capacity one. Keep logical
path tokens separate from physical step/pool slots and optional item admission slots.
Use separate capacity layouts to expose allowed overlap versus blocked physical entry.

Safety: only the elected current attempt publishes; budget increments only at an
eligible retry transition; physical occupied capacity equals the outstanding exact
capacity leases and is released once. Other lifetime/callback obligations remain
separately owned and need not retain a physical slot. Late return/throw changes
neither the retry result nor terminal status.
Separate body return, lifetime-wrapper completion, capacity-release completion and
entered cancellation callback return. Check the required stable operation identity
and retry ordinals one/two against the current ephemeral context contract; add exact
identity assertions if only excluded fixtures currently assert them.
No claim that a retry enters while the same required physical slot is still held.

Tests: timeout/failure then zero/delayed-backoff retry; old body returns or throws after
retry selection and, in a layout permitting it, after retry success; cancellation
while retry is queued; competitor remains blocked until physical release. Check
ordinary return/exception controls and settlement receipt before/after release.
Mutate early capacity release and stale state publication. Never assume a token-ignoring
body returns for safety; conditional progress explicitly assumes eventual return.

**Done when:** the two-attempt model and compiled runtime schedules agree on authority,
budget and physical ownership. Credit existing governance/ownership tests where exact.

### E03 — shutdown admission and stable quiescence

**Question:** Can shutdown report `Completed` across an ownership handoff while an
admitted operation, physical body, callback or release continuation still uses the host?

Source: `Hosting/EphemeralHostLifetime.cs`, `EphemeralInstanceLifetime.cs`, facade
admission and compiled shutdown/settlement tests. Distinguish Open, Closed, Stopping
and Completed; both Open → Closed → Stopping and direct atomic Open → Stopping are
legal. Closed still lets accepted work drain. Distinguish observation
cancellation/deadline from cancellation of the shared stop operation.

Candidate bound: one accepted/unaccepted start, one physical attempt, one entered
callback, one producer-to-cleanup ownership handoff and two shutdown observers.
Keep creation of successor ownership separate from release of predecessor ownership
where the source exposes that interval. The final zero check and any cleanup-lease
acquisition it triggers share the host gate; do not split that actual atomic boundary.
Add accounting-fault behavior in its own profile.

Safety: admission closes at its defined boundary; closure alone does not abort accepted
work; acceptance/abort has one outcome; Completed implies stable quiescence, not merely
an empty visible registry; observer cancellation cannot cancel another observer/shared
join; an accounting fault cannot disappear into a successful completion.

Tests: pre-instance init racing close/stop; late timeout body; entered timer/cancellation
callback surviving disposal; final lease release racing a cleanup lease; cancelled
observer plus live observer; repeated stop; accounting fault. Reuse `Shutdown*Tests`.
Mutations: release predecessor before recording successor, ignore entered callback,
let observer cancellation stop the shared operation, clear sticky fault. Progress
requires owned work/callbacks to return and cleanup to run; retain Incomplete witnesses.

**Done when:** Astra confirms the stable-zero argument matches the actual shared gate,
and compiled tests assert ownership before and after the handoff.

### E04 — queued resource grant versus terminal cancellation

**Question:** Can a grant or resumed continuation target a closed obligation,
leak a slot, or hold the instance lane while waiting for saturated capacity?

First credit E02/E03 and existing `HostGovernanceExecutionTests` /
`ResourceGovernanceTests`. Add a model only for an uncovered transition in
`InMemoryExecutionStateAdapter.Resources.cs` and the governance coordinator.
Candidate bound: one holder, one waiter, one pending grant and optional terminal barrier.
Separate grant acquisition, owning-lane obligation check and release of an unused grant.
The availability notification is a wake to recheck capacity, not authority to consume
a grant. Test both transfer of an acquired grant to the exact live obligation and
return of that grant when the owning-lane check loses to terminal cancellation.
Model replaced/re-entered obligations only after a source-reachable schedule
establishes that risk; do not invent concurrent same-ID grants. To hold a resume,
block an earlier real owning-lane item; a producer's enqueued notification alone
does not prevent the consumer from running.

Tests: terminal cancellation before grant, grant before cancellation but before resume,
stale resume for an old obligation, sibling advancement while requester is parked,
release failure/background failure. Safety checks exact ownership, no post-terminal
step dispatch, conservation and one release. Mutate the obligation check or unused-grant
release. Do not import durable leasing, quarantine or distributed FIFO promises.

**Done when:** the gap is closed by existing evidence or a focused grant/cancel model
and compiled schedules; a source-backed remaining gap is explicitly carried forward.

### E05 — structured joins, item admission and residual work

**Question:** Can late child work, cancellation, or repeated wakeups cause a second
merge/resume, reorder committed outcomes, or admit too many items?

Source: shared `Core/Execution/ScopeReducer.cs` and scheduler/reducers; ephemeral
adapter branch/ForEach/merge/limit paths. Reuse compiled
`PublicParallel_ReferenceModelCompletionPermutationsProduceOneOrderedMerge` and
`PublicForEach_ReferenceModelCompletionPermutationsProduceOneIndexedMerge` in
`StructuredFiberExecutionPublicTests`, plus applicable discovered-current DeveloperSurface
scenarios. Excluded core reference/reducer fixtures supply design ideas only; add a
focused current test where needed rather than re-enabling obsolete suites wholesale.
Model only public accepted
policies: `Parallel` and `ForEach` WhenAll/WhenAllOutcomes. Check the public builders
and `workflow-authoring` specification together. Internal/historical WhenFirst and
WhenAny support and excluded tests receive no shipped public coverage credit.

Split into small profiles: two fixed branches for all-join/ordered outcomes; three
ForEach descriptors with concurrency two so a parked admitted item, a completing
admitted item and an unadmitted item coexist; a concurrency-one control. Keep path
tokens, item admission and physical body ownership distinct. Do not require progress
where admitted items depend on pending items.

Safety: at most one merge/parent resume; ordered outcomes independent of child
completion order; ordinary WhenAll failure waits for siblings; ancestor terminal
barrier suppresses merge; parked item retains admission while releasing its path token;
late losing work cannot publish. Scope logical completion follows its defined residual
obligation policy while physical late work remains owned under E02/E03.

Tests: all completion permutations, two failures ordered by index, empty snapshot,
parked item plus pending item, failed sibling while another remains parked, late work
after a terminal barrier, cancellation versus the last-child terminal commit,
throwing projector/merge,
and retry yielding to runnable sibling. Distinguish workflow `CompleteWithin`, structural
wait timeout and step-attempt deadline; reuse the compiled DeveloperSurface scenario
for ancestor terminal suppression where its actual assertions apply.
Order terminal and last-child commands through the real lane. Do not invent a
user-controllable gap inside a single serialized last-child/merge turn.
Mutate second merge, completion-order aggregation and release of item admission on park.
Use value-level C# tests for codec detachment and projector behavior rather than modeling
serialization. Progress assumes fair eligible turns and required external work return.

**Done when:** compiled public authored executions and independent reference assertions
support the same join/admission rules, including the non-progress exclusions.

### E06 — wait/timer handover against current execution

E04 audit carry-forward: canonical `workflow-contracts` requires resumed causation
identity, but the current public `EventEnvelope` has no CausationEventId member.
E04 asserts only exposed metadata/payload. E06 must resolve this contract/surface
discrepancy with source/consumer evidence and Astra review before area closeout;
do not infer causation coverage from the ordinary resumed-event tests.

Audit the existing wait model/crosswalk against current compiled execution, including
structured/dynamic waits, acceptance before successor, exact release, caller versus
workflow/host cancellation, stale timer identity and deduplication's retained lifetime.
Review source changes since the recorded qualification; retain all existing witnesses,
fault controls and both literal observer configurations.

Verify the compositional interface/frame and enabledness/fairness argument after any
model action change. Use a smaller joint bound to exercise a concrete-to-projection
comparison if it can detect a mapping error; do not call two passing searches an
automatically checked refinement. Preserve the reviewed mapping even if an automated
comparison is deferred with justification.

Only extend for a demonstrated missing seam, such as a queued callback after a terminal
barrier. Keep event arrival, clock dispatch and arbitrary user return assumptions
explicit. Reuse `WaitOwnershipModelTests`, `DeliveryRecoveryTests`, `TimerEventRaceTests`
and public authoring tests via the established internal router bridge.

**Done when:** current correspondence and projection assumptions are reviewed; changed
model profiles complete, representative runtime schedules pass, and historical
qualification is not silently relabeled as current-source evidence.

### E07 — start, retention and settlement seams

Audit E03 and existing start/retirement models before expansion. Remaining candidates:
provisional abort versus acceptance; age/count selection while physically unsettled or
pinned; cleanup of an old generation after same-key replacement; passive settlement
observation across retirement; timer/router records cleaned with the owning instance.

Reuse `ConcurrentStartTests`, `RetentionInterleavingTests`, `TerminalRetentionTests`,
`RetentionSweepTests` and `SettlementReceiptTests`. For count pressure use two eligible
units and capacity one; for repeated-key identity use at most two retire/reuse cycles
with exact generation IDs. Separate these profiles to contain state growth.

Safety: no retirement before eligibility; selection seals eligibility/retirement under
the shared gate and physical payload cleanup runs outside it. Model that interval
explicitly where competing operations can observe it. Retirement removes the complete
ownership unit at its public visibility boundary; old cleanup/handles never target a replacement; captured
replay/conflict decisions remain stable; passive settlement is governed by its actual
contract. Physical-unsettled protection is distinct from logical terminal status.
Mutate pin protection, exact binding comparison or settlement eligibility only for a
remaining uncovered property. Age selection uses a monotonic eligibility abstraction;
count/order/index bookkeeping and memory/performance bounds need separate C# evidence.

**Done when:** each candidate has an explicit covered/missing decision and justified
new checks; no claim of effect-safe retries or deduplication after retirement.

### E08 — CI, evidence and ephemeral area closeout

Make every adopted model's normal/control/witness profiles reproducible with the
existing pinned runner. Add focused path-triggered CI with artifacts and explicit
timeouts; verify changes to source, requirements, model, linked tests and shared runner
trigger the relevant checks. Use focused PR checks plus separately budgeted full-bound
jobs where necessary. Do not silently shrink bounds to fit a timeout. Check that actual
test discovery matches the credited names and that zero/skipped tests cannot satisfy
an intended case.

Review final coverage with Astra after syncing master. Every E00–E07 row must have a
case record, final status, exact evidence and limitations. A justified existing-coverage
closure is valid; unresolved safety gaps or incomplete required searches remain open.
Run affected engine/core regressions on the final integrated tree. Record latest master
and checked tree, CI status separately from local outcomes, and any deferred lower-risk
questions. Only then mark the ephemeral area complete and draft the durable-area plan.

## Current handoff

The final precommit fetch advanced master to `131cfbd0` (DAG/provider PR #49).
The reviewed original E08 closeout is preserved at `e25356be`. The new tested
two-parent merge is `78746a89542907b9915b75c409404cf73053ffbd`, tree
`11a92934826e9a3a57a45c8899f352a91a0d9971`, with master unchanged at the final
review fetch. Fresh qualification passes 691 ephemeral, 408 core, 47 selected
guards, all 324 required Infrastructure guards (including those 47) and five
incoming in-memory schedules. All twelve fresh packed DLLs equal merged Release
assemblies. Strict OpenSpec passes all 37 items; 42 validators, five routing
negatives over 1,044 paths and 44 historical comparisons pass. The actual combined
inventory is 441 physical files /1,838 declarations and 285 active files /1,150
declarations, with 866 retired dispositions unchanged.

The [integration report](../../verification/tla/ephemeral-coverage/E08-master-sync-implementation-evidence.md)
and [machine record](../../verification/tla/ephemeral-coverage/E08-master-sync-evidence.json)
retain 893 verified portable entries. All 721 semantic inputs match the original
E08 cut; its 216 model profiles, focused waits/runner checks and historical wait
qualification retain their actual revisions. All 117 provider/certification inputs
match master; no fresh database-container or hosted CI claim is made. The
[final integration verdict](../../verification/tla/ephemeral-coverage/E08-master-sync-astra-review.md)
approves this merged-tree closeout. The original E08 qualification below remains
attached to its original tested revision; the next durable entry remains a plan.

E00–E08 are complete and independently reviewed by Astra 6.2. The
[final area verdict](../../verification/tla/ephemeral-coverage/E08-astra-review.md)
approves qualification of checkpoint
`5292f94bdec6bdec1fdf92b9f64f74a44c0c7001`, tree
`6f65bf9cb0a222ce561108d5b2c1bb85a97bba4b`. Master `2e1afcc2` remains integrated
and unchanged at entry, periodic, candidate-review and final-evidence fetches.
Every one of the nine registered suites' 216 exact profiles meets its expected
criterion: 41 normal searches, two positive controls, 99 witnesses and 74 model
mutations. The final native run passes all 691 ephemeral, 408 core and 47 selected
guard names; zero additional/skipped/failed rows. All 42 validator checks pass,
five workflow negative controls reject, and both event filters cover 1,036 actual
owning inputs. The [E08 report](../../verification/tla/ephemeral-coverage/E08-implementation-evidence.md)
and [area record](../../verification/tla/ephemeral-coverage/area-coverage-2026-11-27.md)
retain the source identity and local limits; the archive has 1,223 reopened entries.
All seven prior case archives' 1,621 entries, tested trees and ancestry match.

Original E08 inventory is 439 physical files /1,829 declarations and 283 active files
/1,141 declarations; 866 retired dispositions remain unchanged. E06's eight
amendment stages and causation/runtime repairs remain qualified by the inherited
suite. E08 changes no production runtime or model/config/bounds. Historical wait
full-bound target proof retains its original `66f0bc15` revision; 44 authenticated
input/tool/checker comparisons preserve its applicability. All 28 focused/control
profiles and six real runner classifications ran freshly. The original six joint
searches remain inconclusive. Hosted CI remains unrun; no push or PR was requested.

The [durable entry plan](tla-durable-verification-plan-2026-11-27.md) is prepared for
a later task, beginning with D00 inventory and master/dependency synchronization.
The durable five-argument friend still supplies null cause, and pending-resume
cause/timestamp lineage needs an explicit persistence/provider audit. Do not
start durable implementation under this ephemeral authorization. The final Astra
verdict authorizes the completion statuses and review links in this closeout;
the implementation, numerical evidence and qualification limits retain their
reviewed identities. This area's implementation and evidence are complete.

Initial plan review: the [historical Sol review](../review/tla-ephemeral-plan-sol-review-2026-11-27.md)
applies to its recorded original draft. The owner subsequently selected Astra 6.2.
See the [E00 inventory and E01 design review](../review/tla-ephemeral-e00-astra-review-2026-11-27.md)
for the current inventory/design hashes, verdict and limitations. Implementation/test-design reviews
remain required at each case entry because the implementation base can change in parallel.
