## Why

A long-running workflow can leave other workers idle while a timed retry expires in [#76](https://github.com/dekrevedko/Workflow-orca/issues/76). The ordinary continuation pump and expired-owner recovery also interpret a committed admission differently. The existing single-owner contract prevents competing commits but does not guarantee prompt service when capacity is available.

## What Changes

- Keep Ephemeral execution process-local. Give Durable one active owner per instance, with local cooperative branches and takeover by a compatible worker. Use DAG children for independently scheduled work across hosts.
- Apply one bounded decision policy to ordinary advancement and recovery. Preserve locality when work is eligible, with fresh validation at each segment and a durable path when the host yields.
- Refill available continuation workers independently of unrelated completions. Preserve claim cleanup, failure backoff, fairness, control service and shutdown bounds.
- Use coalesced local notifications to wake durable discovery after commit. Keep periodic claims and recovery sufficient by themselves.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-runtime`: specify bounded local progress, fair capacity reuse and optional wake-ups.

## Impact

Based on [e3cbc598](https://github.com/dekrevedko/Workflow-orca/commit/e3cbc5980d5c5ed810179cfc6893f2f5dd58e233). Affects the Durable driver, Durable hosting, test fixtures and operational guidance. Preserves existing providers, application APIs, store formats and placement rules. No cluster membership, external broker, private worker queue per workflow, new author setting or change to protected-effect evidence.

The [proposed amendments](artifacts/contract.md) and [verification plan](artifacts/verification.md) were adopted in the [synchronized contract](../unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md). Implementation remains separate. The [DAG replay proposal](../rebuild-dag-run-projections/proposal.md) can ship independently. Keep [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) separate.
