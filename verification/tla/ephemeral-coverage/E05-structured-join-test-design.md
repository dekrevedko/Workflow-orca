# E05 — public structured joins and item admission

Date: 2026-11-27. Status: implemented and independently reviewed by Astra 6.2.
The [original and supplemental design approvals](E05-astra-design-review.md) retain
their pre-implementation hashes; [final evidence](E05-implementation-evidence.md)
records actual counts, oracle refinements and finite limits.
Entry HEAD `41436fcec6ae3fbce23c5a8bdfc5fbdbaf78d0d0` includes fetched master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`. E00–E04 are reviewed and committed.

## Audit and credited coverage

Owning requirements: structured-fiber-execution's explicit deterministic merge,
one scope outcome, residual ownership, cooperative scheduling and bounded root
ForEach; workflow-authoring's accepted root-only Parallel/ForEach policies.
Public credit is only WhenAll and WhenAllOutcomes. Internal/historical WhenFirst,
WhenAny and FailFast paths are excluded. Core reducer/reference tests listed in
the csproj Compile Remove entries earn no executed credit.

Current `StructuredFiberExecutionPublicTests` executes 41 rows (entry baseline
41/41, zero skipped). It already covers success permutations (three seeded orders,
not exhaustive), empty lists under both joins, isolated fixed-codec state, pending
items behind two parked admissions, host ceiling one retaining parked slots,
failure waiting for parked siblings, retry yielding, throwing return/merge, public
cancellation/termination clearing waits and suppressing merge. OriginalStepFailureTests
adds two ordered aggregate rows, in authored execution order. E01–E04 qualify
physical late work and ownership separately; E05 will not duplicate those proofs.

Remaining gaps: exhaustive small-domain completion permutations with mixed failures;
explicit terminal-versus-final-child cuts through the actual lane; an independent
finite join/admission oracle separating item slots from runnable path tokens.

## Runtime additions (two declarations, planned 32 rows)

T01: Parallel versus ForEach × WhenAll versus WhenAllOutcomes × all six completion
permutations of three children = 24 rows. Every child initially parks on a unique
wait. Deliver through the existing INTERNAL EphemeralWorkflowEventRouter, with
public authored definitions/handles. Children 0 and 2 fail with distinct known
messages, child 1 succeeds. Before the last delivery assert waiting, no merge and
no continuation; after it, WhenAll must have ordered detached causes 0,2 and zero
merge/continuation, while outcomes must have exactly one merge and continuation
and complete ordered values [failure0,success1,failure2]. Preserve all six concrete
permutation names in discovery. Assert cleared waits and exact completion order.

T02: Parallel versus ForEach × cancellation versus termination × terminal-first
versus completed-first = 8 rows, using WhenAllOutcomes. Complete the first child.
For terminal-first, enter the last child's actual noncooperative business body on
an asynchronous gate, issue the public terminal command, await real instance token
cancellation and its actual lane enqueue notification, then release the body.
No merge/continuation may occur; await both ingress and terminal command plus
physical settlement. For completed-first, fully await the final child lane turn
and completed state before requesting the terminal command; exactly one merge and
continuation must remain committed. This is a pair of actual serialized cuts, not
an invented controllable interval inside last-child record/merge. All gates open
in finally, host StopAsync(Infinite) drains before disposal. No new production hooks.
If the public command ordering differs on source inspection, refine the schedule
with Astra before crediting a different boundary.

## Finite model

Implementation-audit supplement (review required before adding): T03 adds two
rows, WhenAll/WhenAllOutcomes, for three ForEach descriptors with limit two.
Item0 parks, item1 fails ordinarily and its freed slot must admit item2 while
item0 remains parked. Snapshot requires waits0,2, no merge and no continuation.
Finish item2 first: still waiting for0; finish0 last: All fails without merge,
Outcomes merges once in index order. This directly connects the mixed-failure
refill model witness to runtime, beyond the existing success-only refill test.
Revised total: three declarations / 34 rows. Original design approval remains
historical; record the supplemental approval separately in the review record.

New `ephemeral-structured-join/EphemeralStructuredJoin.tla`, independent
`StructuredJoinContract.tla`. Two fixed branches or three indexed items;
WhenAll/WhenAllOutcomes; item admission min(node,host), concurrency 1 and 2.
Fixed branches all exist immediately and wait only for runnable path tokens.
ForEach pending descriptors are distinct from admitted Runnable/Parked children;
parking releases path capacity but retains the admitted slot. External delivery
makes one parked child eligible; one lane turn records its terminal outcome,
admits replacement items and, when final, evaluates merge/failure atomically.
An ancestor terminal turn fences future child turns and suppresses merge. Completed
scope commands remain inert. Empty list evaluates its one merge at scope entry.
No asynchronous merge action or user-supplied last-child/merge gap is introduced.
User callback fault may fail that lane boundary without merge/continuation credit.

Finite profiles cover Parallel (2 children) and ForEach (3 children, limit1/2),
both policies, plus empty ForEach. Each child nondeterministically succeeds or
fails; outcome identities remain authored/index ordered independently of arrival.
Safety checks: at most one merge/resume; all terminal before join; ordered failure
or outcome values; ancestor terminal suppression; admitted nonterminal count <=
limit; parked items retain their slot; no orphan non-detached logical obligations.
Physical late ownership is an assumed composition boundary to E01–E04, not equated
with logical pruning or re-modeled here. No liveness/fairness claim. Keep deadlock
checks and separate enabled-work predicate; explicit stutter only when quiescent.

Witnesses must demonstrate reverse/mixed-failure order, failed sibling with parked
work, pending descriptor behind two parked items, replacement admission after
terminal, concurrency-one parked exclusion, ancestor terminal before final,
completed-before-terminal, empty merge, and callback failure. Mutations target
completion-order output, early join on ordinary failure, parked slot release and
repeated merge. Every mutant must violate its named independent property and
retain its trace; no parser/timeouts earn credit.

## Controls, qualification and closeout

Before runtime changes, design must be approved. No runtime defect is presumed.
Challenge actual runtime assertions in a detached checkout: reverse ForEach merge
ordering, count only runnable items for admission, and repeat a merge invocation.
Require exact intended failures plus a relevant positive control; restore source
bytes. If a baseline defect appears, reproduce twice before repairing, use the
owning requirements and widen affected regressions/review as needed.

Freeze an implementation checkpoint and retain source manifest/empty diff, model
inputs/logs, discovered exact TRX names, outcomes and compact portable hash ledger.
Run full ephemeral suite, selected crosswalk/accounting guards and core suite if
shared behavior changes. Refresh inventory declaration totals without changing
retired dispositions. Fetch master before review and commit; integrate changes
and requalify affected inputs. Astra reviews implementation, correspondence,
negative traces and archive before E05 closeout. Continue automatically to E06.
