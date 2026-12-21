## ADDED Requirements

### Requirement: Protected disposition remains recoverable through separate commits

The fenced retry or exit decision SHALL preserve evidence distinguishing eligibility, proven non-entry, possible physical entry, physical return and uncertain external effect. Each owner SHALL revalidate the evidence under current provider fencing and expected workflow version. Every pending action SHALL retain an independent durable wake through disposition and publication. Commit the decision, original grant, scoped result or workflow election, evidence and recovery obligation together.

#### Scenario: Preserving the disposition across owners and provider versions

- **WHEN** a provider handles a protected operation
- **THEN** Store an immutable intent ID and purpose.
- **AND** Governance SHALL bind each receipt to that intent, purpose and complete original group under current authority and the existing lock order.
- **AND** Preserve distinct ordinary, compensation and confirmed-stop evidence.
- **AND** A private pending duty SHALL survive a final election and SHALL NOT permit business entry under an elected workflow stop.
- **AND** A new, incompatible provider protocol SHALL reject legacy writers before mutation.

#### Scenario: A worker adopts a pending obligation

- **WHEN** an eligible owner takes over
- **THEN** it SHALL match the original store incarnation, partition, workflow, generation, lexical occurrence, token, exact normalized request and, once granted, the full original ticket group and any operation, attempt and dispatch against the committed decision.

#### Scenario: Release succeeds and the acknowledgement disappears

- **WHEN** a worker dies after governance commits release but before workflow publication, possibly after transfer to a queued successor
- **THEN** the replacement SHALL reconcile the original intent against the matching receipt without rerunning business code, releasing the successor or requiring a zero pool count
- **AND** duplicate delivery SHALL preserve the same decision and at most one visible outcome.

#### Scenario: Evidence disagrees with the original grant

- **WHEN** a successful receipt cannot be verified against the original token, ownership, permitted confirmation and complete ticket identities, units and provider generations
- **THEN** the runtime SHALL preserve the pending outcome and original evidence, expose a diagnosable recovery duty and withhold progression
- **AND** it SHALL NOT invent quarantine, substitute a grant, reacquire missing tickets or repeatedly enter business code.

#### Scenario: An elected outcome needs repair

- **WHEN** an elected disposition has inconsistent evidence or reconciliation loses its owner
- **THEN** the provider SHALL permit narrowly fenced duty updates preserving the winner and the wake, independently of ordinary claims, even while final failure is pending
- **AND** it SHALL withhold dependent publication, use bounded backoff and retain a low-rate read-only check after the attempt budget, with privileged redacted diagnostics and an audit trail
- **AND** only an exact authoritative reconciliation can resume disposition. A safe retry of the same intent requires intact original ownership and no conflicting receipt. No operator assertion can manufacture release.

#### Scenario: Governance recovers after the write budget is exhausted

- **WHEN** close repeatedly times out before writing, the owner changes and the provider becomes available
- **THEN** a low-rate probe SHALL automatically schedule the current owner to finish against a matching receipt or, given intact ownership, authoritative absence of conflicting evidence and continuing permission, to retry the exact action with a bounded budget
- **AND** failed batches SHALL preserve low-rate spacing across restart. Contradictions SHALL remain blocked. No probe can supply trusted confirmation.

#### Scenario: Two detached tokens compete for a confirmation ID

- **WHEN** a trusted caller requests confirmation of a detached token and another caller uses the same ID for a different token
- **THEN** the detached obligation SHALL remain independent of any candidate ID. Only the atomic governance commit accepting the trusted request under MG-064 SHALL bind the winner, release its exact original group, persist the receipt and schedule reconciliation even for a terminal workflow
- **AND** an unaccepted or conflicting candidate SHALL confer no authority and cannot prevent a later eligible fresh request
- **AND** recovery following release before the workflow tombstone SHALL finish only the accepted winner under current authority without reopening the workflow or inventing confirmation.

#### Scenario: The same proof arrives twice or with changed coordinates

- **WHEN** a receipt or attestation is replayed
- **THEN** an identical verified record SHALL be idempotent, a changed binding SHALL be rejected and contradictory authoritative evidence SHALL block affected settlement
- **AND** no version conflict, cleanup retry or acknowledgement loss SHALL re-enter the business body.

#### Scenario: A stale worker reports return

- **WHEN** a fenced worker reports a physical return for its original dispatch
- **THEN** only that exact dispatch MAY gain return evidence
- **AND** the report SHALL confer no current grant, result authority or external stop proof.

#### Scenario: A writer cannot interpret protected evidence

- **WHEN** a worker lacks the required persisted protocol or the store has an incompatible incarnation
- **THEN** the worker SHALL be rejected before admission or mutation, preserving the durable duty for a compatible owner.

#### Scenario: A store is restored after cutover

- **WHEN** an operator restores an isolated compatible backup under a fresh incarnation
- **THEN** the provider SHALL reject old writer authority, preserve original evidence and unresolved capacity, and rediscover every pending action under new authority
- **AND** a release present in the reconciled restored history SHALL discharge its original duty once under current authority using the original coordinates
- **AND** an earlier backup without that release SHALL retain the original duty and reject late receipts from the old store even for the same intent. Any new action requires fresh authority and full revalidation there
- **AND** admission SHALL remain blocked until post-backup activity, effects and capacity are accounted for. No historical receipt SHALL be rewritten to impersonate new proof.
