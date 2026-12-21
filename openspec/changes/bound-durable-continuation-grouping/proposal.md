## Why

Immediate worker refill keeps an eligible retry moving while another workflow is blocked. But limiting the number of leased rows to the number of free workers splits signals for one instance across repeated visits, including costly visits after completion. The [measurements](artifacts/verification.md) justify testing a bounded alternative.

## What Changes

- Reserve one execution slot per admitted instance and separately bound extra records for that instance across the pump. Give eligible peers a first turn before adding records. Keep immediate refill, independent recovery, single-owner checks and per-attempt settlement.
- Require equivalent grouped selection in PostgreSQL, SQL Server and the InMemory Durable provider. Keep a conservative path through an older or wrapped store. Preserve ordinary outbox contracts and mixed-host operation with verified storage and claim compatibility.
- Expose validated, frozen limits on `DurableEngineHostOptions`. Document the defaults, interactions, single-record mode and rollout in the [configuration guide](artifacts/configuration.md).
- Qualify correctness before performance. Compare statement counts, host CPU, lease exposure and tail latency separately on each provider where meaningful.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-runtime`: bound reservations, reuse one visit and settle individual deliveries.
- `durable-persistence-and-outbox`: claim eligible records in fair, exclusive groups under explicit budgets.
- `developer-facing-surface`: configure the host through typed, immutable-at-registration options.

## Impact

Based on [ca774fa7](https://github.com/dekrevedko/Workflow-orca/commit/ca774fa7a6c8600d2fe2f9890a0cef9812247066). Affects Durable hosting, the continuation pump, internal provider coordination, all three providers, certification, public API baselines, samples and operational guidance. No new public provider port, store migration, delivery format, broker or change to Ephemeral, DAG orchestration or external event semantics.

The [adopted amendments](artifacts/contract.md) refine the [previous scheduling decision](../unify-durable-continuation-scheduling/design.md) for explicitly negotiated claims. See the [joint synchronization record](../configure-durable-host-policies/artifacts/sync-openspec-provenance-2026-12-21.md). Runtime implementation and qualification are separate.
