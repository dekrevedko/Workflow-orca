## ADDED Requirements

### Requirement: Outbox marks accept only dispatch outcomes

InMemory, PostgreSQL and SQL Server SHALL accept only Dispatched, Retryable or Poisoned as requested MarkAsync outcomes for any outbox kind. A valid target SHALL still require the current positive attempt, a live claim, existing applicable authority checks and required entry proof at settlement. Invalid targets SHALL return false on an otherwise authorized live claim and SHALL NOT change its state or effects.

#### Scenario: Invalid assignment on a live claim

- **WHEN** a worker requests Pending, Claimed or any undefined value on a live ordinary, internal, untyped or typed record
- **THEN** the request returns false and preserves the attempt, lease deadline, entry proof, identity, payload, retry schedule, failure count, poison details, ledger and successor wakes
- **AND** a subsequent otherwise legal settlement can consume that same attempt exactly once

#### Scenario: Direct settlement and redrive have different authority requirements

- **WHEN** an otherwise eligible direct generation-zero attempt has no ambient worker grant
- **THEN** settlement continues to work and any supplied grant remains subject to incarnation checks
- **AND** a redriven record requires the current attempt and a grant matching the store incarnation, destination and writer key, even if the same worker held a previous generation

#### Scenario: Typed dispatch has not entered

- **WHEN** a matching worker requests an ordinary mark on a typed publication before authorized send entry
- **THEN** even a permitted outcome is refused without fabricating send evidence
- **AND** existing conditional release and authorized materialization failure handling remain distinct

#### Scenario: An invalid target arrives after an authority change

- **WHEN** a worker has lost authority, the attempt was replaced, the caller is canceled or the lease expires during a lock wait
- **THEN** no requested disposition applies and existing cancellation, authority and stale-handle rules retain precedence
- **AND** a matching authorized attempt found expired at settlement is retired under existing rules and cannot revive on clock rollback

#### Scenario: A permitted request can produce a different stored outcome

- **WHEN** a current entered publication reaches its failure limit on a Retryable request
- **THEN** it records the existing terminal poison decision once with the required evidence
- **AND** a repeated mark after a lost reply cannot charge that attempt again or affect a newer claim

### Requirement: Historical invalid outbox states retain their evidence

Providers SHALL preserve the original record and evidence for a persisted undefined outbox state. Operators SHALL have a documented read-only way to identify affected records. Encountering the state alone SHALL NOT authorize dispatch, claim, success, deletion, automatic reset, poison or redrive.

#### Scenario: A store contains a previously accepted unknown value

- **WHEN** a retained store is inspected or reopened with an outbox state outside the defined storage domain
- **THEN** the inspection can identify the affected key, kind, attempt and raw state without exposing the business payload or modifying the record
- **AND** normal recovery neither fabricates delivery proof nor makes that row eligible for another send

#### Scenario: An unknown state prevents destructive maintenance

- **WHEN** an undefined outbox state is the deciding blocker for an otherwise maintainable instance
- **THEN** inspection reports PendingOutboxDispatch and archive and purge recheck the state atomically and return Rejected with that blocker
- **AND** no record is reclassified as Pending and no related evidence is removed, even after an earlier favorable inspection

#### Scenario: A notice cannot be classified during observer cleanup

- **WHEN** unsubscribe or expiry pruning encounters an unknown state among the addressed notices for a run, subscription and boot recipient
- **THEN** the subscription expires normally but the coordinate and its notices remain protected without consuming live capacity or counting a removal
- **AND** bounded scans still advance and wrap, prune unrelated eligible coordinates and resume pruning this coordinate within the normal bound once safe

#### Scenario: The record has a valid nonterminal state

- **WHEN** a persisted row is Pending or Claimed
- **THEN** that value alone is insufficient to classify the row as corrupt and its existing eligibility and expiry rules continue to apply
