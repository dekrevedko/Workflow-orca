## ADDED Requirements

### Requirement: Definition contracts bind schema identities to roles
Both engines SHALL compute the same role-labelled manifest under CR-080 from supported fixed-codec metadata. It SHALL bind the distinct input, state, output or resultless marker, nested values, event directions, authored coordinates and subscription member set separately from structural fingerprint and opaque code. A manifest revision SHALL be immutable for an exact definition ID/version within its catalog.

#### Scenario: Definition admission
- **WHEN** a host admits a definition directly or as part of a staged set
- **THEN** direct and staged admission SHALL check local typed references and exact manifest, rejecting incompatible bindings with typed conflict before exposing any handle.

#### Scenario: Identical type inventory with a different assignment
- **WHEN** input or root state changes between integer and string under the same key and plan fingerprint while the inventory stays unchanged
- **THEN** local and cross-host admission reject the new binding, identify the role and leave the original registration usable

#### Scenario: A field changes without a type rename
- **WHEN** a nested value or static wait payload changes its serialized schema under an unchanged type name
- **THEN** comparison catches the change before a start, cold read or execution can reinterpret earlier bytes

### Requirement: Concrete event schemas are immutable
The trusted application catalog SHALL bind each exact wire name and positive version to one fixed-codec schema or explicit no-payload publication. Both engines SHALL check compatible generated and reflection metadata. No message SHALL nominate executable types or modify a schema. A signal-only wait SHALL ignore bytes without claiming a payload schema or authorizing typed access. A dynamic selection SHALL validate the concrete binding before consuming or parking.

#### Scenario: Two deployments assign different shapes to one event
- **WHEN** two publications or typed readers disagree on the serialized data of the same event version
- **THEN** the second registration fails atomically and requires a new event version for an incompatible contract

#### Scenario: Signal-only and typed observers
- **WHEN** a trusted typed event satisfies an untyped signal wait
- **THEN** the wait can resume but every typed payload request through that signal fails before decoding, including after replacement
