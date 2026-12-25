# Observe durable workflow termination

## Why

A Durable start or control call can return while another activation advances the instance. Callers with a resultless workflow currently have to poll snapshots to know when it has finished. Four scheduling-sensitive assertions around [PR #143](https://github.com/dekrevedko/Workflow-orca/pull/143) exposed the difference between acknowledgement and completion.

## What Changes

- Add one passive `WaitForTerminalAsync(CancellationToken)` member on `WorkflowInstanceHandle`, inherited by resultful handles. Return a detached final snapshot for every terminal outcome.
- Use the Durable output wait's local hints and bounded authoritative rechecks for remote progress. Preserve the single execution owner, provider contracts and recovery rules.
- Clarify what start, cancellation and duplicate registration acknowledge. Keep exact wait registration checks separate from terminal observation.
- Repair the four tests using existing APIs independently of this proposal. The [contract packet](artifacts/contracts.md) is proposed only. Canonical synchronization and implementation remain separate gates.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `management-and-querying`: Adds terminal snapshot observation and its lifecycle guarantees.
- `developer-facing-surface`: Adds the public member and distinguishes the supported modes and operation results.

## Impact

Affects the OrcaCore handle contract, Durable adapter, facades, verification, samples and developer documentation. The shared base member is callable on Ephemeral handles with a defined unsupported result, symmetric with the existing mode-specific settlement wait. No additional dependency, public setting, reader role, migration, polling service, new subscription table or change to DAG waiting is proposed.
