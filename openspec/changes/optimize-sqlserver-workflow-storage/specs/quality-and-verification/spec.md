## ADDED Requirements

### Requirement: SQL Server workflow optimizations qualify protected operations under contention

Before enabling an optimized SQL Server write, transport or selector, qualification SHALL compare the experimental provider and affected Durable and DAG paths at matched durability, deployment, isolation and operation budgets. It SHALL demonstrate equivalent activation, fencing, recovery and delivery and retain the current path unless predeclared gain, correctness and regression criteria are met.

#### Scenario: Admission or authority operations are combined

- **WHEN** a store is missing, incompatible, restored or rotated, or a reservation blocks, fails, times out or is cancelled during a SQL Server operation
- **THEN** verification proves the applicable failure or reconciliation outcome, no unauthorized effects, bounded waits, independent progress on disjoint keys and successful reuse of a clean pooled session after failure

#### Scenario: A writer waits across an ownership change

- **WHEN** a SQL Server writer races same-key creation, cancellation, deadline expiry, takeover or a lost commit response
- **THEN** qualification verifies a fresh time and authority decision after waits, exact accepted keys, no duplicate effects, stale-owner rejection and preserved recovery evidence after reopening

#### Scenario: A faster SQL Server path moves work into another phase

- **WHEN** payload size, client placement, history, queue skew, competing selectors or shutdown changes the apparent gain
- **THEN** evidence distinguishes client commands, server work, acknowledgement, handle return, output and final persisted settlement and retains every timeout, stale disposition and unresolved attempt in the adoption decision
