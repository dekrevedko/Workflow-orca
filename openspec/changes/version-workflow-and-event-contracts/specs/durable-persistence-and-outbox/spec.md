## ADDED Requirements

### Requirement: Durable catalogs protect every access path
Each Durable adapter SHALL implement DU-080 atomic compare-and-bind and exact read checks for the store incarnation. All direct and staged registrations, lazy first use, pending starts, DAG children, checkpoints, outputs, rollover and terminal reads SHALL preserve the original contract references. A backend with no binding capability SHALL fail closed before serving work. Stored input content identity SHALL remain distinct from schema identity.

#### Scenario: Competing first registrations
- **WHEN** overlapping batches concurrently declare incompatible bindings in an empty store
- **THEN** one compatible transaction wins, no losing-only row or handle escapes, and an identical retry can recover the committed result after a lost reply

#### Scenario: Reopening a completed workflow
- **WHEN** a second worker requests the state of a completed instance using a mismatched contract or a stale cache after store replacement
- **THEN** it reloads authoritative bindings and refuses an incompatible read before invoking any decoder
