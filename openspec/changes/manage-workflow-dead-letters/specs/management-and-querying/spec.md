## ADDED Requirements

### Requirement: Operators inspect failure episodes within authorized scope
The privileged Durable provider surface SHALL support bounded filtered queries and single-episode lookup by stable identity. It SHALL provide disposition, revision, attempts, timestamps, reason, binding and resolution history with safe defaults. It SHALL enforce independent permissions for metadata, protected details, redrive and resolution on every call. Public workflow handles SHALL expose no such commands.

#### Scenario: A restricted operator reads an episode
- **WHEN** an operator has only metadata permission
- **THEN** the operator sees only scoped redacted metadata, cannot inspect payloads or modify records and cannot infer another scope's existence from a cursor or identifier

### Requirement: Administrative commands have one audited outcome
A command SHALL name one exact delivery, failure generation, store incarnation, expected revision, actor scope, reason and idempotency key. It SHALL atomically compare and record one authorized outcome with immutable audit evidence. An identical authorized retry SHALL return its original receipt before checking current episode state. Changed reuse SHALL conflict. Resolve SHALL close the episode with a recorded reason without delivery, workflow mutation or physical deletion.

#### Scenario: Two operators and a lost response
- **WHEN** redrive and resolution race on the same revision and the winning operator loses the response
- **THEN** exactly one state transition commits, a replay returns the original result and a changed request cannot reuse the key

#### Scenario: A repaired delivery fails again
- **WHEN** the new generation exhausts its own bounded attempts
- **THEN** a distinct open episode retains earlier evidence and a command for the earlier generation cannot close it

#### Scenario: Resolution before binding
- **WHEN** an authorized operator resolves an unbound poisoned obligation while a binding is attempted
- **THEN** exact delivery and route or intent revisions serialize the winner under maintenance authority without a fabricated instance grant or cancellation of an independent start
