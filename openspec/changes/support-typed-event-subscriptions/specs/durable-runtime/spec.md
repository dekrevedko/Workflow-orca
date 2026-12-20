## MODIFIED Requirements

### Requirement: Event routing outcomes are typed
`IWorkflowEventIngress` SHALL expose payloadless and typed `AcceptAsync` overloads over one immutable envelope whose closed route is direct instance, definition/correlation, definition fanout, subscriptions with an optional exclusive reply definition, or exact-definition start-or-deliver.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Shared matching SHALL use the pinned member set and optional exact filter. Exclusive matching SHALL be exact ordinal and case-sensitive on event contract name/version and correlation. Correlation routing SHALL resolve at most one active wait by `(DefinitionId, event contract, CorrelationId)`; registering a second active exclusive wait for that key, including in one instance, SHALL fail with `AmbiguousWaitRegistrationException` before parking. Public input SHALL never contain wait sequence, fiber, scope, provider generation, checkpoint, or raw command identity.

#### Scenario: Correlation pair would become ambiguous
- **WHEN** a workflow attempts to register an active exclusive wait whose definition/contract/correlation key is already active
- **THEN** registration fails deterministically before parking, so delivery never chooses arbitrarily

#### Scenario: Live instance has no matching wait
- **WHEN** an event targets a live or cold nonterminal instance with no matching active wait
- **THEN** acceptance stores it in that instance's inbox and a later matching wait claims it without broker redelivery

#### Scenario: Event identity is redelivered
- **WHEN** the same target receives the same `EventId` with identical or different normalized envelope bytes
- **THEN** identical bytes return `Duplicate`, different bytes return `Rejected(EventConflict)`, and neither can satisfy another occurrence

#### Scenario: Correlation pair is reused later
- **WHEN** one wait consumes an event and a later loop occurrence registers the same event/correlation pair
- **THEN** the next pending or later accepted event in durable acceptance order may satisfy the new wait and occurrence-specific matching belongs in `CorrelationId`

#### Scenario: Definition fanout is accepted
- **WHEN** a fanout route is accepted for one definition identity
- **THEN** the provider atomically snapshots all current nonterminal persisted instances for that `DefinitionId` across versions, independent of the accepting host's registered catalog or resident instances, persists one independently deduplicated delivery per target, excludes later instances, and treats an empty snapshot as accepted

#### Scenario: Start-or-deliver is accepted
- **WHEN** a route carries exact definition identity/version, start idempotency key, typed workflow input, and a distinct event payload
- **THEN** acceptance atomically creates or reuses a durable pending start intent bound to identity/version/normalized input and retains the event; a definition-owning host then atomically creates or reattaches the compatible instance, target inbox delivery, and continuation without inferring input from event payload

#### Scenario: Callback-only ingress accepts start-or-deliver
- **WHEN** a definition-less ingress host accepts a start-or-deliver route whose durable start binding is not already incompatible
- **THEN** it commits the pending start intent and event without loading a definition, and a later definition-owning pump materializes them without broker redelivery

#### Scenario: Accepted start intent cannot be resolved
- **WHEN** the pump proves a permanent semantic incompatibility from authoritative data, beyond a local reader or version absence
- **THEN** it records observable poison against the durably owned intent/event rather than losing it or changing the earlier acceptance result

## ADDED Requirements

### Requirement: Subscription ownership survives host loss
The store SHALL atomically bind global identity, frozen target set, optional reply obligation, delivery revisions and continuation work. It SHALL serialize membership with creation and termination, retain accepted work without automatic expiry, and protect one consumption per event and instance. Each match SHALL commit inbox progression, resume data, timeout dismissal and authoritative transition under the same fence. Failure before commit SHALL leave the delivery re-matchable.

#### Scenario: Crash and redelivery
- **WHEN** one recipient commits and another worker dies before its match commits
- **THEN** a replacement can consume only the outstanding copy, independently of the completed recipient and without recalculating membership

#### Scenario: Capacity or identity conflict
- **WHEN** the event would exceed the audience limit or a selected inbox is at capacity
- **THEN** global duplicate or conflict wins first, otherwise the specified limit rejection or retryable capacity error leaves no partial acceptance

### Requirement: Accepted delivery identity survives disposition
Durable admission SHALL assign a stable identifier to each independent delivery, including an unbound reply or start obligation. The store SHALL preserve its original event, route, order, known target, schema, one-time binding decisions, attempts and disposition independently of sibling deliveries. Cleanup SHALL retain the evidence required for inspection and deduplication. Ephemeral SHALL retain its existing bounded process-local receipt policy.

#### Scenario: Early reply and two subscribers
- **WHEN** one accepted event creates two shared copies and an unbound exclusive reply
- **THEN** each has its own stable identity and later binding the reply or settling one copy never rewrites either other identity

#### Scenario: Pre-Init fanout
- **WHEN** a selected target finishes Init after a crash
- **THEN** assigning its reserved delivery to the appropriate declaration or ordinary lane preserves the original delivery identity and ordering key
