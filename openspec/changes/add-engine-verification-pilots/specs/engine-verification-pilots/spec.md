## ADDED Requirements

### Requirement: Reproducible ownership histories

The pilots SHALL compare observable state after each applicable command with an independent ownership model and support seed replay and shrinking.

#### Scenario: Reuse and duplicate delivery

- **WHEN** two instances contend for one key and a consumed delivery is repeated after reuse by its original instance
- **THEN** checks cover registration acceptance, the active occurrence, routing ownership and continuation history

#### Scenario: Replacement claim

- **WHEN** a continuation is reclaimed after expiry and an older attempt requests a disposition
- **THEN** checks cover the rejected disposition and preservation of the live or terminal replacement state

### Requirement: Evidence boundaries

The verification tooling SHALL separate bounded model evidence, generated execution and controlled schedules from release qualification.

#### Scenario: Strict scheduling

- **WHEN** the scheduler cannot replay the seeded fault or reports an uncontrolled call
- **THEN** the probe fails and supplies no passing concurrency evidence

#### Scenario: Isolated instrumentation

- **WHEN** a developer runs the concurrency experiment
- **THEN** only private scratch copies are rewritten and the solution, package inputs and DAG sources remain unchanged

#### Scenario: Model sensitivity

- **WHEN** checking the selected TLC profiles
- **THEN** the normal profiles must complete and each selected mutation must violate its designated invariant
