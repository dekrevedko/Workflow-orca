# DAG orchestration verification plan

Resumable plan for `codex/dag-tla-coverage`, checkout `C:/oc-dag-tla-plan`.
Entry master: `b505c64f38d830535d429dd4fb26f9ba490df6f0` (2026-12-05).
The completed E00–E08, D00–D07 and R00–R08 series are ancestors of this
baseline. PR #44 and the architecture/DAG qualification in PR #58 also landed.
The fifteen dirty paths in the primary X: checkout belong to separate work.

Status: G00–G08 completed their source-bound qualification at `96914199`,
including the actual 15-workflow/88-job matrix and seven reviewed owning artifacts
(605 members). Its read-only attestation is historical in
[PR62](https://github.com/dekrevedko/Workflow-orca/pull/62). The G09 follow-up must
qualify its own final source; earlier green evidence is never substituted.

The owner subsequently authorized the raw projection CreatedAt follow-up on this
same branch (2026-12-06). G09's design/test/API gate and resumable sequence are in
`verification/tla/dag-coverage/G09-created-at-design.md`. G00–G08 retain their
qualification at the previously recorded sources; G09 needs its own reviews,
executions and final-head hosted attestation. The reviewed implementation is
checkpointed at `9b851665`; 44 focused, 319 full Durable and ten provider rows
pass, including 18 native cold lifecycle schedules. Two source faults are killed
with restored passing flanks. The exact two-property API candidate, 12-package
source capture and live inventory increment were reviewed. Current maintenance
and the final hosted gate are the remaining steps; see
`verification/tla/dag-coverage/G09-implementation-review.md`.

The owner authorized sequential coverage work, saved plans, periodic master
synchronization and Astra 6.2 reviews. This branch does not activate an old
OpenSpec task, qualify a release, or authorize its own merge. Commissioned
Astra reviews are technical reviews within this authoring session.

## Execution and evidence

Fetch master on entry, before each design/evidence review and coherent commit,
and at least every thirty minutes. Integrate at a coherent checkpoint and repeat
affected checks. Record current source, changed inputs and actual executed source
separately; earlier qualification retains its original identity. Preserve all
other checkouts and diagnostic artifacts. Use C: for new output; X: is full.

Each case follows inventory/question, reviewed design, executable regression and
controls, implementation if needed, actual evidence review, then a focused commit.
Canonical requirements govern expected behavior. A synthetic corruption fixture
is an integrity/recovery test, not evidence of an ordinary business transition or
a supported user repair API. Do not amend contracts merely to accept current code.

Capture compiled test discovery and exact executed names. Explicit worker and
database cases are separate from ordinary tests; skipped rows earn no execution
credit. Relational/process/package claims require the actual boundary. PostgreSQL
is the production target; SQL Server is experimental. A small finite model checks
its stated ordering and assumptions, not a verified refinement of the runtime.
Normal TLC searches must finish with a nonempty explored state set and empty
queue. Mutations/witnesses must violate exactly the named invariant; temporal
controls must name their sole property. Timeouts are inconclusive.

Store raw outputs in ignored `.codex-run/dag-coverage/`. Commit compact source
identities, result summaries and review records; avoid TLC state databases and
duplicated build trees. Final area completion requires actual final-head hosted
checks and inspected artifacts. A green build alone is neither review approval
nor whole-area completion. Keep the final read-only attestation outside its own
commit to avoid a self-referential evidence loop.

## Ordered cases

The inventory refines scope before each design gate. Reuse fresh executions of
adequate existing tests instead of adding duplicate tests/models.

| Case | Question and boundary | State |
| --- | --- | --- |
| G00 — inventory | What do current canonical requirements, compiled tests, provider/process fixtures and two finite models actually cover? Review this matrix and G01 design. | Complete; two Astra reviews approve G01 tests-first. Fresh Hosting baseline: 92 passed, 15 explicit NotExecuted rows receive no credit. See G00-astra-review.md. |
| G01 — integrity reconciliation | Can reconciliation clear a fault when an already-joined child's authoritative terminal output or cancellation cause contradicts its saved join? Preserve poison, slots and operation identity until authority agrees. | Local case complete: three-provider red/green, three killed source controls/six flanks, all 172 ordinary Hosting rows pass. Both final Astra peers approved the exact archive/receipt; see G01-astra-review.md. G07/G08 hosted gates remain. |
| G02 — competing creation | Force two genuine relational hosts to observe the same absent start key; verify the single winner, exact replay and typed changed-input conflict with no losing writes. | Local case complete: twelve provider schedules, three killed source controls/24 positive flank rows; all three Astra peers approved, no production changes. See G02-astra-review.md. |
| G03 — captured turns on relational stores | Does a prepared receipt survive capacity deferral while an old captured turn remains unable to use a replacement owner's larger limit? Reuse the in-memory schedule on genuine PostgreSQL and SQL Server. | Local case complete: six provider schedules, scoped admission error repair, four killed controls/16 flank rows, all 174 ordinary Hosting rows pass. Both final Astra peers approved the exact packet; see G03-astra-review.md. |
| G04 — prepared receipt authority | Model competing joins, changed authored rank, parent cancellation, capacity and turn/version changes without conflating a detached prepared input with current eligibility. Bind controls to native admission/receipt fixtures. | Local case complete: seventeen profiles (two completed normals, nine mutations, six witnesses), 25 focused native identities, one killed registry control/four flanks, all 175 ordinary Hosting rows. Three Astra peers approve the frozen packet; see G04-astra-review.md. |
| G05 — addressed observation | Audit cursor/recipient replacement, first usable wake, stale acknowledge and terminal wait subscribe/recheck. Reuse existing provider/process tests; add a finite model only for a distinct remaining ordering question. | Local case complete: 47 distinct passes including three new provider rows, two killed controls/eight positive flanks; both Astra peers approve exact packet. See G05-astra-review.md. |
| G06 — installed public recovery | Exercise package-only public DAG start/replay/conflict, cold reopen, dependent typed output and cancellation against relational stores. ProjectReference process proof is a separate boundary. | Local case complete: clean d43444b1 source/all 4,546 inputs, twelve packages, six actual application phases plus separate metadata, eleven intended evidence rejects; both Astra peers approve. StartedAt repair and nineteen corpus/package guards separately reviewed. See G06-astra-review.md. |
| G07 — exact qualification | Bind every required DAG model profile/configuration and native test name to actual source. Cover DAG hosting/process-probe/provider-certification inputs in CI, reject incomplete searches/empty selections/skips and wrong source. | Complete at clean 9c25a67f: all seven owning hosted jobs, 47 profiles, 999 selected rows, installed journey and 24 classifier probes; all seven archives/605 members reviewed. See G07-astra-review.md. The wider PR's R08 inventory failure remains G08 integration work. |
| G08 — area closeout | Re-run the scoped final source, controls, provider/process/package checks and final-head hosted matrix; inspect artifacts and obtain Astra reviews. Update roadmap with explicit limitations. | Complete at 96914199: actual 15-workflow/88-job gate, seven owning artifacts/605 members and reviewed read-only attestation in PR62. See G08-closeout.md and G08-astra-review.md; its historical qualification does not cover G09. |
| G09 — raw projection origin | Preserve original creation through ordinary checkpoint and continue-as-new recovery, qualify optional date metadata and retained-prefix fallback without read-side repair. | Implementation reviewed and committed at 9b851665; focused/full/native/control/wire evidence passes. Live API/source bookkeeping and the new final-head hosted matrix remain. See G09-created-at-design.md and G09-implementation-review.md. |

G00 inventory and case records live under `verification/tla/dag-coverage/`.
To resume G09, inspect PR62's actual current-head gate and read-only attestation.
The live successor selects 704 ordinary, 329 guards and twenty explicit rows;
the historical G07/G08 receipts retain their 999-row selections. Parent/controller rows include
twelve inherited plus eight G01/G03/G04 rows. Three worker entrypoints are child
evidence only. All four planned areas have source campaigns; additional deployment,
performance, server-restart or unbounded correctness work is a separate scope.

## Entry synchronization

- Fetched master at entry; created the branch directly from `b505c64f`.
- Current master has all thirteen push workflows completed successfully, including
  both dedicated DAG workflows. This confirms their configured checks only.
- Existing F04 cancellation classification/replay repair is present. Progression
  tasks 3.1 and 3.2 are checked complete in the current owning change; historical
  open-task footers do not reopen them.

## Subsequent synchronization

Master advanced to `90dbb335` during G03 qualification. The reviewed automatic
merge `2c269d77` preserves all incoming publication/guard changes and passed all
eighteen affected corpus guards. Historical G03 runtime proof stays at its own
executed source. See `verification/tla/dag-coverage/master-sync-90dbb335-review.md`.

Master advanced again to `7d125ce0` during G07. Reviewed merge `ed2777b7` adds
eight acceptance-guide/published-preview pilot files without overlapping changes.
The earlier G07 results retain their actual `a7ffceb5` identity; fresh successor
qualification includes the complete merged Git tree. See
`verification/tla/dag-coverage/G07-integration-repair-astra-review.md`.
