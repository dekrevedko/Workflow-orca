## ADDED Requirements

### Requirement: Hosts configure ordinary limits independently of step types
Role-specific hosts SHALL expose immutable validated named execution policies with an explicit scope. Both roles SHALL support host-local policies. Only Durable SHALL support distributed policies through a capable provider. Configuration SHALL distinguish execution resources from transient pools and protected leases. Hosts SHALL support a versioned advanced admission policy over an immutable bounded snapshot without exposing mutable counters, synchronization handles, provider transactions or release authority to steps.

#### Scenario: Invalid deployment fails before work
- **WHEN** a deployment has missing keys, invalid classes, empty policies, invalid windows or limits, ambiguous aliases, incompatible policy versions, conflicting duplicate registrations, an unsupported scope or a legacy exact-type throttle on an ordinary bound step
- **THEN** configuration preflight rejects it before installation or work, reporting distinct sorted affected keys and reasons
- **AND** invalid host options fail at configuration. Definition registration retains the existing mode, dispatcher and pool checks in order, then reports ordinary incompatibilities through `HostIncompatible` carrying `DefinitionHostCompatibilityFailure.ExecutionResources` before comparing fingerprints or installing any staged definition

#### Scenario: Dynamic registration and atomic startup
- **WHEN** one definition in a staged batch needs two missing keys, or the same incompatible definition is registered dynamically
- **THEN** both paths identify the same immutable, ordinally sorted distinct key and reason pairs. No catalog entry or workflow is created, and a failed startup starts no loops
- **AND** an existing registered handle and its budgets survive a failed dynamic registration

#### Scenario: Incompatible workers share a store
- **WHEN** a second worker advertises a different scope for the same bound key or different distributed policy semantics within the same store and partition
- **THEN** it cannot admit affected work, silently fall back locally or reset existing budgets

#### Scenario: Different local capacities
- **WHEN** two compatible Durable hosts bind one local key with different positive numerical ceilings
- **THEN** each host enforces its own limits and charge history. The persisted capability distinguishes local from distributed scope and requires compatible class definitions, rate mode, windows and custom policy identity

#### Scenario: Advanced allocation cannot defeat hard limits
- **WHEN** a custom policy proposes admission, deferral or a decision based on stale inputs
- **THEN** the engine checks revisions and built-in limits atomically, defers only with a bounded recovery path and recomputes when stale
- **AND** invalid output or policy failure surfaces a diagnostic without consuming capacity, a start or a business retry
