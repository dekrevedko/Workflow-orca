## Why

The DAG reducer can read a second empty cancellation barrier even when the host would return AlreadyRequested. We need to specify which records may be written today while preserving replay of existing streams, and verify how scheduling, joins, leases and recovery work together.

## What Changes

- Limit fresh cancellation appends to running DAGs. Preserve identical receipt retries, conflicting-operation rejection, public outcomes and historical reads.
- Connect the Lean models in an executable transition system with proofs over finite histories.
- Link requirements to implementation, checked theorems and executable tests in a CI-validated evidence map.

## Capabilities

### New Capabilities

- `dag-execution-verification` covers composition of execution rules and traceability of verification evidence.

### Modified Capabilities

- `durable-persistence-and-outbox` gains a write-time DAG cancellation constraint and an explicit compatibility rule.

## Impact

The shared DAG append path for the in-memory, PostgreSQL and SQL Server providers changes. A direct malformed fresh write that formerly passed can fail. There is no wire, schema, SDK or public host change. Verification uses the existing Lean project and .NET test infrastructure.

## Extended verification scope

Add a bounded TLA+ exploration of ownership races, interruption and recovery. Run reproducible property comparisons with minimized failure reports in CI.
