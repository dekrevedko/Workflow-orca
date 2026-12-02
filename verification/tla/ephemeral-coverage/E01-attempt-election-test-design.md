# E01 — ephemeral attempt-election model and test design

Status: historical Astra-approved design, now implemented. See the
[E01 evidence record](E01-implementation-evidence.md) for execution and closeout review.
The design below retains its original pre-implementation bounds and scope.
Integrated source HEAD `2c45c9b1aa6c17f3864e0569c212406a13cc0106`, master
`a8c89472d3f87c550b8489eebdb546d29893562b`, synced 2026-11-27.
The merge changed durable recovery and runner provenance; E01 source/tests/contracts
are byte-identical to initial tested HEAD `3a6acffca6c010a258223dd3096e02a2beb6cb34`.
The [E00 inventory](E00-coverage-inventory.md) records current discovery/execution.

## Question and scope decision

Verify one attempt's immutable election across timer, business observation, wrapper
failure, synchronous timeout hook and delayed notification. Expose equality without
timer help and observe the committed marker/cause through root, branch and item paths.
Reuse the 16 compiled election rows; add targeted assertions/schedules rather than
copying excluded DeadlineExecutionTests. A small dedicated ephemeral model is justified
because no existing model explores this gate/hook/notification protocol. The durable
step-outcome model describes stream CAS and cannot establish this local protocol.

Requirements: [adversarial runtime coverage](../../../openspec/specs/quality-and-verification/spec.md#requirement-runtime-concurrency-and-identity-invariants-have-adversarial-coverage),
[timeout authoring and retry rules](../../../openspec/specs/workflow-authoring/spec.md#requirement-workflow-wait-and-step-timeouts-have-distinct-authoring-scopes),
[deadline verification](../../../openspec/specs/quality-and-verification/spec.md#requirement-deadline-and-operation-identity-semantics-are-executable).
Original/cause assertions also follow [typed success projections and original errors](../../../openspec/specs/workflow-contracts/spec.md#requirement-workflow-success-projections-and-output-waits-are-typed)
and [typed state/output querying](../../../openspec/specs/management-and-querying/spec.md#requirement-typed-committed-root-state-and-output-are-queryable).
Use the current owning requirements; any discovered contradiction is recorded before
changing product semantics. No durable CAS, retry, resource-pool, host-shutdown or
external-effect correctness claim belongs in E01. Those remain E02 onward.

## Existing controls: what they establish

`OrcaCore.Engine.Ephemeral.Tests.Execution.StepDeadlineElectionTests` currently has
16 discovered/executed rows (all passed in E00):

| Method | Rows | Boundary established / missing assertion |
|---|---:|---|
| `ElectedTimeoutSurvivesWrapperFailureBeforeDecisionPublication` | 2 | Timer elects timeout, friend hook is held, faulted/cancelled wrapper cannot bypass it |
| `WrapperFailureBeforeObservationDoesNotNeedATimerCallback` | 2 | Before-deadline wrapper failure/cancellation terminates without a timer; original exception preserved |
| `StepResultIsElectedAgainstItsDeadline` | 7 | Equality timer enabled in 3 shapes; after deadline with timer suppressed in 3; before by one tick in root. Synchronous success; branch/item merge ignores result values |
| `ResultElectedBeforeDeadlineSurvivesDelayedPhysicalSettlement` | 1 | Root success elected early, WorkCompletionPending holds wrapper, expired timer cannot replace success; state 99 observed |
| `TimeoutKeepsPhysicalOwnershipUntilLateReturnOrFailure` | 4 | Root losing result/failure cannot change retained state/status; early rearm control; passive settlement tracks late work |

Also credit `SettlementReceiptTests.LogicalTimeout_DoesNotSettleBlockedPhysicalWork`
(6 shapes/retention rows) and OriginalStepFailureTests for their actual assertions.
They do not already assert timer-suppressed exact equality or precise timeout code.
The public branch/item merge must use its child marker to detect wrong publication.

## Source actions and reachable cuts

Source: `src/OrcaCore.Engine.Ephemeral/Execution/StepAttemptDecision.cs` and
`InMemoryExecutionStateAdapter.cs` (`ExecuteStepAsync`, `TimedOutStepResult`).

| Design action | Actual source boundary / constraints |
|---|---|
| Observe business outcome | `ObserveAsync` sees returned value, returned Failed value, or thrown error. Treat these as distinct markers. This is runtime observation, not a producer completion timestamp |
| Observe wrapper failure | Alternative source path: lifetime/cancellation wrapper faults/cancels before business observation. Its task is complete before `WaitForResultAsync` fallback. Do not also schedule an independent business outcome on that same alternative |
| Elect | One actual lock critical section: retain existing winner, otherwise sample GetUtcNow and elect result iff observation exists and sample < deadline; timer before deadline returns remaining duration without electing |
| Return timeout hook | After lock, exactly the first timeout elector invokes synchronous `timedOut()` before its own `TrySetResult`. In production this starts fire-and-forget CancelAsync; user handler completion is a separately owned obligation, not necessarily this notification gap |
| Publish decision | First elector's TrySetResult after hook (if timeout); result notification before its own observer returns. Model competition with a timer's held hook and another observation explicitly |
| Finish physical wrapper | Business source waits for its own ObserveAsync return; wrapper-failure alternative may already be complete. When timer owns the held hook, a losing business observation can finish while notification is pending. When business observation itself elected timeout, it cannot finish before its own hook/notification |
| Consume decision | After decision or physical task wakes WaitForResultAsync, fallback runs the same election guard if notification is pending. Winning wrapper failure preserves original error/cancellation; a previously elected timeout stays pending until its decision is published |
| Adapt outcome | Adapter accepts a successful business result only after authorized decision + physical task completion; otherwise materializes WF-STEP-TIMEOUT or timely business/wrapper failure. This projection is checked against runtime C#, not a proof of arbitrary adapter code |

Physical body return, ObserveAsync return, lifetime-wrapper completion and capacity
release must not be conflated. E01 retains only completion boundaries needed by the
election; E02 expands physical-capacity accounting. Existing WorkCompletionPending is
a valid friend seam after operation observation and before wrapper completion.
Use direct StepAttemptDecision construction for the held timeout-hook schedule;
arbitrarily blocked user cancellation handlers do not prove that particular gap.

## Finite model design

Suggested module `EphemeralAttemptElection.tla`, separate contract predicates/module,
and `profiles.json` under `verification/tla/ephemeral-attempt-election/`, implemented
in E01 using the existing pinned runner. Final names may change without semantics.

Bound: one logical occurrence/attempt; one business observation OR one pre-observation
wrapper-failure alternative; zero/one early and zero/one due timer invocation independently,
including first-ever due invocation with no early callback; finite UTC regions before/equal/after; one physical
completion and one consumer result. No symmetry/liveness reduction. Initially ordered
clock regions abstract clock movement; backward UTC is an explicit executable-only
check below and is excluded from this first finite-model claim.

Retain independently observable state: raw gate-visit observations (source, clock
region and payload/shape) and an immutable first-decisive-visit oracle, current winner,
outcome kind, timeout-hook entry/return,
decision-published value, observation/physical readiness, consumer verdict, committed
marker/failure projection and timeout-dispatch count. Store original/late markers
separately so an oracle never reads only the same winner variable the mutation changes.
Derive the oracle from visits independently: a pre-deadline timer visit is nondecisive;
the first business/wrapper visit before deadline requires Result; a first decisive
visit at/after deadline requires Timeout. Assert both directions. Later gate visits
cannot revise that oracle. The real gate stores result-vs-deadline only, not the
payload/error cause; outcome/cause fields here are ghost observations. Source does
not read UTC when it finds an existing winner. Do not assume a correct next state.

Safety predicates:

| ID | Independent obligation |
|---|---|
| AE01 TypeAndReachability | Types, bounded counters, source-path exclusivity; no physical completion before that path's required hook/notification steps |
| AE02 ImmutableElection | Once the first-election record exists, current winner and cause remain that decision; due timer cannot replace a timely result |
| AE03 DeadlineEligibility | First decisive visit before deadline iff Result is required; at/after iff Timeout is required. Early timer-only visit leaves no election. Neither premature timeout nor equality success is allowed |
| AE04 CausePreserved | Consumer timeout/failure/result agrees with first-election record and original outcome. Wrapper fault/cancel cannot escape ahead of a pending elected timeout |
| AE05 AuthorizedPublication | Successful marker comes only from a timely elected business success and correct completed wrapper; failed/timed-out attempt leaves prior committed marker and never runs downstream success path |
| AE06 SingleTimeoutDispatch | At most one timeout hook is requested; publication never claims an outcome different from the elected one |

AE01 source-path constraints are source correspondence checks, not fairness assumptions
that remove unsafe schedules. TLC safety uses no fairness. A pending external body
with no timer delivery, a held external hook/wrapper, or a logically terminal projection
with a physically running loser is legitimate. An explicit external-wait/terminal
self-loop must require no enabled internal work; never mask an internal wedge with a
blanket self-loop. Check internal enabledness independently from optional external input.

E01 is safety-only: no temporal or eventual workflow/consumer-completion claim. This
keeps arbitrary user/callback return outside its obligation. Conditional liveness and
assumption-removal controls can be designed in E02/E03 if needed; they are not E01 gates.

## Witnesses and mutations

Every witness deliberately negates a named target and retains its trace. Normal
profiles must finish their complete finite search. Mutation controls must fail the
configured property with the intended transition; an unrelated AE01 failure is not
credit. Verify mutant reachability before reporting it detected.

| Profile intent | Required reachable trace / named failure |
|---|---|
| Timely result | Business marker observed before deadline, result published, wrapper settles, correct marker committed |
| Equality without timer | Business success observed at equality with timer never invoked; timeout wins and no success marker commits |
| Timer-held gap | Timer wins; synchronous hook held; faulted/cancelled wrapper or losing business observation becomes ready; no consumer fault/result before timeout publication |
| Result then late timer | Timely result elected, wrapper completion held, clock expires and timer runs; result and exact marker survive |
| Late throw | Timer timeout first, business throw later; no original business exception replaces timeout |
| Early timer | Before-deadline timer yields remaining time and elects nothing; later result wins or due rearm elects timeout |
| `StrictGreaterExpiry` | Mutate >= to >: exact-equality no-timer trace violates AE03 |
| `PrematureTimeout` | Elect Timeout on a first timely business/wrapper observation: independently derived AE03 rejects it, even if implementation winner/cause fields agree |
| `OverwriteWinner` | Remove retained-winner guard: late due timer after timely election violates AE02; hold wrapper so the schedule exists |
| `WrapperBypassesElection` | Treat absent notification as permission to propagate completed wrapper failure without Elect: timer-held gap violates AE04 (matches existing friend regression) |
| `PublishLosingMarker` | Apply late/failed body's success marker regardless of selected timeout: AE05 |
| `RepeatTimeoutHook` | Re-elect deadline on wrapper fallback while timer hook is held: more than one dispatch violates AE06. Clock-aware re-election that leaves same enum value is not enough to test AE02 |

The mutation suite separates implementation/source defects from deliberate faulty
variants. Model changes that only make impossible physical completion reachable are
abstraction errors to repair, not evidence that the product fails.

## Deterministic C# schedule design

Keep StepDeadlineElectionTests as the focused home unless a named fixture already
establishes the exact behavior. Candidate names below are design identifiers, not
implemented tests or observed outcomes. No sleep orders an interleaving. Blocked work
is released in finally, late tasks observed, and passive settlement awaited before
disposing dependencies. Timeouts are hang guards only.

| Test ID | Schedule and positive/negative assertions |
|---|---|
| T01 equality-isolation | Timer-suppressed clock; synchronous success at deadline−1 tick, deadline, deadline+1 tick for root/branch/item. Before: returned marker 99 observable in state/output or child result; at/after: detached WF-STEP-TIMEOUT, no downstream success/Return marker and no wrong merge input. Branch/item early-success control must actually project child result, not just return parent |
| T02 business-failure election | Suppress timer; actual thrown error and returned StepResult.Failed before/at/after deadline via suitable named public step. Timely failure retains Same(original) when contract provides original; at/after exposes detached timeout code and null Original/InnerException. Compare full applicable cause/path/item identity; no fabricated Original timeout object |
| T03 asynchronous observation | Hold async result/throw behind barrier, advance clock independently, release it with timer suppressed. Cover before/equal/after at helper level and representative public root/branch/item paths so async completion observation is not inferred from synchronous Body |
| T04 wrapper fallback | Extend direct friend control to expired/equal wrapper fault/cancel with no timer: prepare already-complete wrapper at deadline−1, move UTC to deadline, then call WaitForResultAsync and expect false. Eligibility is fallback observation time, not Task completion time. Retain original timely fallback and both existing timer-held-hook rows; deliberately observe the losing fault/cancellation during teardown |
| T05 hook-gap business loser | Direct friend timer holds synchronous timeout hook; business success/throw observer runs and may finish while decision is unpublished. Consumer remains pending, then receives timeout; no second hook or successful projection. Body-elects-timeout alternative cannot mark physical done before its own hook returns |
| T06 result stability | Reuse WorkCompletionPending for timely result then late due timer; strengthen public branch/item success marker as needed. Do not invent a hook before successful decision notification that source cannot expose |
| T07 timeout cause and late work | Strengthen I05/I06 with exact WF-STEP-TIMEOUT/path and immutable detached failure facts; after late return/IOException compare same selected cause and retained state; receipt pending before release/complete afterward. Business failure control demonstrates original object behavior separately |
| T08 backward UTC / early rearm | Controlled TimeProvider moves UTC backwards while test-controlled timer fires early against original absolute deadline; assert no timeout/result committed at early callback and requested remaining interval is correct. At original UTC deadline, fire due callback and assert timeout. Use a test clock capable of independent UTC/timer control; FakeTimeProvider's normal Advance alone does not prove backwards-UTC behavior |

Use distinct parent/child/late markers and recorded Then/Return/merge counts. Under
WhenAll a failed only child suppresses merge; to inspect failure causes use the real
failure projection/output wrapper, or a WhenAllOutcomes sibling control with a typed
failure outcome. Ancestor workflow cancellation/deadline is excluded from these tests
so it cannot masquerade as step timeout. Capture runtime-created operation ID/ordinal
from real StepContext if needed for single-attempt correspondence; public projections
deliberately hide active coordinates. StepAttemptDecision returns bool, and
TimedOutStepResult is private: do not claim either exposes StepAttemptTimeoutException
metadata or invoke a private helper to invent a test seam. Full retry/typed coordinate
qualification remains E02.

## Evidence and E01 completion criteria

1. Sync master and recheck this design's source cuts; Astra reviews any material delta.
2. Implement only the E01 module/profiles/crosswalk and missing assertion/schedule gaps.
   Use independent contract predicates. Record bounds and excluded clock movement.
   Extend runner input provenance for this module to hash its owning quality,
   authoring and workflow-contract requirement files; the current default manifest
   does not include all of them. CI wiring remains E08 unless needed for the case.
3. Run completed normal safety searches and named witnesses/mutations through
   Invoke-TlaModelCheck; preserve hashes, traces and result classes. No liveness credit.
4. Run focused election and affected authored/ownership tests; confirm intended rows
   actually execute. Demonstrate that exact-equality and wrong-cause controls detect
   the modeled fault. No passing counterexample from an unrelated property counts.
5. A product bug requires minimized failing C# evidence before fix and a focused owning
   change; no bug is established merely by this design. Avoid broad unrelated edits.
6. Astra reviews final source/model correspondence and evidence. Update E01 status only
   after that review. E00 approval of this design alone leaves E01 Pending implementation.
