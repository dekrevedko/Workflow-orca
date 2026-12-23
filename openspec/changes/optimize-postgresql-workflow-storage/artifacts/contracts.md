# Proposed PostgreSQL contract amendment

Pending against `e827b4d9`. This document proposes text for adoption after review. Numbering must be checked again at synchronization.

## Verification capability

Append the [complete added block](../specs/quality-and-verification/spec.md) titled **PostgreSQL workflow optimizations qualify native plans against real decisions** to [quality and verification](../../../specs/quality-and-verification/spec.md). Its three scenarios and the acceptance criterion below move together. Preserve the purpose and all existing headings. This is an additive requirement with no duplicate owner.

## Document 12

Append this text under a PostgreSQL optimization evidence heading in [acceptance criteria](../../../../docs/specs/12-acceptance-criteria.md).

- **AC-697** Compare the active PostgreSQL provider with each optimization under matched durable settings and frozen limits. Reopen after same-key races, conflicting bindings, aborted writes, lost replies, stale-control attempts and interrupted claims. Compare actual plan work, CPU, WAL, trips, handle and output latency and final settlement for cold and reused plans, skewed and dispersed eligible and excluded work, different payload sizes and client placements. Prove equivalent authorized effects, ordering, recovery and progress under competing sessions. Retain all failed runs and withhold optimizations that fail the approved gain, correctness or regression criteria.

## Document 11 exclusion

Keep [NF-030](../../../../docs/specs/11-non-functional-requirements.md#nf-030-performance-philosophy) and [Ownership timing and qualification](../../../../docs/specs/11-non-functional-requirements.md#ownership-timing-and-qualification) unchanged. Retain the 5 s lock and 10 s transaction bounds where applicable, tighter existing limits and comparative recovery, cancellation and fairness evidence. This proposal supplies provider-specific acceptance tests within those limits. No new performance promise or timing option is needed.

## Proposed source map entry

Append this association to the [normative source map](../../../../docs/normative-source-map.md). At synchronization resolve the Document 10 link from docs/ as specs/10-provider-model-and-extensibility.md and the task link as ../openspec/changes/optimize-postgresql-workflow-storage/tasks.md. Retain the Document 11 and 12 crosswalk.

| Capability | Acceptance | Existing authority | Verification owner | Evidence |
|---|---|---|---|---|
| `quality-and-verification` | AC-697 | [PR-088 and PR-089](../../../../docs/specs/10-provider-model-and-extensibility.md#pr-088-independent-workflow-storage) and AC-693 through AC-696 as applicable | PostgreSQL workflow optimizations qualify native plans against real decisions | [Tasks](../tasks.md) 2.1 through 4.3, real PostgreSQL |

## Requirements left intact

[Existing persistence](../../../specs/durable-persistence-and-outbox/spec.md) already binds storage independence, eligibility, exact identity, authority, control, deadlines, evidence, recovery and separate commits. No changes to Document 10, runtime, engine APIs, SQL Server's experimental status, schema, settings or SQLite scope. No cross-provider physical format or new implementation dependency. The [broader performance campaign](../../qualify-runtime-performance-and-contention/proposal.md) remains separate. Local prototype data does not qualify a release.

[Pending provenance](../../optimize-postgresql-workflow-storage/artifacts/pending-openspec-provenance-2026-12-22.md) groups both additions for accounting only. At adoption, record approval, exact canonical and numbered edits, traceability, the historical predecessor and the updated checkpoint, then run strict validation and the independent synchronization guard. Record the post-gate transition per repository rules. No product edit is authorized by this proposal.
