# Durable resumed-event metadata

## Purpose

Preserve accepted metadata and trustworthy awaited payload binding through durable replay, checkpoint and exact consumption, with explicit compatibility and qualification scope.

## Requirements

### Requirement: Durable resumes preserve original inbound metadata
Both active-wait matching and buffered registration matching SHALL preserve the
accepted event's own ID, name/version, correlation, original UTC occurrence,
nullable original causation and fixed-codec payload through facts, pending state,
checkpoint/reload and first eligible step consumption.

#### Scenario: Contract checks across all cases
- **WHEN** validating a durable resume against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Original time/cause SHALL
remain separate from matched fact identity, command causation and match time.
Legacy records lacking the new original fields SHALL use null original cause and
stored match time, never the current clock. Kernel matches without an inbound
envelope SHALL retain registered-wait fallback. [DR-062; AC-643]

#### Scenario: Match and occurrence clocks differ
- **WHEN** an accepted inbound event matches before or during wait registration and a replacement later drives the persisted resume
- **THEN** the first eligible consumer observes the independently supplied original metadata, while the fact retains its own match time and identity

#### Scenario: Historical metadata is absent
- **WHEN** a new reader loads an actual pre-change matched fact or pending checkpoint without original fields
- **THEN** it deterministically preserves known old fields with null original cause and stored match time, without inventing original metadata

### Requirement: Durable typed materialization uses the awaited nominal binding
The exact owned wait obligation SHALL persist a versioned awaited nominal
payload-type verifier or explicit payloadless marker, retained across pending
reconciliation and all pre-consumption execution checkpoints.

#### Scenario: Contract checks across all cases
- **WHEN** validating a durable resume against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Durable resumed
materialization SHALL check it before decoding. Structural legacy waits MAY use
their exact trusted authored descriptor. Dynamic waits without trustworthy proof,
payloadless waits with submitted bytes, malformed/unknown proof and authored-proof
disagreement SHALL NOT authorize arbitrary typed materialization. The verifier
SHALL use the documented closed-type nominal identity, not claim exact Type-object
identity over arbitrary load contexts, and SHALL NOT become routing/dedup identity
or cause reverse type loading, scanning or a new registration API. The public
dynamic descriptor SHALL preserve name/version; no reconstructed generic-instance
guarantee is added. [DR-063; AC-644]

#### Scenario: New process checks a dynamic typed resume
- **WHEN** a dynamic descriptor not declared by any structural wait or Publish resumes in a new process
- **THEN** the known compatible typed descriptor materializes the preserved value and a distinct JSON-compatible nominal payload type with the same wire name/version is rejected before decoding

#### Scenario: Payloadless or unprovable legacy dynamic data contains typed bytes
- **WHEN** a same-route payload is present but the awaited descriptor is payloadless or an old dynamic obligation lacks a trustworthy binding
- **THEN** typed materialization fails closed instead of guessing an awaited type from the bytes, ingress descriptor, current clock or unrelated cache

#### Scenario: Type name changes without wire identity changes
- **WHEN** an application renames its CLR payload type or changes its assembly identity while retaining explicit wire name/version
- **THEN** routing identity remains unchanged, but old persisted nominal bindings are not silently reinterpreted as the new type and require separately qualified drain/migration compatibility

### Requirement: Retry parking commits exact resume consumption
An entered attempt's retry transition SHALL consume its exact prior resume once
in the same expected-version commit as positive-backoff timer parking and the
resulting checkpoint.

#### Scenario: Contract checks across all cases
- **WHEN** validating a durable resume against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Before the retry timer fires, the prior pending resume SHALL
be absent from aggregate and checkpoint and its consumed fact SHALL be recorded
once. A later retry/following step SHALL not re-expose that envelope. Ordinary
structural Delay, budget yield and throttle queueing before eligible consumption
SHALL retain it. StepOperationId/attempt and physical-effect authority retain their
existing contracts. [DR-064; AC-645]

#### Scenario: Failed resumed body parks for positive backoff
- **WHEN** a body has observed its resume and the retry policy commits a timer-backed retry
- **THEN** exact consumption and cleared pending state are visible before timer advancement and the later retry has no old envelope, with the same logical operation and next policy ordinal

#### Scenario: Structural delay precedes the consumer
- **WHEN** a matched continuation parks at a structural delay or admission/throttle boundary before eligible business consumption
- **THEN** that checkpoint retains its exact pending metadata and binding rather than consuming them as retry cleanup

### Requirement: Durable metadata qualification states compatibility and review scope
The change SHALL retain old-writer bytes, deterministic current-source metadata
and journal assertions, representative source-removal failures, exact discovery and
actual cold-process PostgreSQL/SQL Server proof before source qualification.

#### Scenario: Contract checks across all cases
- **WHEN** validating a durable resume against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

It
SHALL state public/persisted DTO changes and the legacy dynamic drain requirement
in numbered requirements, phase/prerelease records and source mapping. Local,
hosted, native, provider and mixed-version claims SHALL be limited to actual
executions. Commissioned same-session Astra reviews SHALL be labeled technical
peer reviews, not represented as outside-session owner approval. [DR-065; AC-646]

#### Scenario: Candidate is handed to a reviewer
- **WHEN** the candidate claims D01 source qualification
- **THEN** its exact tested tree, positive/negative evidence, original metadata and binding compatibility, review provenance and local/hosted limits are recorded separately from merge authority
