## MODIFIED Requirements

### Requirement: Application wait snapshots expose authored facts
`WorkflowInstanceSnapshot.ActiveWaits` SHALL expose opaque `WaitId`, immutable `AuthoredLocation`, registration time and optional deadline. An exclusive wait SHALL expose its exact contract and correlation. A shared wait SHALL expose its subscription name, all approved concrete contracts and optional resolved correlation filter, with one wait identity and no invented single contract. Passive declarations SHALL NOT be active waits. It SHALL NOT expose `FiberId`, `ScopeId`, wait sequence, raw park reason, or obligation ownership.

#### Scenario: Application lists active waits
- **WHEN** an operator inspects waits for a workflow with nested branches/items
- **THEN** results identify authored paths and matching data without runtime routing identities or a `WaitLong` kind

#### Scenario: A family wait races a delivery
- **WHEN** a reader spans a match of an unfiltered shared wait
- **THEN** one coherent revision shows the entire wait and member list or the resulting progression without that wait
