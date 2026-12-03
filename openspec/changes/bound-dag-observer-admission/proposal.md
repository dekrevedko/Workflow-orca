## Why

One stalled DAG run can have an unlimited number of live provider subscriptions. The existing
first-usable wake limits backlog per subscription, and PostgreSQL skips redundant updates. Both
providers still pay per-subscription work when an append generates its first addressed notices.

## What Changes

- Share concurrent waits for the same observed run version inside one host boot. Each caller
  retains its own cancellation and receives the committed result through the existing public facade.
- Bound a run to 64 live provider subscriptions across hosts. Existing live renewals continue at
  capacity. **BREAKING** A new public wait that cannot attach to a shared subscription can report
  typed capacity exhaustion and can be retried.
- Keep child observation making progress through a bounded internal recheck at capacity. Public
  terminal waits preserve notification-driven behavior.
- Keep expired or forensic subscription records out of ordinary relational append work. Bound
  maintenance scans and preserve poison evidence and live claims.
- Verify both providers and the in-memory implementation against the existing first-usable wake
  races and the new admission limit.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `management-and-querying`: Defines the capacity outcome for public DAG terminal waiting.
- `developer-facing-surface`: Keeps the public wait signature and specifies the additional outcome.
- `durable-runtime`: Defines the internal child-observation fallback at saturation.
- `durable-persistence-and-outbox`: Defines atomic admission, renewal and expiry maintenance.
- `quality-and-verification`: Adds executable admission, wake and measurement evidence.

## Impact

The change affects the DAG observer and its provider subscription port. It preserves durable
workflow output waiting, DAG mutation authority and SQL Server's experimental support tier.
It keeps the existing run transaction and addressed outbox model.
