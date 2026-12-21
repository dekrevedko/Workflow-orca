## ADDED Requirements

### Requirement: Hosted work claims carry lane-specific limits through every provider
The Durable host SHALL pass the relevant batch ceiling and lease on each new claim. PostgreSQL, SQL Server and InMemory SHALL enforce these requests at their supported tiers, preserving provider time, eligibility, selection, independent attempts, fencing and conditional cleanup. A host policy change SHALL NOT rewrite a live claim, extend owner authority or alter a persisted deadline. Preserve direct-call defaults and explicit one-shot limits.

#### Scenario: Continuation and auxiliary reads use different effective limits
- **WHEN** a host sets `ContinuationPumpBatchSize` and `ContinuationClaimLeaseDuration`
- **THEN** the batch SHALL bound each hosted ordinary caller allowance, expired-owner discovery, promotion and inbox sweep, with additional scheduling and worker limits where applicable
- **AND** ordinary continuation reads alone SHALL also apply the grouping read cap and use the continuation lease, preserving stricter provider and fallback bounds

#### Scenario: Outbox and timer claims differ
- **WHEN** `OutboxPumpBatchSize` and `OutboxClaimLeaseDuration` differ from `TimerSweepBatchSize` and `TimerClaimLeaseDuration`
- **THEN** lifecycle, workflow-event and hosted DAG child and ready claims SHALL receive the outbox pair and fenced timers SHALL receive the timer pair
- **AND** preserve selectors, DAG run and observer rules, owner windows, step timeouts and resource review periods

#### Scenario: A worker disappears with a live claim
- **WHEN** a peer uses a shorter lease after restart
- **THEN** existing live claims SHALL retain their recorded expiry, and expired eligible work SHALL be reclaimable under the new duration
- **AND** stale completion or release SHALL NOT affect the replacement attempt
