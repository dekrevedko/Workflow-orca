## MODIFIED Requirements

### Requirement: Waits match by declared event identity and correlation
The runtime SHALL register ordinary structural and dynamic waits against an explicit payloadless or typed
`WorkflowEventContract` descriptor plus `CorrelationId`. Subscription waits SHALL match a pinned concrete member and its optional resolved correlation filter. Exclusive matching SHALL use exact ordinal contract
name/version and correlation identity. A typed resumed payload SHALL materialize only through the
same compatible descriptor and the fixed workflow value codec; CLR type names, assembly names,
serializer metadata, broker destinations, attributes, and runtime discovery SHALL NOT become event
identity.

#### Scenario: Matching external event arrives
- **WHEN** an accepted event has the expected contract name/version and correlation for a waiting instance
- **THEN** the owning wait is consumed once and the workflow resumes with descriptor-checked access to its detached payload

#### Scenario: A correlation pair would become ambiguous
- **WHEN** a second active exclusive wait would use the same `(DefinitionId, event contract, CorrelationId)` as an existing active exclusive wait
- **THEN** registration fails with `AmbiguousWaitRegistrationException` before the second wait parks

### Requirement: Event routing supports direct, correlation, and fanout targeting
`WorkflowInboundEvent` SHALL carry exactly one closed self-routing `WorkflowEventRoute`: direct
`InstanceId`; correlation within one `DefinitionId`; committed-snapshot fanout within one
`DefinitionId`; subscriptions with an optional exclusive reply definition; or exact-definition start-or-deliver containing `DefinitionId`,
`DefinitionVersion`, `StartIdempotencyKey`, and fixed-codec workflow input distinct from the event
payload.

#### Scenario: Contract checks across all cases
- **WHEN** checking event routing and wait ownership against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`IWorkflowEventIngress.AcceptAsync` SHALL return the closed
`Accepted`/`Duplicate`/`Rejected(WorkflowEventAcceptanceRejection)` union. Only `Accepted` and
`Duplicate` SHALL mean OrcaCore durably owns the complete envelope and route intent and an upstream
broker MAY acknowledge. A rejection SHALL commit no envelope ownership or partial fanout target set.

#### Scenario: Caller submits a definition-scoped fanout event
- **WHEN** the provider can atomically snapshot the complete current nonterminal persisted target set across definition versions
- **THEN** acceptance commits that stable set and independently deduplicated per-target deliveries, accepts an empty set, excludes later instances, and reuses the same membership on redelivery

#### Scenario: Caller submits an exact-definition start-or-deliver event
- **WHEN** the route carries exact definition identity/version, start idempotency key, workflow input, and a distinct event payload
- **THEN** acceptance atomically creates or reuses the compatible pending start intent and event or returns `Rejected(StartConflict)` before ownership

#### Scenario: Direct target is absent or terminal
- **WHEN** a new event directly names an absent or terminal instance
- **THEN** ingress returns the exact direct-target rejection without committing ownership, while an identical redelivery of a previously accepted event still returns `Duplicate`

## ADDED Requirements

### Requirement: Shared membership and exclusive replies are separate
The subscription route SHALL capture current matching declarations at first acceptance using exact approved member identity and optional exact correlation. It MAY include one separate exclusive reply for a named definition. All versions of that reply definition SHALL be excluded from the shared set. Declaration membership SHALL never create an exclusive index entry. A matching DefinitionFanout target copy SHALL belong to the matching shared declaration, otherwise ordinary fanout eligibility applies.

#### Scenario: Several jobs already wait for a recall
- **WHEN** four current subscribed jobs wait on the same recall key and a fifth starts after the broadcast
- **THEN** the first four can progress independently, the fifth is excluded on retry, and ordinary invoice reply uniqueness is unchanged

#### Scenario: One reply and two observers
- **WHEN** the shared route names a reply definition and two other definitions have matching observers before the exclusive wait is installed
- **THEN** each observer obtains one delivery and a later matching invoice can claim the reserved reply once without reaccepting the envelope

### Requirement: Matching and cancellation serialize per target
Both engines SHALL restrict candidate routes before oldest-eligible selection. Each occurrence SHALL have one winning match or control decision, preserve first-step payload lifetime and leave losing accepted signals observable. Ephemeral SHALL serialize per-target deduplication and matching on its owner, retain the locally frozen set for retry within retention and make no cross-process promise.

#### Scenario: A reply precedes an older or newer broadcast
- **WHEN** a shared wait has an eligible copy and a different pending direct reply
- **THEN** only its copy can satisfy that shared wait and the reply remains available for its intended receiver

#### Scenario: A callback races repeated delivery
- **WHEN** simultaneous same-ID events carry equal or changed cause during a repeated wait
- **THEN** one fingerprint wins, the other deliveries classify as duplicate or conflict, and none consumes the next wait
