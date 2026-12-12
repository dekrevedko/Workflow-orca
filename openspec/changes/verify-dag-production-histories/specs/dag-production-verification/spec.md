## ADDED Requirements

### Requirement: Independent review and production refinement

Verification SHALL record independent assessments and validate actual committed DAG transitions against the Lean model.

#### Scenario: A committed node transition is corrupted
- **WHEN** a recorded prefix changes a node outcome or a stream coordinate
- **THEN** the verifier rejects that prefix and emits a reproducer including the first affected transition

### Requirement: Stateful properties shrink reproducibly

The suite SHALL exercise sequences of dependent production commands and shrink a failing history.

#### Scenario: An incorrect expectation is injected
- **WHEN** a seeded run encounters the injected discrepancy
- **THEN** the control demonstrates a shorter failing command sequence and the normal property passes with the same seed

### Requirement: Committed DAG state survives database interruption

The suite SHALL exercise abrupt interruption and restart of isolated PostgreSQL and SQL Server instances.

#### Scenario: A committed operation returns after restart
- **WHEN** the store reopens the same data and retries the original operation after subsequent progress
- **THEN** the checkpoint agrees with the retained journal and the original receipt returns without a duplicate commit

### Requirement: Concurrent histories respect real time

The suite SHALL check bounded histories of overlapping provider operations against an independent sequential specification.

#### Scenario: No valid ordering exists
- **WHEN** replies admit no serial order consistent with completed-before-invoked constraints
- **THEN** the checker rejects the history and preserves the operations needed to diagnose the failure

### Requirement: Mutation sensitivity is measurable

The suite SHALL automate targeted mutation tests and distinguish surviving mutants, detected mutants and tool errors.

#### Scenario: The gate loses sensitivity
- **WHEN** mutation detection falls below the documented threshold or the target is empty
- **THEN** the verification run fails
