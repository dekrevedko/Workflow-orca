# Optimize PostgreSQL workflow storage

## Why

The production provider issues many separate commands for a small Durable decision. Queue cost changes sharply with stream distribution. The [measurements](artifacts/measurements.md) justify testing native PostgreSQL execution and query plans independently of any SQL Server work.

## What Changes

- Compare the current implementation with bounded native batches and conditional PostgreSQL statements for start and fenced append on existing tables.
- Evaluate indexed discovery of distinct eligible continuation heads under the existing selector protocol. Preserve fresh time checks, individual leases, extras and recovery.
- Require matched evidence across payloads, client placement, plan reuse and queue distributions before enabling an optimization. Keep the current path when a candidate fails.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `quality-and-verification`: Require evidence specific to PostgreSQL before adopting a faster provider path.

## Impact

The PostgreSQL provider, its real-storage certification, qualification harness and operator guidance are in scope. No DDL, API, protocol, transaction guarantee, support-tier or configuration change is proposed. The [contract map](artifacts/contracts.md) prepares the verification amendment. Existing Durable and DAG behavior remains binding. Other providers own their own implementation choices. SQLite stays a [separate proposal](../add-sqlite-durable-provider/proposal.md).
