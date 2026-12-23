# Optimize SQL Server workflow storage

## Why

The experimental provider now isolates keyed records, but a small Durable start still performs repeated reservations, activation checks and authority reads. The [measurements](artifacts/measurements.md) separate these costs from transport latency, synchronous commit acknowledgement and contention.

## What Changes

- Reduce client calls by combining admission with activation, then combining aggregate reservation with conditional initialization and a locked read. Evaluate reuse of locked authority separately.
- Evaluate selective work discovery and compact transport in isolated comparisons. Preserve the existing activation proof, durable commits, time budgets and record format.
- Require contention, recovery and end-to-end evidence before enabling any candidate. Retain the existing path for failed or inconclusive comparisons.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `quality-and-verification`: Require evidence specific to SQL Server before adopting a faster provider path.

## Impact

Only the SQL Server path, its SQL-specific helpers, real-store certification, qualification harness and operator guidance are in scope. Preserve the current schema and conversion protocol. No package, API, support-tier or configuration change is proposed. The [contract map](artifacts/contracts.md) prepares the verification amendment. Existing Durable and DAG behavior remains binding. Other providers own their own implementation choices. SQLite stays a [separate proposal](../add-sqlite-durable-provider/proposal.md).
