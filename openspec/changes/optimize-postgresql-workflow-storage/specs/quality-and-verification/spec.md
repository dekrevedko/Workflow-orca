## ADDED Requirements

### Requirement: PostgreSQL workflow optimizations qualify native plans against real decisions

Before enabling an optimized PostgreSQL write or selector, qualification SHALL compare real provider operations and affected Durable and DAG paths under matched versions, deployments, durability and inputs. It SHALL demonstrate equivalent decisions under faults and contention, report latency, resource use and failures per path and keep the existing path unless predeclared gain and regression criteria are met.

#### Scenario: A conditional write contends or loses its reply

- **WHEN** concurrent PostgreSQL clients submit identical and incompatible starts or append across a takeover, control change, deadline, rollback or interrupted commit response
- **THEN** qualification demonstrates the defined result or reconciliation for each caller, exact identity and binding, no duplicate or partial effects, stale-owner rejection and recovery from durable evidence after reopening

#### Scenario: Query plans encounter different work distributions

- **WHEN** qualifying a PostgreSQL selector on sparse, skewed, mixed and inactive streams with locked, delayed, incompatible and expiring work
- **THEN** the evidence verifies eligible heads, fair extras, live sibling exclusion, per-attempt settlement and wake recovery across competing selectors and compares actual plan work and tail latency including plan reuse under changed distributions

#### Scenario: A fast sample conceals a regression

- **WHEN** small and large payloads, different client placements or concurrent workers produce conflicting PostgreSQL results
- **THEN** report the results separately against predeclared limits including handle, output and settlement latency and withhold the affected optimization when evidence is inconclusive or any required limit fails
