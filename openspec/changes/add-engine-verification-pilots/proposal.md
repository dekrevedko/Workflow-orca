## Why

The existing TLA+ models cover wait ownership and durable continuation fencing. We need to learn which generated histories and controlled schedules add evidence against the compiled engines while the 1.0 release and DAG verification proceed independently.

## What Changes

- Add opt-in FsCheck histories and a Coyote compatibility experiment.
- Reuse checked-in TLC profiles and record their limits alongside the executable checks.
- Keep all pilot inputs out of release packaging and the default build.

## Capabilities

### New Capabilities

- `engine-verification-pilots`: reproducible verification experiments.

### Modified Capabilities

None.

## Impact

Standalone test projects, a dedicated CI workflow and OpenSpec provenance records change. The shipping solution, runtime, providers, public API, DAG implementation and release gates remain unchanged.
