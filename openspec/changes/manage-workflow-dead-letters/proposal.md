## Why

After Durable acknowledges an event, a broker retry cannot repair one failed recipient. A poisoned publication can also block maintenance indefinitely. Operators need a safe way to inspect and settle these records without repeating successful deliveries.

## What Changes

- Require stable delivery identities and retained evidence when implementing [typed subscriptions](../support-typed-event-subscriptions/design.md). Add operator actions after the contract, worker selection and subscription changes.
- Give each failed inbound delivery or external workflow publication an independently queryable disposition. Keep missing capabilities and unmatched waits pending.
- Allow authorized, audited resolution or redelivery of one unchanged eligible obligation. Protect successful recipients, prior acknowledgement, workflow cancellation and dispatch identity.
- **BREAKING** Extend the Durable provider format and certification requirements. Ephemeral retains only local failure diagnostics and its existing bounded receipt lifetime.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `event-routing-and-waits`: distinguish delivery failures from deferred work and preserve the broker boundary.
- `durable-runtime`: persist a bounded failure budget for external publications across restart.
- `durable-persistence-and-outbox`: isolate recovery, preserve original recipient and publication identity and prevent premature cleanup.
- `management-and-querying`: provide restricted diagnostics, redelivery, resolution and audit.

## Impact

Affects advanced operator tooling, Durable driver and event pumps, InMemory, PostgreSQL and SQL Server stores, provider certification and operational documentation. The application handle, broker adapter and workflow authoring APIs remain unchanged. Requires no external queue or service.

See the [independent design review](artifacts/design-review.md) for the amendments and verification boundaries.
