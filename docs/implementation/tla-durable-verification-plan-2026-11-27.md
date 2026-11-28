# Durable protocol verification: next-area entry plan

Status (2026-11-28): D00 complete; D01 implementation qualification in progress; G1/G2 and canonical sync approved.
The owner authorized automatic sequential D01–D07 completion on this branch.
D02–D07 have not started. Branch: `codex/durable-tla-coverage-plan`,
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
are approved in the [independent D00 review](../../verification/tla/durable-coverage/D00-astra-review.md).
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
| D01 — resumed event metadata | In progress: reviewed contract synced; metadata/binding/retry code and46new cases implemented; final controls/models/package/provider evidence under qualification. | [Implementation proposal/design](../../openspec/changes/repair-durable-resume-metadata/design.md), [frozen amendment](../../openspec/changes/repair-durable-resume-metadata/artifacts/amendment.json), [test design](../../verification/tla/durable-coverage/D01-resumed-metadata-test-design.md). |
| D02 — event/timeout occurrence authority | Can an old timer or redelivery consume a successor, or can an acknowledged/committed resume be lost on recovery? Reuse durable-event-timeout and durable-wait-handoff. | Current correspondence, fresh complete normal/control searches, two-owner crash/restart schedules, exact occurrence IDs and committed dispositions. |
| D03 — continuation lease and stale owner | Which position/lease/receipt authorizes a replacement and fences a resumed stale worker? Reuse durable-continuation-lease. | Independent stores sharing one provider, takeover before/after dispatch, lost acknowledgement, stale completion and terminal replay. |
| D04 — step outcomes and retry authority | Does a late physical result or stale timeout overwrite a winning stored outcome? Reuse durable-step-outcome and the reviewed E01/E02 distinction between physical execution and logical authority. | Stable logical operation/attempt identity, exactly one committed winning outcome, permitted repeated physical invocation, recovery and provider restart evidence. |
| D05 — replay/checkpoint/publication | Are pending obligations, state projections and publications coherent when another host commits between reads or after captured tails? | Audit existing current tests first; model only a missing interleaving, retain persisted lineage/position and exact outbound identity. |
| D06 — termination and recovery ownership | Which accepted work/obligation survives cancellation, eviction, recovery and host shutdown? | Distinguish logical terminal, resource ownership and physical return; current provider-backed schedules and justified progress assumptions. |
| D07 — durable area CI/closeout | Are selected model/provider lanes reproducible and their limits visible? | Exact discovery, no skipped/zero-case credit, source/package/provider identities, local/hosted status and independent area verdict. |

Resource-governance and DAG areas follow separately. Reuse resource-grant rollback,
resource-pool-resize, competing grant wakes, late protected-step release and lease
confirmation models when planning that area. Reuse DAG child-join evidence when
planning orchestration. This ordering does not authorize those implementations.

## D01 carry-forward requiring explicit resolution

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

D00's unchanged product/model source cut is `8e49d57b`, tree `cbdf5fde`, with
master `131cfbd0` integrated. Fresh local results: 158 durable-engine, 408 core,
162 InMemory provider-certification and four inventory/accounting guard cases
pass; eight actual Compile/discovery inventories match their maintained active
sets. All 40 existing execution-model profiles meet their expected criteria.
Strict OpenSpec passes all 37 items. Container projects/explicit restart lanes
were discovered but not executed; Docker readiness is not provider proof.

The D01 design separates original cause from the consumed event's own ID and fact
causation, both active/buffered metadata writers, matched-tail versus materialized
pending checkpoints, dynamic payload binding after cold process restart, and
exact consumption before positive retry backoff. The missing reverse dynamic
descriptor catalog is an explicit implementation-design decision, not an assumed
existing capability. D00 adds no product, C# test, model, bound or CI change.

D00 is complete under its [Astra inventory/TEST-design verdict](../../verification/tla/durable-coverage/D00-astra-review.md).
Its reviewed records retain the frozen baseline identity. D01 now uses
`repair-durable-resume-metadata`: genuine old runtime/fact/provider-JSON bytes
were captured at the unchanged80bb8234 product source, and G1/G2 plus exact synchronization were approved before product source.
The implementation preserves original metadata and strict nominal proof, with
46current runtime cases and four genuine old-byte driver imports. PostgreSQL
and SQL Server each passed active-dynamic/buffered-structural three-process
probes on a provisional source cut. Freeze and rerun maintained provider,
source-removal,40model, full suite/package/guard evidence; obtain final Astra
implementation/evidence review, then continue automatically through D02–D07. Check hosted/local and
owner/external review status separately; no merge is inferred from this task.
Refresh master and this inventory when resuming, retain the primary
certification worktree untouched, and preserve every prior immutable verdict.
