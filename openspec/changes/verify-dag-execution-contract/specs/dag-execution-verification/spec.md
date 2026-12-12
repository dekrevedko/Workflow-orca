## ADDED Requirements

### Requirement: Integrated execution preserves admission authority

The executable Lean model SHALL compose validated creation, scheduler choice, child joining, cancellation, fenced mutation and recovery over finite histories.

#### Scenario: A child starts
- **WHEN** an admission commits
- **THEN** the selected node is the lowest ready ordinal, its dependencies succeeded, and the resulting occupancy is within capacity

#### Scenario: A stale owner or prepared mapping returns
- **WHEN** a ticket has been replaced or a lower ordinal has become ready
- **THEN** the former ticket cannot write and the obsolete preparation cannot admit its node

### Requirement: Committed outcomes survive cancellation and recovery

The model SHALL preserve committed node outcomes across cancellation, ownership changes and recovery.

#### Scenario: The same child fact arrives again
- **WHEN** a logical child already joined
- **THEN** no second join commits and cancellation cannot resurrect completed work

#### Scenario: A run recovers
- **WHEN** the journal is reconstructed at any modeled checkpoint boundary
- **THEN** the resulting business state agrees with full replay and recovery creates no work

#### Scenario: Success is committed
- **WHEN** the run terminates successfully
- **THEN** every node has succeeded

### Requirement: Verification evidence remains traceable

The verification suite SHALL link each material guarantee to its requirement, implementation, theorem and executable evidence with scope limits.

#### Scenario: A referenced proof or regression disappears
- **WHEN** a required reference no longer resolves
- **THEN** the verification workflow fails

### Requirement: Concurrency and generated checks run continuously

The workflow SHALL run bounded concurrent exploration and reproducible generated differential comparisons.

#### Scenario: Two owners contend across a crash
- **WHEN** TLC explores expiration, retry, cancellation and recovery
- **THEN** the model checks stale writes, duplicate commits and terminal stability under the documented bounds

#### Scenario: A generated history disagrees
- **WHEN** production and Lean disagree on a generated input
- **THEN** the comparison fails with its seed, original input and a reduced reproducer for that discrepancy
