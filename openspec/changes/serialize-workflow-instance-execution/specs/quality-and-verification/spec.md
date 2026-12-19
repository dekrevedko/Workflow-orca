## ADDED Requirements

### Requirement: Execution ownership has adversarial evidence across modes
Verification SHALL cover a common decision model, public application traces in both engines, local contention in the development store and independent worker processes against PostgreSQL and SQL Server. Each claim SHALL identify its source revision, test inputs, executed cases and limitations. Model results and tests skipped or compiled out SHALL NOT establish provider behavior. Plans SHALL specify fairness, responsive clocks, available storage, compatible workers and required external evidence as progress assumptions.

#### Scenario: Duplicate wake under one healthy owner
- **WHEN** a healthy one-attempt step is held across multiple pump cycles and then succeeds or fails, including a synchronous prefix
- **THEN** tests SHALL assert one entry and one correct committed result, no false poison, prompt unrelated progress and no attempt advance without a committed retry

#### Scenario: Old and new owners have the same stream version
- **WHEN** the former process loses authority with an append in transit, the successor acquires without changing the version and the old process resumes
- **THEN** each relational provider SHALL demonstrate stale rejection for mutation, governance, renewal and release and separately the opposite schedule where a previous commit survives takeover
- **AND** a separate same-boot reacquisition fixture SHALL hold all other predicates current, admit the stale write only with the epoch check removed and reject it with the check intact

#### Scenario: Control, timeout and recovery interact
- **WHEN** exercising remote cancellation, termination, early and late wakes, blocked physical work, takeover and lost responses
- **THEN** tests SHALL measure election, dispatch, token delivery, physical return, retained capacity, exact release or quarantine and terminal observation independently
- **AND** tests SHALL inject loss on both sides of admission, effect, result commit, acknowledgement, resource disposition and publication and check the same logical identity on restart

#### Scenario: Backpressure and drain interrupt dispatch
- **WHEN** a mailbox saturates, an ephemeral timer rearms during retirement or a durable batch fails or stops
- **THEN** controls and physical returns SHALL remain serviceable, stale claims SHALL fail, accepted work SHALL retain a path to progress and no shutdown SHALL assert unproven settlement

#### Scenario: Independent workers lose contact
- **WHEN** exercising each relational provider with a paused worker, a killed worker and live rollback, including during a held database lock and after an expiry rejection followed by clock rollback
- **THEN** tests SHALL distinguish logical authority, recorded activity, receipt, confirmed death and external submission, including a late duplicate receipt after terminal publication
- **AND** the explicit protected-step fixtures SHALL separate actual return from delayed submission on both providers without waiting for terminal cancellation to unblock a live step

#### Scenario: Cold governance and advanced ports contend
- **WHEN** two hosts race stop and deadline with multi-instance release or resize in both orders
- **THEN** tests SHALL show FIFO and full reservation recovery, including a control in which omitting both waiter control revision and outstanding intent admits a reservation that the intact gate rejects
- **AND** distinct tests SHALL reject mismatched partition configuration and same-worker legacy unfenced claim writes

#### Scenario: Ownership is qualified for deployment
- **WHEN** an adapter is proposed for release
- **THEN** evidence SHALL include a fresh-schema and incompatible-writer drill, clock and process failure, restoration with isolated writers, unrelated-key progress, idle and hot-key load, renewal cost, cancellation latency and measured failover against the reviewed baseline
