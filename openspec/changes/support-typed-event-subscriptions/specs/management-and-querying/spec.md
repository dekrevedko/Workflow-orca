## MODIFIED Requirements

### Requirement: Application wait snapshots expose authored facts
`WorkflowInstanceSnapshot.ActiveWaits` SHALL expose opaque `WaitId`, immutable `AuthoredLocation`, registration time and optional deadline. Exclusive waits SHALL expose exact contract and correlation. Each shared wait SHALL expose one ID, subscription name, all approved concrete contracts and optional resolved correlation filter without inventing a single contract. `ActiveWaits` SHALL omit passive declarations, `FiberId`, `ScopeId`, wait sequence, raw park reason and obligation ownership.

#### Scenario: Application lists active waits
- **WHEN** an operator inspects waits for a workflow with nested branches/items
- **THEN** results identify authored paths and matching data without runtime routing identities or a `WaitLong` kind

#### Scenario: A family wait races a delivery
- **WHEN** a reader spans a match of an unfiltered shared wait
- **THEN** one coherent revision shows the entire wait and member list or the resulting progression without that wait
