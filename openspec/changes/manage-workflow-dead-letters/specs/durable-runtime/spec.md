## MODIFIED Requirements

### Requirement: Durable publish uses the transactional outbox
Every durable authored `Publish` SHALL create a complete `WorkflowOutboundEvent` with stable event contract name/version, replay-stable `EventId`, correlation, optional inbound causation `EventId`, origin instance/definition/version, deterministic UTC occurrence time, and fixed-codec payload.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Workflow progression and the external outbox record SHALL commit atomically. The external outbox pump SHALL invoke only application `IWorkflowEventDispatcher.DispatchAsync(WorkflowOutboundEvent, CancellationToken)`, SHALL never forward internal continuation records or provider `OutboxWrite`, and SHALL preserve the same event identity across at-least-once retries. `WorkflowEventDispatchResult.Succeeded` SHALL mark dispatched, `RetryableFailure(WorkflowEventDispatchFailure)` or non-cancellation adapter exception SHALL retain retryability only below the persisted limit, cancellation SHALL release the claim, and `PermanentFailure(WorkflowEventDispatchFailure)` SHALL record observable poison state carrying the immutable stable-code/optional-detail failure.

#### Scenario: Host crashes around publish commit
- **WHEN** a host fails before or after the atomic workflow/outbox commit
- **THEN** recovery observes either neither transition nor record, or both, and never a committed workflow transition with a missing outbound event

#### Scenario: Broker send succeeds before dispatch acknowledgement
- **WHEN** the process fails after the application dispatcher sends but before OrcaCore marks the record dispatched
- **THEN** a later attempt may resend the same outbound `EventId`, preserving the at-least-once contract for downstream deduplication

For external workflow-event records the provider SHALL pin a finite positive failure limit at publication, count each durably settled retryable result or non-cancellation adapter exception once per exact attempt and poison at the limit. Manual and automatic pumps SHALL share the counter across restart. Claims, contention, deferral, cancellation and uncertain provider commits alone SHALL NOT spend the budget. Preserve uncertainty for possibly entered sends. Only a new authorized generation starts a fresh counter.

#### Scenario: Retry threshold after restart
- **WHEN** a publication with limit two records one retryable failure, changes hosts, then records an adapter exception on another attempt
- **THEN** the second recorded failure opens one dead letter and stops automatic retry. A repeated settlement or abandoned claim cannot increment the counter again
