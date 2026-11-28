## Context

E06 follows reviewed E00–E05 on a dedicated verification branch. Existing tests
require automatic retry of a Delay continuation that throws before committing
business progress. Current source rewinds its graph even after a completed step
or merge, and can leave records created by the discarded graph. Structured timeout
failure has a separate irreversible event-arm cut. The canonical shared metadata
requirement also exceeds the approved EventEnvelope signature.

## Goals / Non-Goals

**Goals:** preserve exact records and committed results, qualify every repaired cut,
and explicitly amend the metadata signature with independent review and exact API
and package-source evidence.

**Non-Goals:** durable implementation, public ephemeral event ingress, a new native
support claim, global ingress identity or an unbounded refinement proof.

## Decisions

Use the detailed [E06 runtime/model design](../../../verification/tla/ephemeral-coverage/E06-wait-timer-test-design.md)
as the executable schedule and source-cut record. Preserve retry before irrevocable
progress. A lane-owned progress stamp prevents graph rewind after admitted attempt,
child fact, merge, event or timeout progress. Remove only exact speculative wait/timer
records on an eligible rewind, retaining pre-existing owners and E04 off-lane ownership.
Mark the exact structured timeout record committed and release it once in finally.
Keep lower-level precommit callback rollback; generic blanket terminalization would
break existing automatic retry, while restoring every dictionary would replay data.

Keep the existing five-argument internal EventEnvelope constructor and add a nullable
cause-carrying internal overload plus one public get-only property. Runtime event
ingress remains internal in ephemeral mode. Current durable friends retain their
existing null behavior and are separately recorded as next-area audit work.

For internal engine/friend manual timer dispatch, retain caller cancellation before its lane delegate
starts. Detach an accepted callback from local observer cancellation, retaining instance
and host cancellation. Discharge the exact successfully fired timer before a cancellable
post-callback observation; on interruption release only unprocessed batch claims.
Two same-time due timers supply both pre-delegate and post-entry controls.

## Risks / Trade-offs

Progress-stamp omissions could allow replay -> enumerate every irreversible cut and
challenge step, merge, event and timeout layouts independently. Cleanup by key could
delete another owner -> compare exact record references and retain competing-owner tests.
Signature drift could silently change package closure -> amend the matrix first, capture
all 12 candidates, review the precise public/originating-source deltas and preserve history.
Literal observer model results are historical -> retain exact pins and current correspondence
without relabeling the original joint searches as completed.

## Migration Plan

Local implementation follows the approved amendment, canonical/numbered requirements
and acceptance records, deterministic red evidence, source repair and frozen regression
evidence. Checkpoint and commit each coherent reviewed E06 slice; do not publish or merge.

## Open Questions

No source implementation is permitted until Astra approves the complete detailed test
design, signature amendment and exact progress/cancellation cuts. Any later refinement
must retain its prior approval and record a supplemental review before dependent code.
