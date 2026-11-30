# Durable protocol verification: next-area entry plan

Status (2026-11-29): D00–D07 implementation and frozen-source qualification complete, with final commissioned Astra6.2 technical reviews. D07 source7fdfc60b passed all52 hosted checks plus full local gates. The evidence/status successor requires its own final live HEAD checks; [closeout](../../verification/tla/durable-coverage/D07-closeout.md) and [PR51](https://github.com/dekrevedko/Workflow-orca/pull/51) distinguish both identities.
The owner authorized automatic sequential D01–D07 completion on this branch.
Branch: `codex/durable-tla-coverage-plan`,
worktree `X:/oc-durable-tla-plan`. Its base is the reviewed ephemeral closeout
`8e49d57b5ea3e2e61f6cbc7271415079d87664d8`, which already includes master
`131cfbd01e225c942ddc6d920839f812c0a3cbef`. Master ed1caad9 (SQL Server support-tier change) was integrated at f31435ad;
fresh complete324-case guard and twelve-package integration review passed at c93144b4. The initial planning anchor `2e1afcc2` is historical; re-fetch at
each case entry rather than assuming either SHA remains current.
The [ephemeral coverage ledger](tla-verification-coverage-plan-2026-11-27.md) and
[area record](../../verification/tla/ephemeral-coverage/area-coverage-2026-11-27.md)
retain that area's actual qualification and limits.

The owner authorized D00 and then D01–D07 on this separate branch. The [coverage inventory](../../verification/tla/durable-coverage/D00-coverage-inventory.md),
[raw baseline](../../verification/tla/durable-coverage/D00-evidence.json) and
[D01 test design](../../verification/tla/durable-coverage/D01-resumed-metadata-test-design.md)
are approved in the [commissioned D00 technical review](../../verification/tla/durable-coverage/D00-astra-review.md).
Before implementing D01, resolve its explicit metadata/persistence and dynamic
descriptor recovery design gates and obtain the required implementation-design
approval. Do not infer durable,
provider, migration or native qualification from the ephemeral tests or peer build.

## Entry and dependencies

1. Inspect branches/worktrees and preserve the primary certification checkout.
   Fetch master before each case, before review/commit and at least every30minutes.
   Integrate incoming work at a coherent checkpoint and revisit affected evidence.
2. Choose the durable branch/base explicitly. The ephemeral branch carries the
   reviewed E04/E06 runtime/shared-envelope changes. If master does not contain
   them, carry those dependencies through an explicit integration or start from
   the reviewed tip; do not silently assume they have reached master.
3. Inventory current compiled tests, exclusions, model/config/tool hashes,
   provider lanes, canonical requirements and active owning OpenSpec changes.
   File presence and a historical green result do not establish current execution.
4. Use Astra 6.2 for design before implementation and independent implementation/
   evidence review after frozen qualification. Keep portable raw inputs/results,
   expected counterexamples, exact assertion failures and source/test discovery.

For this run, commissioned Astra reviewers are same-authoring-session technical
peers. Their checks are separate from outside-session or owner merge approval;
no external independence is inferred. The [supplied E00–E08 review follow-up](../../verification/tla/ephemeral-coverage/E00-E08-owner-review-followup-2026-11-28.md)
records behavior/API scope, carried qualification and the unresolved pre-merge
review-policy choice. Preserve old verdicts and label current provenance accurately.

## Ordered execution and messaging cases

| Case | First question and existing foundation | Closure evidence to design at entry |
|---|---|---|
| D00 — current inventory | Complete; Astra reviewed. | [Actual coverage](../../verification/tla/durable-coverage/D00-coverage-inventory.md), [evidence](../../verification/tla/durable-coverage/D00-evidence.json), [D01 test design](../../verification/tla/durable-coverage/D01-resumed-metadata-test-design.md) and [review](../../verification/tla/durable-coverage/D00-astra-review.md). |
| D01 — resumed event metadata | Locally complete: [closeout](../../verification/tla/durable-coverage/D01-closeout.md) and [final technical review](../../verification/tla/durable-coverage/D01-astra-implementation-review.md). Qualified source1acf0ed2; hosted D07 remains separate. | [Implementation proposal/design](../../openspec/changes/repair-durable-resume-metadata/design.md), [frozen amendment](../../openspec/changes/repair-durable-resume-metadata/artifacts/amendment.json), [test design](../../verification/tla/durable-coverage/D01-resumed-metadata-test-design.md). |
| D02 — event/timeout occurrence authority | Locally complete: [closeout](../../verification/tla/durable-coverage/D02-closeout.md), [evidence](../../verification/tla/durable-coverage/D02-evidence.json) and [Astra approval](../../verification/tla/durable-coverage/D02-astra-implementation-review.md). | Qualified source bd32a969;48 targeted,41 model profiles,3 source controls,4 provider process cases, full204/164/324. Hosted D07 separate. |
| D03 — continuation lease and stale owner | Locally complete: [closeout](../../verification/tla/durable-coverage/D03-closeout.md), [evidence](../../verification/tla/durable-coverage/D03-evidence.json), [Astra approval](../../verification/tla/durable-coverage/D03-astra-implementation-review.md). Repairs stale failure charge/reset without API/schema change. | Qualified source e9200e19:96 targeted,54 models,7 source controls, full178/204/324 and12 packages. In-process relational actors; hosted/installed consumer D07 separate. |
| D04 — step outcomes and retry authority | Locally complete: [closeout](../../verification/tla/durable-coverage/D04-closeout.md), [evidence](../../verification/tla/durable-coverage/D04-evidence.json) and [Astra approval](../../verification/tla/durable-coverage/D04-astra-implementation-review.md). Absolute deadline election and physical token lifetime repaired without API/schema change. | Qualified9cc435c0:30 targeted,55models,9sourcecontrols,8provider process cases, full232/178/324 and12packages. Hosted/installed consumer D07 separate. |
| D05 — replay/checkpoint/publication | Locally complete: [closeout](../../verification/tla/durable-coverage/D05-closeout.md), [evidence](../../verification/tla/durable-coverage/D05-evidence.json) and [Astra approval](../../verification/tla/durable-coverage/D05-astra-implementation-review.md). Test-only concrete winner correspondence; no new declarations. | Qualifiedaf888e0b:33targeted,4sourcecontrols, full232/178/324 and12packages. No fresh models; D04 formal source retained exactly. Hosted/installed consumer D07 separate. |
| D06 — termination and recovery ownership | Locally complete: [closeout](../../verification/tla/durable-coverage/D06-closeout.md), [evidence](../../verification/tla/durable-coverage/D06-evidence.json) and [Astra approval](../../verification/tla/durable-coverage/D06-astra-implementation-review.md). Stop admission and atomic significant lifecycle publication conformance repairs. | Qualified81894ee1:66targeted,9sourcecontrols,60models,full264/178/324,12packages,strict40. Real provider actors in one application process; hosted/installed consumer D07 separate. |
| D07 — durable area CI/closeout | Complete for frozen source7fdfc60b: [closeout](../../verification/tla/durable-coverage/D07-closeout.md), [evidence](../../verification/tla/durable-coverage/D07-evidence.json), [final Astra review](../../verification/tla/durable-coverage/D07-astra-implementation-review.md). Containing-head CI is separately required by PR51. | Fresh276 primary +12 wait companions,323 campaign executions,40 durable +4 cancellation source controls,16 process cases, two installed-package journeys, full lanes and all52 hosted checks pass; no skipped/extra credit. |

Resource-governance and DAG areas follow separately. Reuse resource-grant rollback,
resource-pool-resize, competing grant wakes, late protected-step release and lease
confirmation models when planning that area. Reuse DAG child-join evidence when
planning orchestration. This ordering does not authorize those implementations.

## D01 entry carry-forward (resolved at D01)

The following records the historical entry gap. D01 repaired and qualified it at1acf0ed2; see its closeout and binding/migration gate. It is not a description of the current implementation.

E06 preserved ephemeral causation and added the nullable read-only envelope member
while retaining its five-argument internal constructor. The durable friend factory
still calls that constructor in
[StepContextContracts](../../src/OrcaCore.Engine.Durable/Driver/StepContextContracts.cs),
which supplies null. The current
[pending-resume record](../../src/OrcaCore.Engine.Durable/Aggregates/DurableAggregateModels.cs)
has no cause field. The
[resumption mapper](../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Utilities.cs)
uses `pending.MatchedAt` for the envelope occurrence time; audit its fact/ingress
lineage before classifying the timestamp behavior. Original inbound cause and
the resumed event's own ID are different identities; preserve their distinct roles
when deriving outbound causation.

Reproduce the actual metadata gap before repair. Review persistence facts,
checkpoint mappings, old-record fallback and public/internal compatibility before
choosing a fix. A new constructor call alone cannot recover metadata that was not
persisted. Do not claim old data, rolling upgrades or mixed-version interoperability
without separate concrete evidence. Preserve the existing kernel-driven match
fallback for events that genuinely have no original inbound envelope.

## Existing foundations to audit, not relabel

- [Wait handoff](../../verification/tla/durable-wait-handoff/README.md)
- [Event versus timeout](../../verification/tla/durable-event-timeout/README.md)
- [Continuation lease](../../verification/tla/durable-continuation-lease/README.md)
- [Step outcomes](../../verification/tla/durable-step-outcome/README.md)
- [Grant rollback](../../verification/tla/durable-resource-grant/README.md),
  [grant wakes](../../verification/tla/durable-resource-grant-wake/README.md),
  [late protected release](../../verification/tla/late-protected-step-lease-release/README.md),
  [confirmation](../../verification/tla/lease-confirmation-race/README.md) and
  [resize](../../verification/tla/resource-pool-resize/README.md)

At D00 classify model semantics, checker execution, source-manifest bookkeeping
and implementation/provider drift separately. Use the smallest bounds that reach
the actual risk, an independent property and a deterministic runtime oracle.
Safety must not rely on fairness. Progress must state external-return/storage/
scheduler assumptions and retain positive plus assumption-removal controls.
Exactly one committed outcome does not imply exactly one external side effect.

## Current handoff

D00 remains an immutable baseline. D01 is locally complete at qualified source
`1acf0ed21ef0aeff40b859afc611be32e86f3821`, tree `c123c53b`, with master
`ed1caad9` integrated. Its [closeout](../../verification/tla/durable-coverage/D01-closeout.md),
[compact evidence](../../verification/tla/durable-coverage/D01-evidence.json) and
[final Astra review](../../verification/tla/durable-coverage/D01-astra-implementation-review.md)
retain actual runtime/API behavior, legacy drain policy, exact executed source,
normal versus counterexample model limits, both provider process boundaries,
same-session review provenance and hosted/owner qualification boundaries.
The archive is1.1MB, with no checkout/build-product duplication.

D02 is locally complete at qualified source `bd32a969`, with [closeout](../../verification/tla/durable-coverage/D02-closeout.md) and commissioned Astra approval. Its test-only scope, exact executed source, full manifest and corrected qualification attempts are recorded.

D03 is locally complete at qualified source `e9200e19`, with [closeout](../../verification/tla/durable-coverage/D03-closeout.md) and final commissioned Astra reviews. Its two runtime conformance fixes, exact executed source and qualification boundaries remain explicit.

D04 is locally complete at qualified source `9cc435c0`, with [closeout](../../verification/tla/durable-coverage/D04-closeout.md) and final commissioned Astra reviews. Exact frozen runtime, formal, source-control, provider process and package evidence is retained.

D05 is locally complete at qualified source `af888e0b`, with [closeout](../../verification/tla/durable-coverage/D05-closeout.md) and final commissioned Astra approval. Its test-only winner correspondence and explicit carried formal scope are retained.

D06 is locally complete at qualified source `81894ee1`, with [closeout](../../verification/tla/durable-coverage/D06-closeout.md), [evidence](../../verification/tla/durable-coverage/D06-evidence.json) and final commissioned Astra reviews. D07 completed the final area source/installed/hosted gates at7fdfc60b, including a hosted-discovered ephemeral cancellation conformance repair. The final evidence/status successor must finish its own actual52-check CI before branch closeout; its exact identity is recorded in PR51 without relabeling H3 results.
Fetch master at each entry and before review/commit, and at least every30minutes.
Do not attribute the D01 executions to later evidence/status commits; D07 checks
and hosted CI qualify the final area source. Keep the primary Task3.1 certification
worktree untouched. Owner/outside-session merge policy remains separate from
commissioned technical reviews. Do not start resource-governance or DAG areas.

The D00–D07 sequence is complete for its defined scope. See D07-closeout.md for actual execution, bounded-model and review limits. Owner F1/F2 pre-merge acknowledgement/outside-session policy remains separate. No merge/release or next resource/DAG area is authorized here.
