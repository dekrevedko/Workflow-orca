## Why

The existing TLA+ models cover wait ownership and durable continuation fencing. We need to learn which generated histories and controlled schedules add evidence against the compiled engines while the 1.0 release and DAG verification proceed independently.

## What Changes

- Add opt-in FsCheck histories and a Coyote compatibility experiment.
- Reuse checked-in TLC profiles and record their limits alongside the executable checks.
- Keep all pilot inputs out of release packaging and the default build.

## Capabilities

### New Capabilities

- `engine-verification-pilots` defines reproducible verification experiments.

### Modified Capabilities

None.

## Impact

Only local verification projects, documentation and this proposal change. No runtime, provider, public API, DAG, workflow or release gate changes.
