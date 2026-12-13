## ADDED Requirements

### Requirement: Durable state reads distinguish checkpoint absence
For a durable `GetStateAsync<TState>` query using the bound state type, an absent checkpoint followed by an existing instance projection SHALL raise `WorkflowStateUnavailableException` with code `WF-STATE-UNAVAILABLE` and the instance identity.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

On the absent-checkpoint path, a missing projection SHALL raise `WorkflowInstanceNotFoundException`. The requested type SHALL be validated first. Present checkpoints SHALL retain existing validation and detached decoding. Provider errors, cancellation and invalid checkpoint format or payload SHALL retain their own outcomes.

#### Scenario: A durable instance has no committed root state
- **WHEN** a correct-type query observes no checkpoint for an existing durable instance, including a pending start, a failed initialization, or a deadline before committed state
- **THEN** the state query raises `WorkflowStateUnavailableException`, and callers can use `GetSnapshotAsync` to inspect lifecycle status

#### Scenario: First state commits during the absence check
- **WHEN** a state read observes no checkpoint and the first checkpoint commits before the existence read returns an existing instance
- **THEN** the query reports the observed state absence and a subsequent query can return a detached copy of the committed state

#### Scenario: No projection exists for a retained handle
- **WHEN** the state read finds no checkpoint and no projection for the handle's instance
- **THEN** it raises `WorkflowInstanceNotFoundException`
