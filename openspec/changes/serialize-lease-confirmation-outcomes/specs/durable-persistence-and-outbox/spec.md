## ADDED Requirements

### Requirement: Pending confirmation repair survives owner contention and transfer

InMemory, PostgreSQL and SQL Server SHALL commit the accepted identity, release of the complete original grant, disposition evidence and independently discoverable repair duty atomically under the existing governance fences. The workflow checkpoint update SHALL remain a separate owner-fenced operation at the expected version. A deferred update requires authoritative acceptance evidence and either the exact pending duty or proof of completed reconciliation.

#### Scenario: Repair runs after the confirming host disappears

- **WHEN** the confirming host stops immediately after release and the current owner yields, expires or is replaced
- **THEN** an eligible owner discovers the outstanding duty, reloads the current checkpoint and original grant evidence and records the winning confirmation once
- **AND** the duty clears only with the matching checkpoint commit, without replaying the external operation or provider release
- **AND** No delivery or in-process notification SHALL be required for rediscovery.

#### Scenario: Owner changes while repair is being attempted

- **WHEN** the first repair encounters an occupied grant, an advanced workflow version or a completed competing repair
- **THEN** the runtime distinguishes these outcomes, revalidates current evidence when needed and preserves the original caller's committed result
- **AND** an occupied grant with verified pending repair ends the inline attempt without consuming repeated conflict retries
- **AND** A stale owner, late reply or retry SHALL NOT alter a successor grant.

#### Scenario: Deadline or cancellation wins workflow control

- **WHEN** a stop election, timeout, cancellation or terminal commit intervenes between release and repair
- **THEN** the control decision retains priority and repair remains independently discoverable after terminality
- **AND** reconciliation preserves terminal outcome, dependent admission rules and capacity conservation

#### Scenario: Inconsistent or missing evidence

- **WHEN** a receipt has a different holder, instance, token or original ticket group, or the required pending and completion evidence cannot be established
- **THEN** no unverified release is reported as successful, no unverified checkpoint closure is written and unresolved evidence is preserved
- **AND** a partial diagnostic ticket view cannot substitute for the authoritative original grant or override an independently proven receipt

#### Scenario: Repeated interruption and retained data

- **WHEN** a compatible worker opens retained state containing a pending release or an already reconciled confirmation and interruption recurs
- **THEN** it preserves the original proof, prevents premature cleanup and converges on one matching closure once an eligible owner can progress
- **AND** an existing confirmed token remains idempotent through the required retention interval
