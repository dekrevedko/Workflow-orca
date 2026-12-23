## ADDED Requirements

### Requirement: Ordinary execution policies ship with evidence for every supported scope
Release qualification SHALL include consumer-built examples for each built-in policy and an advanced implementation, contract and fault tests, stock protected controls, bounded diagnostics and provider-specific endurance results. Evidence SHALL distinguish physical overlap, valid grants, executions, SQL effects, start charges, waiting and recovery. The support matrix SHALL exclude unqualified combinations.

#### Scenario: Reconcile an overloaded dependency
- **WHEN** a sample runs a 10,000-job backlog, class contention or shared and per-lane quotas
- **THEN** it verifies its advertised boundaries, reconciles downstream outcomes and drains all recoverable waits and grants with no hidden policy bypass

#### Scenario: Compare ordinary and protected recovery
- **WHEN** the two-host invoice and three-host failed-posting workloads are replayed
- **THEN** expected receipts, balances, retry identities and final capacity are checked separately for each contract
- **AND** ordinary success cannot change #77 status, remove protected assertions or stand in for trusted evidence

#### Scenario: Protected rollback remains uncertain
- **WHEN** two hosts retry without trusted proof and a successor needs the same two tickets
- **THEN** the mandatory negative control verifies quarantine of both original tickets, no successor entry, independent settlement, exact peer confirmation, idempotent repeat and complete drain
- **AND** the unattended reader, verified-stop, historical raw and ordinary workloads have separate results. Neither ordinary expiry nor successful retry supplies protected evidence

#### Scenario: Cancellation while waiting and after replacement
- **WHEN** a restart exposes an accepted cancellation before terminal publication
- **THEN** verify terminal cancellation within the existing bound, one request and one terminal event, preserved work counts and no orphaned ordinary wait or duplicate charge

#### Scenario: Provider release decision
- **WHEN** a provider is proposed for a support tier
- **THEN** the exact packages have reproducible atomicity, failure-injection, cancellation, fairness, clock, shutdown, overhead and endurance evidence for that tier
- **AND** test-only shared memory and exploratory PostgreSQL results cannot qualify SQL Server
