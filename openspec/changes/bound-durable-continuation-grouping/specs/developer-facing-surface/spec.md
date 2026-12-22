## ADDED Requirements

### Requirement: Durable hosts configure bounded continuation grouping through typed options
`OrcaCore.Hosting.DurableEngineHostOptions` in `OrcaCore.Durable.Hosting` SHALL expose four optional public `int` properties with public get and init. `ContinuationWorkerConcurrency` (W) defaults to 8, `ContinuationMaxRecordsPerInstance` (K) to 3, `ContinuationExtraRecordLimit` (E) to 4 and `ContinuationMaxRecordsPerClaim` (B) to 8. W, K and B SHALL be positive, E SHALL be nonnegative and W + E SHALL fit in Int32.

#### Scenario: Registration owns the four limits

- **WHEN** a host registers grouping options
- **THEN** Registration SHALL validate immediately, freeze an owned snapshot, compare all four declared values in duplicate role checks and reject invalid or conflicting registration before mutating services.

#### Scenario: Host settings govern only local reads

- **WHEN** the host applies the registered limits
- **THEN** K equal to one or E equal to zero SHALL disable supplemental records. B SHALL cap each ordinary continuation read independently of the aggregate limit W + E. Settings SHALL be host-local with no persisted workflow, capability, partition or delivery identity change.

#### Scenario: Defaults and equivalent duplicate registration
- **WHEN** the same role is registered with omitted limits and then with explicit defaults and otherwise identical options
- **THEN** the host SHALL use one frozen profile with eight workers, at most three records per grouped instance, four extras shared across the pump and at most eight records per read
- **AND** changing any declared value on a repeated registration SHALL reject the conflict even when another limit masks its effect

#### Scenario: Invalid input or arithmetic boundary
- **WHEN** a required positive count is nonpositive, the extra limit is negative, or the aggregate exceeds Int32 capacity
- **THEN** registration SHALL throw `ArgumentOutOfRangeException` naming the offending option before starting a service or changing the registration set
- **AND** valid limit combinations SHALL be evaluated without overflow or proportional upfront allocation

#### Scenario: Operators tune and disable grouping
- **WHEN** an operator chooses a smaller read, different host limits or disables supplemental records
- **THEN** each host SHALL enforce its own values after restart without a store migration or peer agreement
- **AND** XML documentation, the operator guide and a compiling registration example SHALL describe scope, defaults, ranges, interaction, tuning signals, restart and fallback without exposing an internal service option or claiming configuration binder support
