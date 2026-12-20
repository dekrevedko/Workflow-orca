## MODIFIED Requirements

### Requirement: Runtime modes share execution semantics
Ephemeral and durable execution SHALL consume the same compiled-plan model and SHALL implement the same fiber, scope, join, merge, cancellation, and terminal semantics for capabilities supported by both modes.

#### Scenario: Contract checks across all cases
- **WHEN** checking state transitions against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Persistence residency and durable-only compatibility handling SHALL be the only mode-specific differences for those shared behaviors. A local capability miss SHALL defer durable execution to a compatible worker. Only proven durable incompatibility or exhausted genuine failure qualifies for parking. Subject to that restriction, Durable mode MAY enter `Parked` for definition, plan-fingerprint, envelope-version, poison, or unsupported-capability diagnostics; ephemeral mode SHALL instead report a typed definition-start or execution failure and SHALL NOT enter `Parked`.

#### Scenario: Equivalent workflow runs in both modes
- **WHEN** an equivalent supported definition receives the same branch results and external events in ephemeral and durable modes
- **THEN** both modes produce the same observable business outcome, merge ordering, and residual cleanup

#### Scenario: Unsupported or incompatible execution is reported by mode
- **WHEN** a definition is unsupported by the selected mode or persisted durable execution is incompatible with its registered plan
- **THEN** ephemeral execution reports a typed failure while durable execution records the applicable `Parked` reason and diagnostics

## ADDED Requirements

### Requirement: Local readiness precedes author admission
Both engines SHALL validate the installed definition and exact required readers at admission and recheck after queued work changes owner. Ephemeral SHALL remain local, enforce shutdown admission, and report a typed capability failure before mutating an incompatible instance. Durable SHALL distinguish local absence from a proven invalid durable binding.

#### Scenario: A queued local operation loses its binding
- **WHEN** shutdown, replacement or registration conflict invalidates an operation before author entry
- **THEN** no stale callback executes or publishes and no unrelated local workflow loses its progress
