# Proposed canonical amendments

For review only. The numbered contracts and canonical OpenSpec tree have not been edited. PR-093 and AC-712 are provisional. Verify them again on the combined branch before adoption. The local lifecycle proposal reserves AC-711. Preserve the two pending persistence proposals and Stage 2 allocations.

## Provider contract

Add the following under [provider requirements](../../../../docs/specs/10-provider-model-and-extensibility.md), extending PR-012 and PR-019 while preserving PR-087 and the existing execution authority rules.

### PR-093 Outbox settlement destinations

For every record kind, `IWorkflowOutboxStore.MarkAsync` SHALL accept only Dispatched, Retryable or Poisoned as requested outcomes. A live authorized claim presented with any other value SHALL return false and remain usable without mutation. Requested outcome validity SHALL NOT replace a positive current attempt, existing applicable authority checks, post-lock expiry checks or required publication entry proof. Otherwise eligible direct generation-zero calls SHALL remain valid without an ambient worker grant. Check the incarnation of any supplied grant. Redrive SHALL require the current attempt and a matching incarnation, destination and writer grant. An earlier generation's attempt SHALL NOT settle the current generation. Preserve cancellation and stale-authority precedence, permanent retirement on observed expiry, retry limits, poison detail, separate conditional release and materialization handling.

A provider SHALL preserve records containing undefined historical states, support read-only identification and withhold automatic dispatch, settlement or repair based on those values. Preserve associated evidence for explicit reconciliation. A defined state that is invalid as a request remains a legitimate stored state.

When an undefined instance outbox state is the deciding blocker, inspection SHALL report PendingOutboxDispatch and provider archive and purge SHALL atomically recheck and return Rejected with that blocker without reclassifying or deleting evidence. Preserve earlier blockers. Decoding errors SHALL prevent destructive changes.

An unknown addressed DAG notice SHALL protect its entire run, subscription and recipient coordinate from deletion on unsubscribe and expiry pruning. Allow logical expiry without renewal, live capacity use or removal credit. This is a protected-evidence exception to physical pruning only. Bounded maintenance SHALL continue for unrelated eligible coordinates and resume for the affected coordinate once reconciled.

## Acceptance

Add the following under [acceptance criteria](../../../../docs/specs/12-acceptance-criteria.md), alongside the other cross-provider cases.

- **AC-712** Certify PR-093 for all three providers with independent expectations over ordinary, continuation, DAG, typed and untyped event claims. Exercise every declared target and undefined values, legal follow-up and duplicate settlement, failure-limit poison, entry, release, materialization, cancellation, stale and superseded workers and lost responses. Test direct generation-zero settlement without a grant, supplied incarnation mismatch, redrive with correct, absent and mismatched grants, and obsolete generations. For both databases prove a lock wait across real database expiry and inject rollback only after retirement commits. Prove no additional effects or lost wake. Verify retained invalid data, read-only identification and unaffected work after reopen within each provider's durability boundary. Exercise archive, purge after inspection, unsubscribe, interrupted cleanup, bounded pruning and resumed eligibility with retained unknowns and healthy peers. Detect an injected missing target check on each write path. [PR-012, PR-019, PR-087, PR-093, DU-031, DU-032, DU-033, DU-051, DU-083]

## Source map and synchronization

| Proposed owner | OpenSpec delta | Acceptance evidence |
|---|---|---|
| PR-093 | [Outcomes and historical rows](../specs/durable-persistence-and-outbox/spec.md) | Port contract, settlement and cleanup guards, operator inventory |
| AC-712 | [Cross-provider qualification](../specs/quality-and-verification/spec.md) | Record matrix, interruption schedules and fault controls |

Add both mappings to the [normative source map](../../../../docs/normative-source-map.md) at adoption. Preserve the established dispatcher outcomes, at-least-once identity, retry policy and redrive safety requirements. Recalculate the pending and synchronized provenance from the actual integration base, including all three additions. Require zero pending operations for this change before production edits. Keep the [baseline probe](investigation.md) distinct from an independent regression oracle.
