## Why

The current DAG store already reduces ordered records and checks each proposed checkpoint. A lost checkpoint can still prevent a run from loading even when the entire history survives. Define which data can be reconstructed, which evidence must survive independently and how to recover without repeating a child action.

## What Changes

- Make the complete, validated run stream the source of DAG execution state. Keep the latest verified materialization on the normal read path.
- Provide deterministic verification from creation through a trusted head and a controlled offline rebuild of the run snapshot and derived node rows. Keep the existing version, fencing, receipts, cancellation decisions and delivery obligations intact.
- Require refusal on insufficient evidence and verification across provider tiers, including replay while a child is waiting and recovery after interrupted repair.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-persistence-and-outbox`: specify authoritative DAG execution history and protected projection repair.

## Impact

Based on [e3cbc598](https://github.com/dekrevedko/Workflow-orca/commit/e3cbc5980d5c5ed810179cfc6893f2f5dd58e233). Targets the existing DAG codec, reducer, private provider stores, certification and maintenance guidance. Preserve typed streams, the public API, accepted provider tiers and one current checkpoint. No replay of business delegates, distributed transaction, public repair endpoint, mandatory new service or event sourcing of ordinary workflow state.

The [proposed amendments](artifacts/contract.md) and [verification plan](artifacts/verification.md) were adopted in the [synchronized contract](../unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md). Implementation remains separate. This change can ship independently of [continuation scheduling](../unify-durable-continuation-scheduling/proposal.md).
