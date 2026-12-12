## Why

The existing Lean proofs establish properties of modeled transitions. Synthetic histories alone cannot tell us whether a running scheduler, store or restarted database produced those transitions. Capture actual execution and test the verification tools against deliberately incorrect behavior.

## What Changes

- Record and adjudicate two independent reviews of the existing evidence.
- Check real committed DAG prefixes against Lean. Generate shrinking stateful tests and exercise bounded concurrent histories.
- Restart disposable relational databases and check retained DAG state and receipt replay.
- Automate mutation testing with a reproducible report and failure controls.

## Capabilities

### New Capabilities

- `dag-production-verification` covers trace refinement, generated commands, restart and concurrency evidence, and mutation sensitivity.

### Modified Capabilities

None.

## Impact

Verification projects, provider tests and CI gain additional checks. No new production dependency, schema, public API or runtime tracing is required.
