## MODIFIED Requirements

### Requirement: Accepted events reactivate cold durable work
An accepted event matching a persisted wait SHALL commit a continuation independently of process
residency. A definition-owning pump SHALL load the exact bound definition identity, version, and
fingerprint, rehydrate authoritative state, apply the inbox event once, and resume execution.
Callback-only ingress SHALL commit the same envelope, pending start intent when applicable, and
continuation handoff without loading workflow definitions or executing workflow code.

#### Scenario: Event is accepted by a callback-only host
- **WHEN** a callback-only ingress process owns no workflow catalog or engine and accepts an event for later definition-owned work
- **THEN** provider state retains the event and handoff until a compatible definition-owning host materializes or resumes it without upstream redelivery

#### Scenario: Local absence differs from durable incompatibility
- **WHEN** a worker cannot resolve the accepted version or a required reader locally
- **THEN** it SHALL leave the handoff eligible without failure charge, even if it knows a different version of the same definition
- **AND** only proven irrecoverable incompatibility may poison the affected delivery or start intent without changing the acknowledgement
