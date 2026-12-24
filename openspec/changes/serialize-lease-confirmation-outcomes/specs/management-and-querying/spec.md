## ADDED Requirements

### Requirement: Trusted confirmation reports the committed provider outcome during owner contention

For InMemory, PostgreSQL and SQL Server, the Durable recovery service SHALL preserve the existing stop confirmation result precedence and at-most-once capacity release. A call that wins a verified release SHALL return `Released` when only workflow publication is blocked by an execution owner and durable recovery is established. An eligible replay SHALL return `AlreadyConfirmed` even before publication. Confirmation SHALL confer no execution authority.

#### Scenario: A live worker holds the grant after suspension

- **WHEN** the worker has committed quarantine and still holds the execution grant while a trusted caller releases the original complete ticket group
- **THEN** the winning call returns `Released` before the worker yields and the pool reflects exactly one release
- **AND** the workflow checkpoint may still report quarantine while repair is pending
- **AND** Owner contention alone SHALL NOT exhaust the workflow version retry budget, trigger a second release or require the owner to yield before either call returns.

#### Scenario: Two callers observe the same accepted confirmation

- **WHEN** another eligible request uses the same or a fresh unused ID for that token while publication is pending
- **THEN** it returns `AlreadyConfirmed` without rebinding the winning ID, releasing another ticket or advancing dependent work
- **AND** an ID already accepted for another token instead returns `ConfirmationConflict`

#### Scenario: Uncertain acknowledgement followed by replay

- **WHEN** cancellation, timeout or connection loss interrupts the reply after the provider commits
- **THEN** the committed release and repair duty survive and retrying the same ID and token returns `AlreadyConfirmed` from accepted evidence
- **AND** a caller lacking proof of acceptance cannot infer success from elapsed time, an idle pool, a busy owner or a failed read

#### Scenario: Confirmation has no qualifying commit

- **WHEN** an unused ID targets a live lexical obligation, a normally released token or a missing token
- **THEN** live ownership returns `NotConfirmable` and normal release or absence returns `TokenNotFound` under the existing precedence
- **AND** an unaccepted request never creates a confirmation receipt or an owner repair duty
