## Why

A callback can already be queued when a one-shot timer is disposed. Existing tests exercise slow reads and local hints but do not deliver a stale callback during the next wait.

## What Changes

Add a deterministic delayed-callback case to the existing output observation fixture. Prove both isolation and continued progress under the current wait contract.

## Capabilities

### New Capabilities

- `durable-output-timer-verification`: Regression coverage for callbacks from a completed observation round.

### Modified Capabilities

None.

## Impact

Test-only work in `DurableOutputObservationTests`. Keep the runtime, read interval and public surface unchanged. Record a separate defect if the regression fails.
