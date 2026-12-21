## Context

The [proposal](proposal.md) narrows event sourcing to the decisions of one DAG run. Ephemeral work stays local. A Durable instance executes on a single active worker and may resume elsewhere. A DAG schedules distinct Durable children that may progress concurrently. One short provider-fenced mutation turn serializes each change to the run. There is no permanent run leader.

[Append](../../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunStoreRules.cs) already reduces compact records and checks the supplied checkpoint before saving a mutation. [SQL reads](../../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.cs) currently depend on the current payload. The [prototype results](artifacts/verification.md) support recovery from the existing stream when the trusted head survives. Duplicating the stream in another event store would create a second commit boundary.

## Goals / Non-Goals

Make the retained history authoritative for reconstructing the run's execution state. Keep the ordinary validated checkpoint read efficient. Provide an internal verifier and narrowly scoped offline repair for a damaged projection. Keep a single existing full checkpoint per run. Preserve the current creation record and compact subsequent mutations.

No ordinary Durable envelope journal, hot-path full replay, business event sourcing requirement, new public repair API, cluster protocol, periodic snapshot table or automatic repair. Child histories remain independent. The change cannot recover a lost database or guarantee that external work has stopped.

## Decisions

### 1. Draw the recovery boundary at one run

| Evidence | Role in verification and repair |
|---|---|
| Retained creation plus every ordered typed mutation | Sole input to the execution-state fold |
| Trusted store identity, run ID, head version, checkpoint digest, creation/start binding, immutable graph/input and operation receipts | Independent checks on completeness and identity. Missing or conflicting anchors block repair |
| Current checkpoint payload and derived node rows | Compare to replay. These are the only replaceable fields |
| Run state, definition identity, creation sequence, timestamps used for scheduling, progress and discovery | Verify derivable values at provider precision and preserve them. A mismatch requires separate investigation |
| Fences, owner/request queue, observer cursors, clocks, child streams, delivery dispositions, cleanup and protected evidence | Independent operational state. Preserve in full. Replay cannot prove absence of a past side effect or regenerate delivery rows |

For SQL the head lives in the surviving run row. The saved digest is trusted only when the row and store provenance are independently known intact. Checksum equality is an integrity check against accidental drift. It cannot detect coordinated replacement of history and anchors. For InMemory use the retained run record list, intact head metadata and digest under the store gate, with no recovery promise after process loss. If a provider cannot establish the independent anchor, stop at diagnostics. Never infer the head from the largest surviving event or the bytes being repaired.

### 2. Reuse the append reducer

1. Capture a stable read of the typed stream, immutable identities and head. Reject a workflow-kind stream, absent head, nonpositive version or inconsistent metadata. Iterate by version in bounded pages through that version. A concurrent change invalidates the report unless the read is an isolated view of the pinned version.
2. Require one creation at version one and a gap-free sequence ending at the pinned version. Check indexed kind, format, checksum where stored, canonical bytes, run ID, operation ID, version, timestamp invariants and binding. Use [DagRunStateReducer.Apply](../../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs) and the existing codec. Validate grouped operations against retained receipt coordinates including the group's last version. Multiple records may share an operation. Preserve original fingerprints since replay alone cannot reconstruct all original outbox intents.
3. Enforce the same final closure rules as append at each operation boundary. Verify terminal state, joins, dependency blocking, cancellation, integrity faults and reconciliation. Derive node rows with the same mapping as persistence. Preserve present-null bytes separately from an absent value. Check the checkpoint frame and digest before comparing to the suspect materialization.
4. Report verified, projection mismatch, unverifiable history or conflicting operational evidence. Record a reason, run coordinate and first failing version when known without logging values. An intact checkpoint cannot mask a missing tail. Unknown formats, history past the locked head or a retention gap cannot be silently skipped.

Run verification offline first. Keep the normal read failure behavior on a corrupt checkpoint. Never call mapping delegates, deserialize application values through user code, evaluate a definition or execute child work to discover historical facts.

### 3. Repair in a separate explicit maintenance operation

For each relational provider supply an opt-in, non-shipping maintenance executable built from the provider project with a conditional internal entry point. Its documented dry-run and explicit apply commands operate against an isolated store outside any test runner. Reuse the same private store implementation and codec boundary in certification. Keep production builds, package exports, friend list and application handles unchanged.

For [InMemory](../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.Dag.cs) use an opt-in development and certification harness compiled inside the provider in a non-shipping build. It creates and retains the same live store through verification and apply. No other process can attach. Before fault injection capture a separate immutable, deep copy of known-good anchors and operational evidence under the store gate. This copy serves as the protected backup for that exercise. Never use its snapshot as the replay input. Without that prior independent image refuse repair. Under the same gate compare the live record list, receipts, snapshot header and operational fields to the trusted evidence. Rebuild `Snapshot.Nodes` and `Checkpoint` together in a detached candidate and atomically swap the run entry only after validation. Preserve non-node snapshot fields, retained records, leases, evidence, observers and outbox contents. Process loss ends the exercise. Verification and repair take an exact store/run coordinate. No arbitrary replacement payload is accepted.

Require an isolated store with all writers and delivery workers quiesced, a protected backup and operator confirmation of the fault boundary. Use existing provider locks and transaction isolation to exclude mutation and retention during the final comparison. An expired lease alone never establishes quiescence. Refuse a live grant, an unverifiable backup or evidence that the damage extends beyond the two reconstructible projections. Use a single store gate for InMemory and one atomic replacement under that gate. For PostgreSQL and SQL Server serialize on the surviving run head and protect the relevant rows and key ranges, including absent node keys, for the full final check and write.

In dry-run mode return only a checked plan identity. Apply pins the same incarnation, run, version, digest, immutable bindings, history identity and observed projection state. Recheck the fold and evidence under exclusion, including the original rows or absence and pending duties. Do not assume one outstanding notice per historical event. An acknowledged delivery may have been retired. Require independent evidence of intact operational data from the backup and normal provider consistency checks. Refuse unresolved ambiguity.

Build replacement values through the existing canonical serializer and node mapping. Update only the checkpoint payload and the exact derived node set, represented by node rows in SQL and the snapshot node collection in InMemory. Enforce cross-run uniqueness and read back both projections before commit. Never call normal append or the routine that stages notifications. On conflict, timeout or validation failure roll back the entire attempt. Respect existing lock and transaction limits. Large runs that cannot be rechecked within those limits remain diagnostic only. A repeated request finding the target projection already correct verifies the same anchors and returns unchanged. A different stale plan fails.

### 4. Resume using existing execution authority

After post-repair verification, release exclusion and resume normal workers. Ready notices remain hints. Discovery and the existing child start, join and cancel handlers reconcile independent streams. An authorized child may have only a pending start intent. A completed child may await its join. Validate those states against their actual obligations before deciding evidence is missing. Keep the original operation receipt for retries and require a fresh valid fence for every new mutation. Keep terminal runs terminal and retain cancellation and quarantine decisions. Leave #77 evidence rules unchanged.

## Risks / Trade-offs

- Checkpoint loss together with head digest loss leaves no trusted repair baseline. Use whole-store recovery and the established restore fencing procedure.
- Retention limits the verified window. Preserve a complete creation-to-head run stream while a run is retained for replay. Respect existing permitted whole-run purge. Never advertise repair for a truncated or purged run.
- Offline verification takes time proportional to history plus reducer cost. Measure memory, lock duration and the largest supported isolated repair. Avoid indefinite retries.
- Projection rebuilding might accidentally duplicate outbox work. Verify before/after evidence inventories and inject interrupted commits on both SQL providers.

## Migration Plan

Review the [proposed contract](artifacts/contract.md) and [delta](specs/durable-persistence-and-outbox/spec.md) before adoption. Prove read-only parity on existing v1 histories first. Introduce explicit offline repair only after evidence checks pass. No format or schema change is planned. Disabling the maintenance tool leaves the current runtime readable. If an applied rebuild cannot be verified, keep hosts stopped and use the protected backup with restore isolation.

## Open Questions

Determine the practical maximum verifiable run under existing provider budgets from measurements. This does not permit weakening exclusion, extending leases or publishing partial projections.
