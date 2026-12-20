## ADDED Requirements

### Requirement: Protected retry classification survives a change of worker

Every eligible worker SHALL classify admission and effects from the same committed occurrence, provider time and controls. A local acknowledgement MAY defer work. Its presence or absence alone SHALL NOT classify an effect, prove non-entry or allow release. Only a committed retry decision SHALL advance the ordinal. Recovery of the same attempt SHALL preserve its ordinal and deadline.

#### Scenario: Clean retry migrates

- **GIVEN** the prior attempt returned with verified pre-effect failure or completed cleanup, no earlier protected effect in the occurrence remains unresolved and the fenced retry decision is committed
- **WHEN** the original or another eligible worker resumes a zero-backoff yield or a due timer after capacity is available
- **THEN** both placements SHALL preserve the same operation, protection token, complete ticket group, retry ordinal and prior certainty
- **AND** after clean success and normal scope exit the runtime SHALL release exactly once without operator confirmation.

#### Scenario: A later rollback covers only its own attempt

- **GIVEN** A loses an external acknowledgement, B verifies only its own rollback and C subsequently succeeds under authorized retry
- **WHEN** the owner classifies the entire occurrence at exit
- **THEN** it SHALL require trusted causal evidence bound to the exact operation and attempt for each claimed rollback, and SHALL quarantine the group while A remains unresolved
- **AND** an ordinary failure result, an error code or a physical return alone SHALL NOT classify an unverified external failure as clean.

#### Scenario: Recovery finds an incomplete admission

- **WHEN** the new owner reconciles an interrupted admission
- **THEN** only an authoritative committed position excluding any possible prior entry MAY establish non-entry
- **AND** a lost acknowledgement, an older format, a missing row or an expired owner SHALL NOT suffice
- **AND** recovery of a potentially dispatched in-flight attempt SHALL retain ambiguity and obey the existing protected redispatch proof rule.

#### Scenario: The prior submission remains uncertain

- **WHEN** a submit may have escaped, a protected attempt times out or recovery finds unresolved execution
- **THEN** the owner SHALL retain the exact capacity in `AmbiguousHeld` while recoverable and SHALL prohibit overlapping protected invocation
- **AND** neither a physical return, a replacement owner, duplicate suppression nor a successful retry alone SHALL erase that uncertainty
- **AND** on exit the obligation SHALL transfer to capacity-reserving quarantine before progression.

### Requirement: Every protected exit follows its lexical obligation

Every owner SHALL settle the committed lexical occurrence, including exits without a step ID. For definite exits the owner SHALL persist the intended outcome, verify exact release of the full original group and only then publish progression. For ambiguous exits it SHALL commit the exact quarantine transfer before progression or atomically with the dependent outcome. A pending release SHALL NOT count as a receipt.

#### Scenario: A predicate fails before the first protected step

- **GIVEN** a two-pool lease has activated and no prior protected effect is possible
- **WHEN** an authored condition throws and the governance write is blocked
- **THEN** the original failure and occurrence SHALL remain recoverable without fabricating a step ID
- **AND** no completion timestamp, terminal result or terminal notice SHALL be published while release is blocked
- **AND** after exact release the failure SHALL be published once without re-evaluating the elected predicate or entering its step.

#### Scenario: A condition follows an unresolved submission

- **WHEN** a later condition fails in an occurrence retaining earlier uncertainty
- **THEN** the absence of a dispatch for that condition SHALL NOT clear the earlier uncertainty
- **AND** the complete obligation SHALL transfer to quarantine before publishing the failure.

#### Scenario: A request selector fails before acquisition

- **WHEN** a request selector fails before any reservation is made
- **THEN** the workflow SHALL preserve the structural failure without creating a fictitious grant, dispatch or release.

### Requirement: Only settled protected outcomes may cross a composition seam

An unsettled outcome SHALL NOT enable branch or item return, successor item admission using that item's slot, a merge, parent instruction, subsequent acquisition, terminal projection or child terminal notice. A committed quarantine satisfies this rule while retaining the exact units. Scope-local settlement SHALL preserve independent eligible siblings and respect the existing workflow-wide control election.

#### Scenario: A bounded item awaits release

- **WHEN** a failed or successful protected item parks for settlement
- **THEN** it SHALL relinquish its execution-path token, retain its admission slot and keep its outcome unavailable to either join policy
- **AND** a surviving independent sibling MAY progress within the existing admission and cancellation rules.

#### Scenario: A DAG child finishes protected work

- **WHEN** a workflow acting as a DAG child reaches an unsettled exit
- **THEN** the child SHALL withhold terminal publication and its join notice until the exact disposition is committed
- **AND** its existing terminal commit SHALL atomically include the notice and the separate DAG turn SHALL join the authoritative child once, including on replay.

#### Scenario: Stop arrives during settlement

- **WHEN** a stop or deadline competes with pending cleanup
- **THEN** an already elected workflow final decision SHALL survive cleanup
- **AND** without that election the existing control order SHALL apply, suppressing forbidden results, merges and new admissions while preserving every outstanding disposition.
