## Why

A free worker can spend its turn loading a workflow whose next step will immediately park behind a saturated resource. Ready work for an unrelated service should get that opportunity when the scheduler already has enough information to predict the blockage.

## What Changes

- **Deferred optimization.** Use bounded estimates of the next runnable step's needs before dispatching eligible work. Prefer work likely to run while retaining fair service for unknown and delayed candidates.
- Allow an accepted workflow to wait before its first business visit. Preserve start identity, durable acceptance, existing scheduling budgets and authoritative step admission.
- Measure useful starts, worker occupancy, tail latency, provider cost and starvation against [v1 parking and wake-up](../add-shared-execution-resource-limits/proposal.md). Retain a switch to the baseline.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-runtime`: advisory resource-aware selection with bounded lookahead, fairness and safe fallback.

## Impact

Future Durable start, continuation, recovery and DAG-child selection paths. No changes to author APIs, quota ownership, workflow ordering guarantees or resource enforcement. Independent of [managed integration](../add-managed-resource-integration/proposal.md). V1 already releases worker visits on denied admission.
