## ADDED Requirements

### Requirement: Evidence for each historical disposition
The reconciliation record SHALL identify each candidate, its task evidence, unresolved obligations and decision before moving any change.

#### Scenario: A closed issue has an unresolved task
- **WHEN** repository evidence cannot establish the task outcome
- **THEN** the task stays open with the missing evidence identified and the change stays active

### Requirement: Archival preserves traceability
Each archival batch SHALL preserve canonical meaning, unique evidence resolution and unrelated active requirements.

#### Scenario: An eligible change moves to a dated path
- **WHEN** the integrated tree is checked against the recorded baseline
- **THEN** each moved record resolves exactly once, immutable evidence is intact and every provenance difference is explained
