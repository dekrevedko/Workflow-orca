## ADDED Requirements

### Requirement: Durable providers claim bounded groups of eligible continuations atomically
PostgreSQL, SQL Server and InMemory SHALL support the same internal grouped selection on an explicitly capable store for worker-scoped, continue-only requests. Each provider SHALL check incarnation, capability, binding, destination, kind, state, due time, expiry and live instance exclusion before ordering and limiting.

#### Scenario: Distinct streams receive priority

- **WHEN** a provider selects records for a grouped continuation claim
- **THEN** Under the same exclusion that publishes leases the provider SHALL allocate up to r distinct eligible keys first, then take extra records only for selected keys in successive fair rounds, never exceeding e extras, K records per key or the row limit.

#### Scenario: Independent record leases survive grouping

- **WHEN** the provider claims or settles grouped records
- **THEN** A selected record SHALL retain its own identity, attempt, provider-time lease and conditional disposition. Partial settlement SHALL NOT make a still-leased key available to another continuation worker within the supported compatibility boundary. Grouping SHALL NOT delete, merge, rewrite or fabricate recovery signals or confer execution authority.

#### Scenario: Eligible peers precede duplicates
- **WHEN** A has five eligible records, B and C have one each, r is two, e is two, K is three, the read allows four and A and B are first in turn order
- **THEN** the store SHALL give A and B one record each before adding two more for A
- **AND** C SHALL retain its place relative to newly enqueued or retried records

#### Scenario: An ineligible prefix cannot hide a peer
- **WHEN** incompatible, live-leased, deferred, missing-binding or temporarily locked records precede continuously eligible work
- **THEN** the provider SHALL preserve capability filtering, independent binding repair and eventual progress of the eligible peer under continued service
- **AND** it SHALL NOT spend business retry budget on unsupported work or treat missing identity as a shared grouping key

#### Scenario: Two callers and a partially settled lease
- **WHEN** grouped and ordinary continuation workers race for one key, then one member is released while another lease remains live
- **THEN** the competing worker SHALL NOT acquire that key until no such lease remains live
- **AND** expiry SHALL allow conditional reclaim with a fresh attempt and stale marks, poison or releases SHALL have no effect on the newer claim

### Requirement: Grouped continuation selection is explicitly negotiated and isolated
Only the actual store receiving an explicitly bounded worker continuation request SHALL enable grouped selection. An unavailable capability SHALL use the existing ordinary claim path with no widened request, reserving one worker per possible row during preparation only. Before dispatch it SHALL conditionally release duplicate attempts for the same key, return unused worker permits and retain exactly one permit per admitted head.

#### Scenario: Ordinary claims and failed grouped calls

- **WHEN** the provider handles a continuation claim
- **THEN** A failed or ambiguous grouped operation SHALL NOT be reissued as an ordinary claim in the same turn. Existing ordinary requests and selectors, outbox partitions, public provider methods, persisted identities, clocks and lease formats SHALL remain compatible.

#### Scenario: Stream identity determines eligibility

- **WHEN** a worker evaluates continuation candidates
- **THEN** Use the persisted workflow stream instance as the exclusion key. Group only rows with matching non-null worker targets. Mismatched targets SHALL fail closed before ranking. Eligible untagged legacy rows SHALL receive fair singleton service with trusted stream validation and the same live-stream exclusion, never supplemental selection. Missing version proofs SHALL require repair or verified migration.

#### Scenario: Reader and writer compatibility

- **WHEN** workers of different revisions could access one store
- **THEN** Mixed and rollback deployments SHALL satisfy PR-080 and prove compatible readers, writers and claim exclusion for all outstanding and newly written rows. Where a prior worker cannot exclude untagged same-stream claims, operators SHALL drain and fence it or verify a migration and compatible writes before overlap.

#### Scenario: An older store or decorator handles a request
- **WHEN** the installed store does not explicitly support the grouped bounds
- **THEN** the pump SHALL request no more rows than it reserved workers and retain per-attempt settlement and bounded refill
- **AND** the pump SHALL NOT bypass the store, widen the public request speculatively or disable periodic discovery

#### Scenario: Two fallback records name the same blocked workflow
- **WHEN** a decorator returns two records for A with two workers available and A blocks
- **THEN** the pump SHALL retain only one attempt for A, return the other permit before dispatch and offer the free slot to B or due recovery while A remains blocked

#### Scenario: Legacy and corrupt targets share a stream with current work
- **WHEN** a tagged A, an untagged A and an A row targeting B compete in either claim order
- **THEN** upgraded workers SHALL exclude A while any A lease remains live, reject the target mismatch without executing B and never group the untagged row
- **AND** a rollout with an older worker unable to honor that exclusion SHALL fail compatibility qualification

#### Scenario: Another outbox consumer is active
- **WHEN** a workflow event, lifecycle, DAG or unscoped claim runs alongside a grouped worker
- **THEN** its existing selector and delivery semantics SHALL remain unchanged and no non-continuation row SHALL enter the grouped path
