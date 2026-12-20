## ADDED Requirements

### Requirement: Eligible selection and independent dispatch
Durable adapters SHALL filter by role and exact binding before ranking, limiting and claiming executable or typed dispatch work. Inline, retry and recovery paths SHALL apply the same eligibility decision. Owner contention, a stale revision and missing local support SHALL preserve recoverability without charging handoff failure or a global delay. Real failures SHALL be isolated per record under DR-080.

#### Scenario: Incompatible burst precedes eligible work
- **WHEN** a batch limit of one encounters thousands of earlier incompatible items
- **THEN** a compatible record can progress without any unsupported claim and the unsupported items stay visible to their own worker

#### Scenario: A dispatcher cannot read an outbound type
- **WHEN** an old dispatcher lacks a valid stored concrete mapping
- **THEN** it does not poison or acknowledge the record, a matching dispatcher can send with the original EventId, and genuinely corrupt bytes remain diagnosable independently

#### Scenario: Busy owner holds a sibling branch
- **WHEN** another host retries a matching inbox handoff beyond the poison threshold while the owner remains live
- **THEN** contention consumes no failure attempts and the delivery remains eligible for one committed application
