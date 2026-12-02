## Why

E06's current-source audit found that timer rollback can retain abandoned waits
and replay a completed step or merge. Resumed events also discard causation that
the shared canonical contract already requires. These seams need deterministic
qualification before the ephemeral verification area can close.

## What Changes

- Add explicit ephemeral continuation ownership requirements for precommit retry,
  irreversible progress, exact wait-timeout commitment and resumed metadata.
- Amend the selected signature matrix for a get-only nullable EventEnvelope cause;
  preserve the old internal constructor and qualify the exact package/API delta.
- Reproduce and repair justified defects, retain finite models and production
  controls, and obtain Astra 6.2 design and final evidence reviews.
- Preserve historical wait-pilot proof, bounds and inconclusive joint searches.

## Capabilities

### New Capabilities

- `ephemeral-continuation-ownership`: exact rollback and committed progress boundaries
  for ephemeral timer/wait continuation execution and resumed-event metadata.

### Modified Capabilities

None. Existing workflow-contracts metadata and structured execution requirements
remain authoritative; this change supplies explicit ephemeral boundary obligations.

## Impact

Shared EventEnvelope, ephemeral adapter/wait/timer ingress, current compiled tests,
selected signature matrix, exact API/package provenance and OpenSpec history guards.
No durable implementation, public ephemeral ingress, native-support claim or rollout
is included. Durable pending-resume metadata remains next-area audit work.
