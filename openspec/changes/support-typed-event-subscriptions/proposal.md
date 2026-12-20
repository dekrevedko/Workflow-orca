## Why

An invoice reply requires one payee (#84, #85) while several parked jobs may need the same recall (#120). Separating shared interest from waiting allows both guarantees with exact payload types.

## What Changes

- Declare shared typed subscriptions at initialization, consume them in explicit waits, and freeze concrete membership per definition version.
- Preserve exclusive replies and early delivery. Support one acceptance that routes a reply and independent observer copies.
- **BREAKING** Extend the closed route union, authoring declarations, durable inbox and checkpoint format. Use `version-workflow-and-event-contracts` and `select-compatible-workflow-workers`.
- Preserve local-only Ephemeral semantics and Durable transport independence. Exclude glob filters, implicit handler execution and replay of historical traffic.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `event-routing-and-waits`: separate exclusive and shared matching and consumption.
- `workflow-authoring`: typed declaration, static family and wait placement.
- `workflow-contracts`: routing intent and typed payload recovery.
- `durable-runtime`: acceptance, snapshot and delivery across owners.
- `management-and-querying`: one coherent family wait snapshot.

## Impact

Both engines, contract metadata, C# authoring, wait projections, providers, broker adapters, generated metadata and qualification. Existing exact descriptor calls retain their meaning.

See the [independent design review](artifacts/design-review.md) for the decision, dependencies and remaining verification.
