## Why

Two workers can agree on a set of types but assign them to different input and state roles. The second worker can then misread committed state (#82, #124). Both engines need the same definition of compatible data.

## What Changes

- Generate a readable, versioned contract from the fixed codec. Check role, location and serialized shape separately from structural plan identity.
- Bind concrete event identities to wire shapes. Keep typed reads, dynamic waits and generated metadata deterministic.
- **BREAKING** Require an immutable catalog binding on each Durable store and a coordinated writer cutover. Keep Ephemeral local.
- Establish the contract consumed by `select-compatible-workflow-workers` and `support-typed-event-subscriptions`.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `workflow-contracts`: role and event schema identity in both modes.
- `durable-persistence-and-outbox`: atomic catalog admission and version-pinned reads.

## Impact

Compiler, codec metadata, both registries, public diagnostics, start/recovery paths, DAG bindings and all Durable adapters. No executable definitions in storage, automatic migrations or external schema registry.

See the [independent design review](../support-typed-event-subscriptions/artifacts/design-review.md) for the decision, dependencies and remaining verification.
