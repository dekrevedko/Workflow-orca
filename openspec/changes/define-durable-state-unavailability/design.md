## Context

The durable lifecycle can accept a start without committing root state. A later host can finish initialization, or the instance can terminate first. The current facade uses one checkpoint helper for state, output and snapshot reads. Its generic exception covers both an absent checkpoint and an unexpected format.

## Goals / Non-Goals

**Goals**

- Give callers a typed outcome for an existing durable instance whose state read observed an absent checkpoint.
- Preserve the difference between absence, a missing instance, a type mismatch and a storage or decoding failure.

**Non-Goals**

- Snapshot and output error changes, provider contract changes, and lifecycle changes.

## Decisions

The state query validates the requested type before doing I/O. If the checkpoint read finds a record, it follows the existing content-type check and detached decode. When the checkpoint is absent, one projection read classifies the instance as existing or missing. A successful state read requires only the checkpoint read.

`WorkflowStateUnavailableException` follows the existing OrcaCore exception family. It has an internal constructor, stable code and public `InstanceId`. The separate snapshot operation reports lifecycle status. State reads alone use this exception.

The checkpoint read is the observation that determines state availability. A concurrent first checkpoint can become available before the projection read returns. In that ordering the original query reports the absence it observed, and a later query can read the committed state. Keeping lifecycle status out of the exception avoids combining snapshots from different instants.

## Risks / Trade-offs

The absent-checkpoint path gains one provider read. A concurrent purge can make that existence read report the instance missing. Provider failures and cancellation remain observable. Tests exercise failed initialization, a deadline before state, a first checkpoint committed between reads, a wrong requested type, a purged instance, and an incompatible checkpoint.
