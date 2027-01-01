## ADDED Requirements

### Requirement: Internal transition checks and application share one decision

For workflow lifecycle commands, protected lease reconciliation and outbox attempt settlement, the owning component SHALL define legal transitions in one deterministic typed policy per lifecycle. A permission query and application with identical validated facts SHALL agree on eligibility and the resulting action. Evaluating it SHALL perform no I/O, state mutation, dispatch, clock sampling or authority acquisition. Only the existing authorized owner or transaction MAY apply the result.

#### Scenario: An earlier permission check becomes stale

- **WHEN** a caller observes an allowed transition and the relevant owner, epoch, version, attempt, control, deadline or supporting evidence changes before application
- **THEN** the applying path SHALL validate current authority and facts at the existing protected boundary and discard any stale decision
- **AND** a positive query SHALL confer no right to mutate, invoke business code or bypass a fence

#### Scenario: A workflow has work on another fiber

- **WHEN** a fiber blocks while a sibling remains runnable
- **THEN** both engines SHALL retain aggregate runnability and SHALL NOT treat permission to register the wait as permission to park the whole instance
- **AND** if all remaining live work blocks, the existing aggregate derivation SHALL determine residency

#### Scenario: A terminal instance receives a late signal

- **WHEN** a workflow reaches a terminal outcome and a late signal, control or outstanding cleanup arrives
- **THEN** the runtime SHALL preserve its existing rejection or idempotent response without reopening business execution
- **AND** independently authorized cleanup MAY complete without changing the terminal outcome

#### Scenario: Release evidence is incomplete

- **WHEN** reconciliation sees a quarantined obligation without sufficient matching proof of release
- **THEN** it SHALL preserve the obligation and SHALL NOT infer release or active lease loss from missing tickets alone
- **AND** a verified provider acceptance SHALL remain distinct from publication by an eligible workflow owner

#### Scenario: A dispatch attempt has been superseded

- **WHEN** an earlier dispatcher tries to settle an outbox record after another attempt has claimed it
- **THEN** the provider SHALL reject the stale attempt without changing the current record, sibling attempts or delivery obligations

#### Scenario: A transition is unspecified

- **WHEN** the state, signal or evidence combination has no legal rule
- **THEN** evaluation SHALL grant no mutation and SHALL supply no usable target state
- **AND** the caller SHALL preserve existing invalid-input, conflict, recovery and diagnostic behavior for that operation
- **AND** The policy SHALL distinguish a permitted change from an idempotent outcome, rejection or required revalidation.
