## ADDED Requirements

### Requirement: Protected retry classification survives a change of worker

Every eligible worker SHALL classify admission and effects from the same committed occurrence, provider time and controls. A local acknowledgement MAY defer work. Its presence or absence alone SHALL NOT classify an effect, prove non-entry or allow release. Only a committed retry decision SHALL advance the ordinal. Recovery of the same attempt SHALL preserve its ordinal and deadline.

#### Scenario: Binding evidence for a protected path

- **WHEN** a definition includes a protected path
- **THEN** Each protected path SHALL bind either engine evidence alone or an immutable trusted integration identity and version in the definition manifest.
- **AND** Declare whether successful completion can leave external work outstanding.
- **AND** Such a path SHALL require a trusted integration and validation inside the lease.

#### Scenario: Assessing failure and preserving uncertainty

- **WHEN** an owner classifies a protected occurrence
- **THEN** A clean failure SHALL require a fenced proof excluding entry, a pure structural failure that could have caused no new effect, or a verified pre-effect rejection or full cleanup from that integration.
- **AND** Preserve all earlier uncertainty.
- **AND** Each decision SHALL retain the evidence identity and cover the exact occurrence, operation, ordinal and physical dispatch where present.
- **AND** An unclassified step failure SHALL retain uncertainty even on the original worker.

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

#### Scenario: Identical failures carry different proof

- **WHEN** a protected step reports the same failure before any effect, after verified rollback, or after an external call loses its reply
- **THEN** only trusted proof covering that invocation and excluding every escaped effect SHALL permit a clean classification after entry
- **AND** a bare typed rejection, missing proof or a rollback scoped only to a database transaction with an independent send SHALL retain uncertainty
- **AND** a missing required worker capability SHALL defer business work without debit or loss of control eligibility.

#### Scenario: Recovery finds an incomplete admission

- **WHEN** the new owner reconciles an interrupted admission
- **THEN** only an authoritative committed position excluding any possible prior entry MAY establish non-entry
- **AND** a lost acknowledgement, an older format, a missing row or an expired owner SHALL NOT suffice
- **AND** recovery of a potentially dispatched in-flight attempt SHALL retain ambiguity and require exact return or trusted process death before physical replay of that operation.

#### Scenario: A remote body is paused behind a resource fence

- **WHEN** a protected invocation may still run remotely and an end-to-end resource fence excludes stale action
- **THEN** the fence MAY support trusted release of detached capacity but SHALL NOT alone authorize retry or redispatch of that operation
- **AND** if physical entry was possible the runtime SHALL require exact return or trusted process death as well as current eligibility before any replacement invocation.

#### Scenario: A successful submission outlives the step

- **WHEN** a protected submitter returns success or a dynamic wait with external work still outstanding
- **THEN** the runtime SHALL commit the verified accepted work and original operation, dispatch, token and work incarnation with the transition, independently of step policy, and retain them through suspension and restart
- **AND** ordinary release SHALL require trusted terminal validation of that same work inside the lease immediately on resume, with no earlier ambiguity or outstanding work
- **AND** cancellation, a throwing condition, an unproven terminal report or any exit before validation SHALL quarantine unresolved work on exit. Unknown submission outcome SHALL retain ambiguity. A pure wait alone SHALL create no external duty.

#### Scenario: The prior submission remains uncertain

- **WHEN** a submit may have escaped, a protected attempt times out or recovery finds unresolved execution
- **THEN** the owner SHALL retain the exact capacity in `AmbiguousHeld` while recoverable and SHALL prohibit overlapping protected invocation
- **AND** neither a physical return, a replacement owner, duplicate suppression nor a successful retry alone SHALL erase that uncertainty
- **AND** on exit the obligation SHALL transfer to capacity-reserving quarantine before progression.

### Requirement: Every protected exit follows its lexical obligation

Every owner SHALL settle the committed lexical occurrence, including exits without a step ID. For definite exits the owner SHALL persist the intended outcome, verify exact release of the full original group and only then publish progression. For ambiguous exits it SHALL commit the exact quarantine transfer before progression or atomically with the dependent outcome. A pending release SHALL NOT count as a receipt.

#### Scenario: Reconciling effects and governance evidence

- **WHEN** an owner evaluates the disposition of a protected occurrence
- **THEN** Confirming detached work SHALL require the existing trusted stop or effective end-to-end fence for every effect under that token.
- **AND** An elected ambiguity SHALL NOT be cleared by a later rollback observation.
- **AND** A lost governance acknowledgement alone SHALL NOT establish business ambiguity.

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

On initial execution and takeover the owner SHALL reconcile every pending disposition required by the particular consumer. An unsettled outcome SHALL NOT enable branch or item return, successor item admission using that item's slot, a merge, parent instruction, subsequent acquisition, terminal projection or child terminal notice.

#### Scenario: Continuing after quarantine and acquiring dependent resources

- **WHEN** an owner checks which consumers may proceed after disposition
- **THEN** Committed quarantine settles the exit for ordinary continuation, branch or item return, merge and terminal publication while reserving the exact units.
- **AND** It SHALL NOT authorize a dependent sequential, loop or post-join parent acquisition.
- **AND** Each such acquisition SHALL require exact release of all causally preceding leases on that path.

#### Scenario: Checking scope and generation boundaries

- **WHEN** an owner evaluates workflow progress
- **THEN** Rollover SHALL reject any outstanding obligation in the generation.
- **AND** Scope-local settlement SHALL preserve eligible independent siblings and respect the workflow-wide control election.

#### Scenario: A bounded item awaits release

- **WHEN** a failed or successful protected item parks for settlement
- **THEN** it SHALL relinquish its execution-path token, retain its admission slot and keep its outcome unavailable to either join policy
- **AND** the owner SHALL bound each settlement attempt and yield so an independent eligible sibling can progress within the existing admission and cancellation rules.

#### Scenario: A sibling releases its own slot after takeover

- **GIVEN** two admitted items A and B, one execution path and an eligible successor C
- **WHEN** A remains blocked on an unverifiable receipt across takeover and B settles
- **THEN** B SHALL be able to return and C to use B's slot while A retains its slot and the join remains pending
- **AND** new paths SHALL inherit parent dependencies in their generation. The join SHALL union returned predecessor sets. No lateral sibling or cross-instance DAG dependency is added.

#### Scenario: An inspection join observes a quarantined outcome

- **WHEN** an item has transferred to quarantine and other items remain eligible
- **THEN** both public joins SHALL allow siblings to finish and wait for every outcome without automatically cancelling siblings on failure
- **AND** absent an ancestor stop, `WhenAll` SHALL suppress the success merge on any failure and propagate a single failure directly or multiple failures as `SFE-JOIN-FAILED` in authored order. `WhenAllOutcomes` SHALL merge the ordered success and failure outcomes
- **AND** a dependent acquisition SHALL retain the predecessor identity and a recovery wake without queuing new demand until exact release is confirmed, even after restart.

#### Scenario: Quarantine survives ordinary continuation

- **WHEN** a later instruction, including another loop visit, follows a quarantined exit
- **THEN** the runtime MAY advance unrelated ordinary work but SHALL withhold a dependent acquisition even in a different pool, and SHALL reject `ContinueAsNew` with a generation-wide outstanding lease
- **AND** confirmation SHALL wake the blocked path for fresh control and eligibility checks without authorizing a stale owner or requiring a new acquisition after stop.

#### Scenario: A DAG child finishes protected work

- **WHEN** a workflow acting as a DAG child reaches an unsettled exit
- **THEN** the child SHALL withhold terminal publication and its join notice until the exact disposition is committed
- **AND** its existing terminal commit SHALL atomically include the notice and the separate DAG turn SHALL join the authoritative child once, including on replay. The node SHALL count toward `MaxConcurrentNodes` until terminal join.

#### Scenario: A deadline arrives after a predicate failure

- **WHEN** an unrecoverable root failure wins under the control order
- **THEN** the owner SHALL commit that final election with its intent before deferred cleanup and preserve it through a later deadline while withholding publication until disposition
- **AND** the same failure on a branch or item SHALL remain local, allowing a subsequent winning workflow deadline to suppress the merge during cleanup.

#### Scenario: Stop arrives during settlement

- **WHEN** a stop or deadline competes with pending cleanup
- **THEN** an already elected workflow final decision SHALL survive cleanup
- **AND** without that election the existing control order SHALL apply, suppressing forbidden results, merges and new admissions while preserving every outstanding disposition.
