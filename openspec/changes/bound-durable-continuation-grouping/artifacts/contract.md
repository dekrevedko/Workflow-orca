# Proposed canonical amendments

Candidate text against ca774fa7. Adoption requires separate approval and synchronized edits to both normative trees. The five blocks in the [runtime](../specs/durable-runtime/spec.md), [persistence](../specs/durable-persistence-and-outbox/spec.md) and [hosting](../specs/developer-facing-surface/spec.md) deltas are additive. Preserve every existing block and heading. The following insertions supplement DU-081, DU-085, DR-033–037, DR-051, DR-080, DR-082–084 and PR-080. They supersede only the one-row-per-reserved-worker restriction for explicitly negotiated grouped claims in [scheduling decision 3](../../unify-durable-continuation-scheduling/design.md).

## Append to [06](../../../../docs/specs/06-requirements-durable-execution.md)

### DU-087 Continuation grouping preserves delivery evidence

Every runnable commit SHALL retain its own durable continuation obligation under DR-034. One bounded local visit MAY cover multiple eligible attempts for one trusted workflow instance. Each attempt SHALL retain its identity, lease, retry timing, original worker settlement context and conditional disposition. A grouped claim SHALL NOT authorize execution, alter the committed position, extend a segment, multiply the drive failure count, consume a successor or suppress control, takeover or protected cleanup. Preserve all existing owner, capability, stop, replay and protected-effect checks. Reconcile terminal state under the existing authority before acknowledging a conclusive no-op.

## Amend [16](../../../../docs/specs/16-requirements-durable-driver.md)

Insert after the required budget list in DR-051.

The typed Durable host SHALL validate and freeze W, K, E and B from the hosting matrix at registration. The existing hosted-service options SHALL reflect that profile and retain startup validation. The host SHALL use one effective set of values for reservations, provider requests and scheduling. Do not expose the internal hosted-service options type or a second public configuration path. The ordinary per-read limit does not change any timer, recovery, promotion, inbox or external batch setting. Keep per-instance structured execution and DAG concurrency independent.

Append the following requirements.

### DR-085 Separate continuation capacity limits

One continuation pump SHALL share W worker slots across ordinary, one-shot and expired-owner work and E extra record slots across grouped reads. Count reservations and assignments together for each pool. Workers authorize at most one visit each. Additional record slots confer no execution capacity. For an ordinary turn with effective read allowance L equal to the lesser of B and the existing caller limit, reserve r workers up to L and available capacity, then reserve e extras without waiting up to the lesser of L − 1 and r × (K − 1). If r is zero make no claim. Request no more than min(L, r + e, r × K) rows, using overflow-safe arithmetic. Before any handoff verify all returned identities, attempts, kind and shape against PR-084. Reject an invalid response as a unit, attempt conditional cleanup for every known outstanding delivery and report failure through normal backoff.

After individual preparation hold one worker per grouped visit and one extra permit for each record beyond its first. Reject duplicate record IDs even across different attempts. If an ordinary turn fills its effective key allowance r with workers left, offer refill immediately at the next scheduling opportunity even when B is smaller than the caller batch. Return unused capacity promptly. Return assigned permits exactly once through settlement or cleanup, including exceptions and shutdown. Local work SHALL remain bounded by W + E. Unknown database outcomes and abandoned leases SHALL remain subject to provider recovery. Do not delay ordinary refill to accumulate a batch or acquire extras. Preserve DR-084 source rotation, periodic discovery, control and drain.

### DR-086 Independent preparation and settlement

Apply existing validation to every attempt. Poison an unreadable or mismatched payload, release a future or unadmitted attempt conditionally and preserve the valid remainder. Never drive two groups for one active key in the same admission loop. Under fresh execution authority drive the committed position once for the admitted group. Apply DR-034 and DR-036 to each covered attempt using that one result. Respect successor evidence, retry pacing, poison attribution, terminal cleanup and winning control. On partial failure retain completed dispositions and attempt cleanup of every unresolved sibling. A stale attempt SHALL NOT change its replacement. Stop admission on shutdown and retain a single bounded drain and durable recovery route. No fallback claim may follow an uncertain grouped claim in the same turn.

## Append to [10](../../../../docs/specs/10-provider-model-and-extensibility.md)

### PR-084 Bounded continuation claims

PostgreSQL, SQL Server and InMemory SHALL accept internal grouped limits only on explicitly supported, worker-scoped, continue-only claims. Use the resolved store. Preserve public port signatures, other selectors, old requests, durable formats and existing service tiers. Under one atomic provider boundary, verify incarnation and required capabilities, bindings, partition, role, destination, due time, state, lease expiry and live continuation exclusion before ranking and limiting. Use provider time. Preserve independent repair. Use the persisted workflow stream instance as the live-claim exclusion key. Require a matching, present worker instance target for each grouped member. Reject any mismatch before ranking and retain diagnostic evidence. A legally untagged row SHALL receive fair singleton service only with authoritative compatibility proof and trusted stream coordinates carried to payload validation. Exclude all other rows for its stream in that read. Never add it as a duplicate. Preserve independent binding repair and require verified migration for otherwise unprovable work.

Give up to r distinct available keys their first eligible records before extras. Order by oldest eligible worker turn with a stable record tie break. Add up to e extra rows in successive rounds for those selected keys only, up to K per key and the requested row bound overall. Keep skipped peers eligible, rotate claimed rows behind prior waiting peers and ensure eventual eligible progress around locked prefixes. Publish leases and incremented attempts together or none. Preserve each conditional disposition under the original fence. Competing continuation workers SHALL NOT acquire a key with a live continuation lease, including after partial settlement. Before overlap or rollback, verify PR-080 compatibility and common exclusion across readers, writers and wrappers for existing and future records. Where old workers rely on nullable targets, restrict overlap to verified matching tagged records. Otherwise drain and fence incompatible participants or migrate with verified preservation of obligations. No lock spans user execution.

Without explicit support, reserve no extras and never request more rows than reserved workers. Reserve one worker per possible row for reading and preparation. Before dispatch keep only one valid head per key, conditionally release all duplicates and return all surplus reservations. Transfer one worker to each surviving head through cleanup. No wrapper bypass, speculative widening or implicit retry. Preserve ordinary requests and normal lease expiry for unresolved claims.

### PR-085 Typed continuation settings

The existing Durable engine registration SHALL validate, copy and compare all four declared continuation limits from document 17 before mutating the service collection. Repeated equivalent registration SHALL be idempotent. Reject conflicting duplicates, including differences masked by a smaller active limit. Host-local scheduling choices SHALL NOT affect worker compatibility, workflow fingerprints, persisted contract versions or other hosts.

## Insert in [17](../../../../docs/specs/17-selected-mode-capability-matrix.md) §17.4

Add the following members inside the existing `OrcaCore.Hosting.DurableEngineHostOptions` declaration in `OrcaCore.Durable.Hosting`. Preserve existing members and the separately established workflow-event failure option. The authoring-only [declaration companion](../../../../docs/specs/17-public-authoring-contract.cs) has no hosting entry to amend.

```csharp
public int ContinuationWorkerConcurrency { get; init; } = 8;
public int ContinuationMaxRecordsPerInstance { get; init; } = 3;
public int ContinuationExtraRecordLimit { get; init; } = 4;
public int ContinuationMaxRecordsPerClaim { get; init; } = 8;
```

Amend the existing hosting rules in the same adoption.

- After the sentence beginning “V1 has no independent host-wide workflow-instance/advancement ceiling” add “ContinuationWorkerConcurrency bounds only this pump's ordinary and expired-owner workers. It imposes no general limit on inline advancement or business step concurrency.”
- In the sentence beginning “Null/default collections, zero values, duplicate entries” replace “zero values” with “zero values other than an explicitly disabled supplemental allowance (ContinuationExtraRecordLimit = 0)”.
- In the sentence beginning “`StepExecutionThrottle`, `TransientPoolDefinition`, and every host ceiling” replace “every host ceiling” with “every host ceiling except the optional supplemental allowance ContinuationExtraRecordLimit, which permits zero”.

Append to the hosting option rules.

W (workers), K (records per instance per visit) and B (records per ordinary read) SHALL be positive. E (additional records shared by a pump) SHALL be nonnegative and W + E SHALL fit in Int32. Invalid values SHALL throw `ArgumentOutOfRangeException` with the property name, naming `ContinuationExtraRecordLimit` for sum overflow. Use bounded arithmetic and allocate incrementally with actual work. K = 1 or E = 0 disables supplemental records. B = 1 restricts every read to one record. Smaller values SHALL cap work without invalidating otherwise valid combinations. The settings apply to one registration until restart. Provide XML remarks, documented ranges, interactions, examples, tuning and rollback guidance. Preserve the existing typed options pattern and no public binder, hosted-service switch, new package or public provider extension.

## Append to [12](../../../../docs/specs/12-acceptance-criteria.md)

- **AC-682** Verify public option declarations, default and custom effective limits, immediate rejection with no partial registration, immutable copy, repeated registration, arithmetic extremes, documented examples and package compatibility.
- **AC-683** Verify both budgets under competing hosted and one-shot calls, source rotation, seven blocked workers, a blocked two-row fallback with a free peer, a hot key, sparse peers, no extras, one worker, one record per read, failed handoff, malformed and oversize returns, controls and drain.
- **AC-684** Certify eligible head selection, fair extra rounds, clock and binding filters, older requests, matching, missing and conflicting targets, mixed-version cutover, wrapper fallback, partial settlement, conditional reclaim, concurrent callers, mixed-host contention and other outbox lanes in each provider at its supported tier.
- **AC-685** Verify the shared outcome under segment yield, poison, retry, timeout, cancellation, terminal cleanup, stale completion, lost replies and host loss. Require a durable successor or recoverable attempt, preserved protected obligations and at most one winning result. Include relational restart and equivalent same-store InMemory contention.
- **AC-686** Compare identical workloads with and without grouping. Confirm actual path selection, bounds, correctness and fairness before interpreting per-provider SQL, CPU, allocation, lease and entry-delay measurements. Keep local comparisons separate from release qualification.

## Insert in the [source map](../../../../docs/normative-source-map.md)

| Proposed requirement | Capability | Numbered sources | Acceptance |
|---|---|---|---|
| Durable hosts configure bounded continuation grouping through typed options | developer-facing-surface | PR-085, 17 §17.4, DR-051 | AC-682 |
| Durable continuation visits bound workers and additional records separately | durable-runtime | DU-087, DR-084–085 | AC-683, AC-686 |
| One continuation visit preserves each attempt and its durable outcome | durable-runtime | DU-087, DR-086 | AC-683, AC-685 |
| Durable providers claim bounded groups of eligible continuations atomically | durable-persistence-and-outbox | DU-081, DU-087, PR-084 | AC-684–686 |
| Grouped continuation selection is explicitly negotiated and isolated | durable-persistence-and-outbox | PR-084, DR-085–086 | AC-684–685 |

Retain predecessor inventories and capture the transition of exactly these five pending rows. Synchronization requires its own review. API fixtures and executable tests change only during subsequent implementation.
