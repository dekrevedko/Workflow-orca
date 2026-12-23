# Proposed canonical amendments

Review only. The [persistence delta](../specs/durable-persistence-and-outbox/spec.md) and [verification delta](../specs/quality-and-verification/spec.md) must move together with the numbered text. The identifiers below are proposed against `045b4caa` and must be checked again at synchronization. None reserves an ID on master.

## Document 10

In [provider requirements](../../../../docs/specs/10-provider-model-and-extensibility.md) keep the existing protocol, role and first-create rules. Preserve PR-017 and PR-082 through PR-087. In PR-024a replace the sentence about whole-document scaling with the following sentence.

> SQL Server correctness alone does not qualify its storage operating envelope, governance history scaling or support promotion.

Append the following requirements.

### PR-088 Independent workflow storage

PostgreSQL and experimental SQL Server SHALL permit an independent ordinary workflow start or append to commit while a writer with disjoint business keys is held. They SHALL avoid a shared workflow write lock, missing-key range serialization across unrelated starts and transfer or reconstruction of unrelated histories. Protect all applicable shared keys and predicates, then affected authorities, workflow records, governance and claim receipts in the existing order. Restart on dependency drift. Preserve catalog identity, aggregate-kind exclusion, original binding bytes, version, incarnation, owner and control checks, database time, atomic business effects and all required recovery evidence. Keep legitimate contention on the same key. Use shared store identity pins and common ordered per-key reservations for catalog and wait installation. All providers SHALL provide a consistent committed detached view for all pool inquiries, keep pure observations free of persistent state changes and preserve their documented ownership boundaries.

### PR-089 Indexed work and recovery

Server providers SHALL select from indexed metadata before loading the required payloads. Retain PR-080 through PR-087 including fair heads before extras, stream-wide continuation exclusion, independent lanes, exact authorized attempts and generations, durable wakes and retained failures. All selectors capable of returning continuations SHALL coordinate live exclusion before skipping locks and revalidate head and time after waits. A selective claim SHALL NOT require unrelated workflow histories or place ordinary appenders behind a shared selector lock. Keep atomic cross-record decisions, maintenance exclusions and prescribed separate commits. Detached reads SHALL represent the applicable committed view.

### PR-090 Offline format replacement

An incompatible SQL Server workflow format SHALL be installed into a fresh isolated schema with the complete verified first-create journal and no mixed writers or automatic upgrade. Before activating converted data, prove writer exclusion, a restorable backup, exact source compatibility, complete import, independent reconciliation and fresh authority. Preserve original coordinates, bindings, ordered facts, sequence boundaries, obligations, evidence and capacity. Reject uncertain activation and stale participants. Before new acceptance or effects, use only a verified isolated predecessor under restore rules. Afterward, use forward recovery or a reconciled restore covering all subsequent effects. Require an atomically published activation proof on every path. Reject raw shape or identity drift, loss of sequence high-water marks, or divergence from trusted independent DAG heads, replay and duties. Rebuild fresh authority under a monotonic time floor and fence inherited capabilities even without embedded store identity. Preserve PR-082 restore and PR-084 settlement obligations. A new empty store does not demonstrate conversion.

## Document 12 and traceability

Append the following acceptance criteria to [acceptance criteria](../../../../docs/specs/12-acceptance-criteria.md). Add these rows to the [normative source map](../../../../docs/normative-source-map.md). Keep the existing criteria for governance-document cost and explicit full-history reads.

| Acceptance | Required evidence | Requirement and matching delta |
| --- | --- | --- |
| AC-693 | Hold instance A after an existing or missing-key acquisition, then commit disjoint B before release using independent server connections. Repeat with same keys, canonical collisions, start conflicts, absent and installed disjoint wait bindings, takeover, cancellation, deadline and a DAG/workflow race. Repeat pool queries with unchanged revision, mutation isolation and one consistent committed view across concurrent promotion. | PR-088 · Server workflow writes isolate unrelated instances |
| AC-694 | Pin a queue head, place incompatible work ahead of eligible streams, race mixed and grouped claimers, settle a subset, expire and redeliver the remainder. Verify ordering, fairness, stream exclusion, precise attempts and generations, wakes, retention and independent service of other lanes. | PR-089 · Indexed work selection preserves delivery boundaries |
| AC-695 | Restore a populated predecessor after interrupted copy, reject corrupt or unsupported data, compare all retained proofs and replay, detect coherently lost suffixes, missing receipts and bad projections, verify typed repair, reject direct stale timer, DAG and outbox handles before and after reclaim and clock rollback, fence late writers, and prove recovery on both sides of the first new effect. | PR-090 · SQL Server format replacement preserves obligations offline |
| AC-696 | Publish reproducible paired runs per supported deployment with warmup, sample counts, fixed budgets, raw failures, wait graphs, work volume and integrity checks. Vary history, skew and backlog independently. Label synthetic and local evidence separately from provider and release certification. | PR-088–090 · Storage qualification distinguishes independence from exclusion |

Update the description of the SQL Server layout under **First-release provider ownership and schemas are exact** as in the full modified block. Retain all other scenarios and tier restrictions. Keep the three shipped providers, the current host configuration and the separate SQLite proposal. Preserve existing public signatures, packages and dependencies. Incorporate operator cutover guidance in release and package documentation when the target actually activates. Do not silently present planned storage as current behavior.
