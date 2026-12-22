## ADDED Requirements

### Requirement: Committed DAG records determine the run projection
For a retained DAG run the provider SHALL be able to reconstruct execution state from the complete ordered typed run records through an independently retained, trusted head. It SHALL use the same versioned record validation and state reducer as append. Each append SHALL preserve the existing atomic checkpoint, index, operation receipt and outbox boundary. Ordinary progression SHALL retain the verified current checkpoint path.

#### Scenario: Replay is side effect free

- **WHEN** the provider replays a retained run
- **THEN** Replay SHALL reject incomplete, inconsistent or unsupported evidence and SHALL NOT invoke application code or emit effects.

#### Scenario: A retained run has a complete prefix through its head
- **WHEN** the verifier folds from the creation record through the pinned committed version
- **THEN** it SHALL reproduce the canonical snapshot bytes and all derived node fields including child identities, ordering, typed value presence and cancellation status
- **AND** it SHALL compare the result against the trusted digest and immutable run identity independently of the projection under inspection

#### Scenario: A projection is damaged or absent
- **WHEN** the original head and history are intact but checkpoint bytes or derived node rows differ
- **THEN** verification SHALL report a projection mismatch without changing live state
- **AND** a valid snapshot alone SHALL NOT certify incomplete history as replayable

#### Scenario: The history or head cannot be trusted
- **WHEN** creation, an intermediate record, the final suffix, an operation binding or trusted head evidence is missing, inconsistent or unsupported
- **THEN** the verifier SHALL report the run as unverifiable and SHALL refuse repair without shortening the stream, selecting a new head or inferring facts from node rows

#### Scenario: A child outcome is already committed
- **WHEN** replay encounters mapped inputs, committed child results, cancellation or a terminal record
- **THEN** it SHALL apply recorded facts without evaluating a mapper, entering a step, restarting a child or issuing any notification or acknowledgement

### Requirement: Offline DAG repair preserves execution authority and delivery obligations
An explicitly invoked provider maintenance operation SHALL rebuild only a verified checkpoint payload and derived node projections (SQL node rows or the InMemory snapshot node collection) for an isolated run under exclusive writer exclusion. It SHALL atomically compare the pinned head, identity, evidence and repair preconditions again before replacement.

#### Scenario: Repair preserves the original evidence

- **WHEN** an operator attempts to repair a run
- **THEN** The repair operation SHALL preserve the original digest, version, state, receipts, start bindings, leases, fences, queued turns, subscriptions, clocks, child streams, effect evidence and delivery records. Loss of required non-replayable evidence SHALL block repair.

#### Scenario: Provider maintenance is explicit

- **WHEN** an operator uses the maintenance interface
- **THEN** Relational maintenance SHALL be available outside a test runner. InMemory repair SHALL operate inside the same isolated live store under its gate, require an independent immutable image captured before damage and replace the node collection and checkpoint together. The operation SHALL be idempotent and SHALL NOT grant execution authority or repair automatically on a normal read.

#### Scenario: Repair is interrupted or repeated
- **WHEN** a verified rebuild fails before committing or a caller retries after an unknown commit result
- **THEN** observers SHALL see either the whole old projection or the whole verified replacement
- **AND** a repeat against an already matching projection SHALL be a no-op without advancing the head or appending work

#### Scenario: A writer or a competing identity invalidates the plan
- **WHEN** exclusion cannot be established, a live turn exists, a required coordinate changes or a rebuilt child identity collides with another run
- **THEN** the provider SHALL refuse the plan without partial updates and require a fresh verification before a later attempt

#### Scenario: A repaired run has pending work
- **WHEN** normal hosts restart after repair of a waiting, cancelling or already terminal run
- **THEN** existing fenced execution and delivery paths alone SHALL resume applicable duties
- **AND** a prior operation replay SHALL retain its exact receipt while a stale fence SHALL fail for a new append

#### Scenario: Evidence outside the projection is lost
- **WHEN** required ownership, receipt, child or pending-delivery evidence is missing or cannot be established
- **THEN** projection repair SHALL refuse to manufacture it and SHALL leave recovery to the existing integrity or store restoration procedure
