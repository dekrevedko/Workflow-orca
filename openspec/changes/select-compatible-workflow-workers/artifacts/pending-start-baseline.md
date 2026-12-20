# Pending start before capability filtering

On a fresh PostgreSQL 17 schema with the new contract catalog, run two hosts and stop one. Register only version 1 of an integer workflow on the remaining host and explicitly install a payloadless invoice reader. Submit an invoice using StartOrDeliver with version 2 of the same definition ID, a fresh key and input 100. Read the provider start intent by key immediately after acceptance.

The worker returned Accepted, but the intent was already Poisoned. The mixed-version branch in DurableWorkflowRuntime treated a locally known definition ID with an absent requested version as permanently unresolvable. The corrected behavior must leave that intent Pending for a version 2 worker. A corrupt intent and an input mismatch on an exact worker remain separate cases.

## Mixed-version handoff

A standalone .NET driver launched three fresh processes in sequence against one PostgreSQL 17 container. All three registered the same explicitly mapped invoice signal. Each worker installed one workflow version only. They submitted the same payment ID, correlation, occurrence, invoice input 125 and version 2 start key and allowed background polling.

| Worker | Ingress receipt | Intent | Observation |
| --- | --- | --- | --- |
| v1 first | Accepted | Pending | No instance, no poison |
| v2 replacement | Duplicate | Materialized | Exactly one started fact, one wait match and one completion, output 125 |
| v1 replacement | Duplicate | Materialized | Same durable instance as v2 |

This measures restart and redelivery across actual processes. Concurrent claim contention is exercised separately by provider tests. No version heartbeat or live v2 registration was present at the first acceptance.

## Authority inventory

| Work | Selection and recheck |
| --- | --- |
| Inline start or pending StartOrDeliver | Exact installed ID/version and verified input before materialization. No local version leaves the intent pending. |
| Continuation, retry, recovery | Latest activation, partition, exact plan, manifest and every live dynamic reader before claim. Verify catalog and grant again on drive. |
| Signal, typed match, route handoff | A callback with a trusted reader may validate wait evidence and move bytes without execution. An application resume still needs its exact executor and nominal readers. |
| Authored external publication | Select the captured wire writer before claiming. Verify the index and descriptor again before dispatch. Dispatcher-only registration confers no mapping. |
| Deadline, cancellation, stale activity, cleanup | Control evidence survives missing application code. Reservation and protected-step disposition use their own evidence. |
| Internal lifecycle, DAG, timers, maintenance | Retain the existing kind, recipient, timer or maintenance authority, independent of workflow application dispatch. A DAG child still needs its exact binding to start. |
| Ephemeral | Local registration and exact typed readiness, serialized owner admission, no provider takeover. |

Backlog observations distinguish local eligibility from global availability. Aggregate probes report count and oldest age by fixed lane and reason. Bounded detail groups expose version keys separately. No business data is exported.
