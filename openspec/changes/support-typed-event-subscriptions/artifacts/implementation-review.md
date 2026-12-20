# Typed event subscriptions

## Implementation and test map

The implementation follows the catalog and capability commits 4a312ed5 and 61d669a4. EV-010/011 and EV-070–072, MG-080, DR-081, DU-082 and the selected-mode surface in document 17 govern the new route. The fourth change adds administration over these identities. Do not enable a mixed writer fleet or assume that these new delivery records alone provide operator repair.

| Coverage | Evidence |
|---|---|
| AC-660 and AC-661 | TypedSubscriptionCertification runs unchanged on all three providers. Four parked workflows consume a payment while a fifth, started later, stays parked. An invoice claims its own early reply. Original and changed duplicates, an empty audience and a second concrete type exercise identity and routing. WaitOwnershipTests retain #84, #85 and both #120 cases. |
| AC-662 | [Authoring and recovery](typed-authoring.md) covers membership checks, negative consumers, generated metadata, selector failure, interrupted and committed Init, replacement, rollover, timeout and one-step consumption. InMemoryDagTypedSubscriptionTests replaces a host with a parked DAG child and checks one selection, match, join and output. [Local routing](ephemeral.md) covers the bounded receipt window, shutdown, backpressure and contention. |
| AC-663 | SnapshotConsistencyTests and the parked-to-applied checks exercise #129. A shared wait reports its family and optional correlation. Durable worker gauges use the subscription lane with local eligibility, count and oldest acceptance. Series do not carry event or instance IDs. |
| AC-664 | SubscriptionRebusTests uses RabbitMQ 4 and a test-only Rebus handler. It fails the first acknowledgement after acceptance, verifies Duplicate on transport redelivery and posts one business receipt even on a new event ID. WorkflowEventDispatcherTests exercise an older writer. The product package feed has no broker dependency. |

## Independent implementation reviews

One reviewer followed both interpreters and the event surface. The other followed provider writes and recovery. Both rechecked the corrected source. Their reviews were read-only. Test results are recorded separately.

- The match fact and checkpoint now retain the selected concrete contract, nominal binding and schema. Recovery checks the declaration against the plan, validates the retained selection and refuses contradictory evidence. The callback-only proof includes the resolved correlation and complete member set.
- Projection reads exclude shared waits from ordinary queries. A stale direct projection delegates identity arbitration to the transaction. Hidden fanout receipts cannot acquire a new target, take a failure or act as a delivery. PostgreSQL routes combined acceptance through the audience transaction even on the general provider entry point.
- The oldest selected delivery keeps its retry deadline when a later event wakes the pump. Ordinary fanout stops charging shared capacity after Init. Separate readers get detached payloads, selected members and history. Start failure updates retain each sibling's own revision and timing.

## Local qualification

Release on Windows x64 with SDK 10.0.403. Both engines passed (Durable 387, Ephemeral 739). Thirty-six package, API, facade and scheduler guards passed against the locally rebuilt 12-package feed. The JIT, trimmed and Native AOT probes each parked, delivered and cleared two concrete members. The Native AOT probe covers the generated Ephemeral consumer. It does not qualify an entire Durable deployment.

[PostgreSQL](pg-subscriptions.md) documents independent transactions and schema-lock costs. InMemory accepted 1,024 targets plus a duplicate in 13.97 ms in one local sample. SQL Server used its state engine to populate a synthetic prefix, then a real SQL Server 2022 document and two independent connections for the limit, rollback, poison, duplicate and delivery checks. The SQL acceptance and racing duplicate took 8.71 s and the subsequent 1,024-target read took 5.20 s. These are individual observations under concurrent load. The SQL document is expensive at high fanout. Do not infer a throughput guarantee.

For the cutover rehearsal, use an empty application store, apply the provider schema, install the verified catalog, interrupt initialization, replace the host, replay the original identity and check the retained copies. PostgreSQL initialization fault tests cover incompatible journals and concurrent startup. The recovery fixtures replace hosts in the same process. Separate SQL Server DAG tests kill and restart worker processes. These checks do not migrate a populated production database. Drain old writers before switching formats. After writing new records, retain the new reader and roll forward.

The same Release build ran 19 PostgreSQL cases, 10 InMemory certification and worker cases and 185 hosting passes. Hosting has opt-in subprocess and database cases listed separately in its output. The additional live ownership run and InMemory subscriptions passed 12/12 after removing a wall-clock wait from a certification gate. The combined CurrentSurface run had 152 passes and one failure, an extra timer claim in #122. Both pump fault tests passed immediately on their own. Under concurrent database load the SQL Server document write hit its transaction timeout in the maximum-audience case, with four other cases passing. Both subscription tests passed in isolation on those same binaries. The final duplicate race took 8.36 s. Investigate concurrency and cost before release. No timeouts or assertions were relaxed.
