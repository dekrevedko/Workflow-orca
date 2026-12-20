## ADDED Requirements

### Requirement: Protected disposition remains recoverable through separate commits

The fenced retry or exit decision SHALL preserve evidence distinguishing eligibility, proven non-entry, possible physical entry, physical return and uncertain external effect. Each owner SHALL revalidate the evidence under current provider fencing and expected workflow version. Every pending action SHALL retain an independent durable wake through disposition and publication.

#### Scenario: A worker adopts a pending obligation

- **WHEN** an eligible owner takes over
- **THEN** it SHALL match the store, partition, workflow, generation, lexical occurrence, token, exact request or full ticket group and any operation, attempt and dispatch against the committed decision.

#### Scenario: Release succeeds and the acknowledgement disappears

- **WHEN** a worker dies after governance commits release but before workflow publication, possibly after transfer to a queued successor
- **THEN** the replacement SHALL reconcile the original intent against the matching receipt without rerunning business code, releasing the successor or requiring a zero pool count
- **AND** duplicate delivery SHALL preserve the same decision and at most one visible outcome.

#### Scenario: Evidence disagrees with the original grant

- **WHEN** a successful receipt cannot be verified against the original token, ownership, permitted confirmation and complete ticket identities, units and provider generations
- **THEN** the runtime SHALL preserve the pending outcome and original evidence, expose a diagnosable recovery duty and withhold progression
- **AND** it SHALL NOT invent quarantine, substitute a grant, reacquire missing tickets or repeatedly enter business code.

#### Scenario: A stale worker reports return

- **WHEN** a fenced worker reports a physical return for its original dispatch
- **THEN** only that exact dispatch MAY gain return evidence
- **AND** the report SHALL confer no current grant, result authority or external stop proof.

#### Scenario: A writer cannot interpret protected evidence

- **WHEN** a worker lacks the required persisted protocol or the store has an incompatible incarnation
- **THEN** the worker SHALL be rejected before admission or mutation, preserving the durable duty for a compatible owner.
