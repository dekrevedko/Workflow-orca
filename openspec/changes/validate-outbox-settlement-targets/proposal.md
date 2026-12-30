## Why

A valid outbox claim can be marked with an undefined enum value. All three providers accepted `999` and `-1` on ordinary records, returned the same values on read and left the rows outside normal claim selection. On the same records a caller can mark `Claimed` successfully and then settle the same attempt again, or request `Pending` to make it immediately claimable. Providers disagree on untyped workflow events. See the [reproduction and results](artifacts/investigation.md).

A worker should be able to report an outcome without being able to assign an arbitrary storage state. This gap is in the provider port. The built-in pumps already request the three legitimate outcomes.

## What Changes

- **Breaking behavioral correction for direct store callers.** Accept only `Dispatched`, `Retryable` and `Poisoned` as requested `MarkAsync` targets on every kind. Reject all others with `false` for a live, authorized claim. Keep direct generation-zero requests, supplied incarnation checks, redrive grants, stale-handle, cancellation and expiry behavior.
- Keep `ReleaseAsync` for relinquishing a claim without recording a dispatch failure. Preserve retry limits, poison details, typed send evidence, internal routing, successor wakes and transactional checks.
- Identify previously stored undefined states without silently interpreting them as delivery, failure or permission to resend. Block archive and purge of affected instances. Retain the affected expired observer and its notices during unsubscribe and pruning while permitting unrelated cleanup. Provide a read-only inventory for operators.
- Require independent provider cases for the full target matrix, including user-defined kinds, and evidence at settlement and after reopen.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-persistence-and-outbox`: Define the closed settlement target set and preservation of invalid historical records.
- `quality-and-verification`: Require cross-provider settlement and recovery evidence.

## Impact

The implementation will touch the provider-facing outbox store contract, shared provider rules, InMemory, PostgreSQL and SQL Server settlement, instance maintenance, addressed DAG observer pruning, the reusable test store, provider certification and operator documentation. No public API, enum renumbering, schema migration, automatic redrive, new dependency or generic state machine is required. Keep the change independent of lease confirmation, Stage 2 resource admission and the later lifecycle refactor. See [proposed canonical amendments](artifacts/contracts.md).
