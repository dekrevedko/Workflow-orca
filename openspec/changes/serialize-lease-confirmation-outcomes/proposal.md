## Why

A trusted stop confirmation can durably release capacity and still report failure. A worker holding the workflow grant can prevent the confirming call from updating the checkpoint even though the provider has already accepted the release. We reproduced this on InMemory, PostgreSQL and SQL Server.

## What Changes

- Make the committed confirmation receipt authoritative for the caller's result. Preserve the existing identity and conflict precedence, including safe replay after a lost response.
- Separate the owner-fenced workflow update from the provider release. Retain crash recovery through the existing pending confirmation and exact grant evidence.
- Use one small, typed decision for release evidence and pending repair. Keep I/O and concurrency checks in the transactions that own them. Evaluate the [state machine comparison](artifacts/transition-model.md) before adding any dependency.
- Require owner contention, restart, incorrect evidence and duplicate confirmation tests across all three providers.
- Keep the four integration setup fixes independent. The pre-release checkpoint race belongs to the [Stage 2 integration plan](artifacts/investigation.md).

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `management-and-querying`: Define the caller-visible outcome when confirmation succeeds before workflow reconciliation.
- `durable-persistence-and-outbox`: Define the durable evidence, owner handoff and recovery obligations for that interval.

## Impact

The affected code is the Durable lease recovery service, execution owner and command result path, and the shared confirmation protocol in all three providers. Preserve the public API, database layouts, current workflow data, recovery guarantees, host options and provider lock order. Ephemeral and DAG contracts stay unchanged.

The [canonical amendments](artifacts/contracts.md) are proposals. Independent design review, canonical adoption and runtime implementation are separate checkpoints.
