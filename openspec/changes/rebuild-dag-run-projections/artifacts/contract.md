# Proposed numbered amendments for DAG projection recovery

Candidate text on e3cbc598 for the [two additions](../specs/durable-persistence-and-outbox/spec.md). The [source map](../../../../docs/normative-source-map.md) associates this capability with documents 06 and 10. These insertions await adoption. No new public port, package, record version or authoring signature is proposed.

## Existing obligations to preserve

[DU-012 and DU-013a](../../../../docs/specs/06-requirements-durable-execution.md) distinguish engine facts from ordinary state payloads. A Durable position event alone cannot replace a missing workflow envelope. [CP and DAG run progression](../../../../docs/specs/08-requirements-composition.md), the [runtime](../../../specs/durable-runtime/spec.md) and the [persistence contract](../../../specs/durable-persistence-and-outbox/spec.md) already define typed DAG streams, operation receipts, fenced appends, child isolation, cancellation and observer handling. [PR-005, PR-020, PR-022 and PR-024](../../../../docs/specs/10-provider-model-and-extensibility.md) retain provider boundaries, atomicity, retention and certification.

## Add a DAG-specific clause in document 06 after the DU-080 series

### DU-086 DAG execution history and materialization

For a retained DAG run, the complete committed typed stream through a trusted head SHALL determine the canonical execution snapshot and derived node fields. The provider SHALL retain creation and every subsequent version together for the supported replay lifetime. Preserve compact records, one current checkpoint and the existing atomic append. Ordinary reads SHALL continue to validate the current checkpoint. A verifier SHALL validate the pinned store and run identity, contiguous sequence, typed record coordinates, operation groups, receipt bindings, final closure and canonical digest using the append reducer. A missing or untrusted anchor, incomplete history or incompatible version SHALL preclude repair. Replay SHALL NOT execute business code or recreate independent operational facts. This does not alter workflow envelope recovery, application history APIs or permitted whole-run retention.

## Insert after PR-082 in document 10

### PR-083 Isolated repair of a retained DAG projection

The provider SHALL support explicit read-only verification followed by a separately invoked offline rebuild of checkpoint payload and derived node rows only. Verification SHALL distinguish a matching projection, a reconstructible mismatch, unverifiable history and conflicting operational evidence. Apply SHALL require independently trusted head evidence, intact operational state, a protected backup, writer exclusion and no live turn. Under exclusion, revalidate the exact target and pinned evidence and atomically replace the permitted materialization or change nothing. Respect existing time bounds, uniqueness and isolation. A retry at an already verified identical target SHALL be a no-op. A changed plan or lost evidence SHALL require fresh verification.

Preserve stream identity, version, expected digest, clocks, start bindings, operations, ownership, queue, delivery, observer, child and resource evidence. Never manufacture evidence, append a run record or replay dispatches during repair. Only the normal fenced paths MAY resume applicable duties afterward. Repairs are an internal provider maintenance responsibility. Relational maintenance SHALL be usable outside test runners. InMemory qualifies within its live store lifetime only, through an in-process provider-owned development harness. Require an independently retained immutable image captured before damage for the same isolated store. Without it refuse repair. Replace the snapshot node collection and checkpoint atomically under the store gate while preserving other snapshot fields, the retained records and operational data.

## Append a new recovery subsection under “17.2.6 Typed DAG planning” in [document 17](../../../../docs/specs/17-selected-mode-capability-matrix.md)

DU-086 and PR-083 apply only to the existing typed DAG execution projection. The current public contracts, provider tiers, child workflow protocol, terminal observation rules, lease purposes and owner limits remain unchanged. Fenced advancement remains mandatory after reconstruction.

## Append to [document 12](../../../../docs/specs/12-acceptance-criteria.md)

- **AC-679** Compare a fold of complete v1 run histories against canonical checkpoint bytes and all node fields. Include multiple records per operation, missing middle and suffix, operation mismatch, unsupported records, nullable outputs, cancellation and integrity faults. Reject unverifiable inputs without business calls or writes.
- **AC-680** Damage the materialization while retaining trusted independent anchors. Compare verification and explicit isolated apply. Race an old plan with a newer head and a live turn. Interrupt replacement and lose an acknowledgement. Require whole old or verified new state, idempotent retry, unchanged operational evidence and no new work.
- **AC-681** Resume waiting, joining, cancelling and terminal runs after reconstruction. Preserve exact prior operation receipts, reject stale writes and compare all child identities and effect counts. Certify SQL restarts on each relational provider and process-local equivalence for InMemory.

## Adoption crosswalk

| OpenSpec addition | Numbered contract | Evidence |
|---|---|---|
| Committed DAG records determine the run projection | DU-086, matrix | AC-679, AC-681 |
| Offline DAG repair preserves execution authority and delivery obligations | PR-083, matrix | AC-680, AC-681 |

Adoption updates both normative trees and the source-map trace. Reserve DU-086 and AC-679–681 independently of the scheduling proposal. Recompute the remaining inventory without changing other dispositions. See the [verification matrix](verification.md).
