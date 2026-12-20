## MODIFIED Requirements

### Requirement: Inbound and outbound envelopes carry complete routing and causal metadata
`WorkflowInboundEvent` and `WorkflowInboundEvent<TPayload>` SHALL contain one event contract, globally unique caller-created `EventId`, `CorrelationId`, optional causation `EventId`, non-default UTC occurrence time, fixed-codec-detached payload, and exactly one closed `WorkflowEventRoute`.

#### Scenario: Contract checks across all cases
- **WHEN** verifying a workflow contract against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Routes SHALL be direct instance, definition/correlation, definition fanout, subscriptions with an optional exclusive reply definition, or exact-definition start-or-deliver carrying definition identity/version, start idempotency key, and fixed-codec typed start input distinct from event payload. `WorkflowOutboundEvent` SHALL contain contract, replay-stable runtime event identity, correlation, optional causation, origin instance/definition/version, deterministic occurrence time, and contract-checked payload materialization. Neither envelope SHALL expose wait/fiber/scope/provider/checkpoint/outbox-record identities.

#### Scenario: Broker handler forwards a self-routing event
- **WHEN** an upstream envelope already carries its route and identifiers
- **THEN** the handler can submit it without looking up workflow definitions, instances, waits, or engine state

#### Scenario: Published event is dispatched
- **WHEN** an application dispatcher receives a workflow outbound event
- **THEN** it can route and deduplicate using stable contract/event/correlation/causation/origin data without receiving a provider record

## ADDED Requirements

### Requirement: Subscription access uses a verified concrete descriptor
A resumed shared wait SHALL retain exact event identity, resolved subscription, original cause, correlation, occurrence time, nominal proof and concrete wire binding. The common typed view SHALL decode only through the captured concrete reader and expose a detached assignable value. Missing proof SHALL fail closed. Envelope identity SHALL include route and reply definition when present.

#### Scenario: A replacement worker resumes an interface wait
- **WHEN** an invoice family accepted a concrete paid event before restart
- **THEN** both the concrete identity and paid-specific members survive and a different subscription or JSON-compatible undeclared type cannot materialize the value
