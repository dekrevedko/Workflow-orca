# Durable protocol verification: next-area entry plan

Status: planned; implementation has not started. Planning anchor: the reviewed
ephemeral branch `codex/ephemeral-tla-coverage-plan`, with integrated master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`. Re-fetch at entry; this SHA is historical.
The [ephemeral coverage ledger](tla-verification-coverage-plan-2026-11-27.md) and
[area record](../../verification/tla/ephemeral-coverage/area-coverage-2026-11-27.md)
retain that area's actual qualification and limits.

This file is the handoff for a later authorized durable task. Complete D00 and
obtain Astra 6.2 design approval before implementing D01. Do not infer durable,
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

## Ordered execution and messaging cases

| Case | First question and existing foundation | Closure evidence to design at entry |
|---|---|---|
| D00 — current inventory | Which claims are actually compiled, provider-backed and current? Audit durable driver/aggregate/protocol/hosting code and provider projects against existing models and CI. | File-based covered/partial/missing decisions, source cuts and excluded claims; approved D01 design. |
| D01 — resumed event metadata | Does an accepted event's original metadata survive pending resume, checkpoint/reload, retry, yield and actual step admission? Reuse event/timeout and wait-handoff models before adding a metadata state space. | Deterministic null/present cause, original occurrence vs match/fact time, descriptor/version, correlation, payload detachment and one-use schedules; restart/provider evidence where storage changes. |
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
