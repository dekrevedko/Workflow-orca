## Why

A durable start can bind an instance that fails or times out before its first state checkpoint. A correct state query then throws a generic exception, so callers cannot distinguish this outcome from a checkpoint read failure.

## What Changes

- Expose `WorkflowStateUnavailableException` with the stable code `WF-STATE-UNAVAILABLE` and the instance identity. A correct-type durable state query uses it when the checkpoint read finds no state and the instance still exists.
- Keep type validation first. Report an absent instance through `WorkflowInstanceNotFoundException` and propagate provider and checkpoint integrity failures.
- **BREAKING:** A caller catching `InvalidOperationException` for an existing durable instance without state should catch `WorkflowStateUnavailableException`. Use `GetSnapshotAsync` to inspect lifecycle information independently.

## Capabilities

### New Capabilities

### Modified Capabilities

- `management-and-querying`: Defines durable state-read absence.

## Impact

The change affects the primary OrcaCore exception catalog, the durable facade, and the management and acceptance declarations. It uses the existing provider reads and workflow lifecycle.
