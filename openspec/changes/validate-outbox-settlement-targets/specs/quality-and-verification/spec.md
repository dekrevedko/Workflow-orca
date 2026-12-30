## ADDED Requirements

### Requirement: Provider certification distinguishes outbox states from mark outcomes

Provider certification SHALL exercise MarkAsync against independent outcome expectations for all supported providers. It SHALL compare caller results, observable effects and retained state, including recovery. A test that only checks the returned Boolean or reuses the implementation predicate as its oracle SHALL NOT qualify.

#### Scenario: All record shapes and target values

- **WHEN** testing ordinary custom records, continuations, DAG work and workflow events without identity or with identity before and after send entry
- **THEN** cover every declared enum value, negative and high undefined values, permitted outcomes and invalid assignments on fresh handles
- **AND** compare the original claim, a second settlement, subsequent selection, retry and poison evidence, and the required dispatch or wake effects

#### Scenario: Direct requests and redrive grants

- **WHEN** checking generation zero without a grant and a redriven publication with current and superseded handles
- **THEN** prove that eligible direct calls still succeed and that a supplied obsolete incarnation is fenced
- **AND** require matching writer, destination and incarnation for redrive, separately covering an absent grant, each mismatch and an earlier-generation attempt

#### Scenario: Authority changes at commit

- **WHEN** a caller submits a zero, stale or superseded attempt, or an applicable worker, destination or incarnation check fails
- **THEN** verify that neither an otherwise valid nor an invalid target bypasses the existing fence
- **AND** on each database prove a live settlement is blocked, let the real database clock cross expiry under lock and commit retirement before injecting clock rollback
- **AND** verify the old handle cannot settle and a successor can progress after either a valid or invalid request

#### Scenario: An earlier state or the reply is unavailable

- **WHEN** the caller loses a settlement response or a worker reopens a store containing invalid historical rows
- **THEN** verify evidence after independent PostgreSQL and SQL Server reopen and after InMemory service reconstruction over the same backing store
- **AND** show one legal settlement per handle, no invented evidence or automatic replay of unknown rows and continued progress of unrelated eligible records

#### Scenario: Cleanup protects evidence without starving peers

- **WHEN** retained fixtures include undefined instance rows and unknown addressed notices beside healthy records
- **THEN** test inspection, archive, purge after an earlier clean inspection, unsubscribe and expiry pruning on every provider
- **AND** verify exact evidence and affected siblings survive, the expired subscription is inactive, unrelated cleanup progresses across bounded pages and eligible pruning resumes after reconciliation

#### Scenario: A provider loses its check

- **WHEN** a negative control permits Claimed or an unknown value for just one provider path
- **THEN** an independent case detects the affected kind and fails on that provider even if all built-in pump calls use permitted targets
