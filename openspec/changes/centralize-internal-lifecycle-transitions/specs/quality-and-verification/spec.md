## ADDED Requirements

### Requirement: Internal lifecycle rules have independent executable transition coverage

Each migrated lifecycle SHALL have a reviewed expectation matrix independent of its implementation. Qualification SHALL cover every declared state and signal pair, each distinct guard outcome, overlapping guards, unknown values and a negative control. It SHALL compare checks, applied decisions and observable effects across the relevant live and recovery paths.

#### Scenario: The rule set evolves

- **WHEN** a state, signal, guard or applying path is added or changed
- **THEN** verification SHALL detect unclassified combinations, conflicting outcomes and bypasses of the owning decision
- **AND** an injected illegal edge or omitted required guard SHALL fail a named independent assertion

#### Scenario: A query is repeated and later applied

- **WHEN** permission is queried repeatedly against the same facts and the operation is then applied under unchanged valid authority
- **THEN** verification SHALL show deterministic agreement, including the exact target or non-mutating disposition, and no query-induced write, I/O, callback, telemetry or additional store operation

#### Scenario: Engines observe equivalent workflow decisions

- **WHEN** Ephemeral and Durable execute equivalent workflows with waits, cancellation, deadline races and late signals
- **THEN** tests SHALL compare the common lifecycle semantics while preserving mode-specific diagnostics and recovery guarantees
- **AND** replay SHALL NOT execute business callbacks or regenerate external effects

#### Scenario: Authority changes between check and commit

- **WHEN** competing owners, delayed release evidence or reclaimed outbox attempts invalidate a decision on InMemory, PostgreSQL or SQL Server
- **THEN** deterministic schedules SHALL demonstrate rejection or revalidation without corrupting the winner, its receipts, successor work or terminal status
- **AND** tests SHALL verify recovery in a surviving InMemory store and after an independent process reopens each database
