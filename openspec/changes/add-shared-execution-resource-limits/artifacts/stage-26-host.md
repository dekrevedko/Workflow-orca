# Stage 2.6 distributed Durable workers

[Worker configuration](../../../../docs/developers/durable-worker.md#share-an-orders-database-across-workers) · [Admission](stage-24-transaction.md) · [Parking](stage-25-parking.md) · [Remaining qualification](qualification.md)

## What a worker may run

Durable host options accept the immutable built-in distributed catalog on PostgreSQL and experimental SQL Server. InMemory supplies the shared model. Durable host-local and custom allocation still fail validation. A step declares its dependency with the attribute or the fluent binding. The application owns the downstream connection. An admitted dispatch consumes a start even if the application fails before it sends SQL.

The host compares duplicate engine registrations by policy contents. Staged installation validates every definition before binding the batch. A missing key, unknown class, legacy throttle conflict or unsupported provider produces a typed compatibility failure. Dynamic registration preserves existing handles on rejection.

The durable catalog installs the required profiles in the same transaction as the definition and event contracts. A length-prefixed partition and resource name identify one budget within the store incarnation. Its versioned profile fixes concurrency, start count, window ticks, total or lane mode, and the complete ordinal class map. Two definitions that share a key must agree. Unused resources need no catalog entries. Changing the host configuration cannot reset spent starts.

Only successful installation publishes execution capabilities. The existing plan fingerprint identifies bound steps and classes. The worker snapshot also carries the partition and store identity. The immutable catalog binding rules out two active profiles for the same shared key. Incompatible workers must restore the original policy or undergo a separately reviewed migration. Do not rename a live resource to clear its history. The protected policy digest and verified-stop obligations remain separate.

## Recovery evidence

| Check | Observation and boundary |
| --- | --- |
| Hosted worker | Start two workflows through public handles. Stop after the second parks, reject an incompatible host, then advance the provider test clock to just past the due time. A fresh matching host drains the second invocation once and retires its wait. |
| Worker death | Kill an actual worker process immediately before submitting the parking append or after commit before acknowledgement. Inspect the stored activity and wait, advance the clock four minutes and recover through periodic discovery with no local signal. Require a different boot, exactly one second-step entry on attempt one and a completed history. |
| Queue order | Page by two. At each of four rolling boundaries introduce an unclassified job while older low-class jobs wait. Check incompatible selection, cursor progress, non-barging, nine total entries and empty final waits. The earlier saturated-class and lane controls remain in place. |
| Repair | Inject an orphaned due row and check its deletion. Recovery checks a bounded hint page against authoritative wait IDs, then deletes by instance, wait ID, sequence and due eligibility. Rechecking a live occurrence rewrites derived coordinates. Prior coverage removes a live index entry. |
| Retirement | Exercise cancellation with real parallel waits. Fork their authority state to check branch removal, continuation as a new generation and deadline election separately. Those three checks are deterministic state transitions. Only the two parking boundaries above kill a process for this feature. |
| Diagnostics | The decision counter uses one finite outcome label. Time to next check and the number of competing class heads at a parking decision are unlabelled samples. The latter estimates local contention and does not report fleet queue depth. |

### Existing fault probes

Both provider runs initially timed out waiting for the lost-return retry marker. The probe still recognized only the former Boolean response. It now checks the full replay result for success, no additional wake and no overlap, alongside the unchanged receipt assertion. The shutdown timing fixture accounts separately for the scheduler's disarmed wake timer before asserting both exact shutdown deadlines.

### Reproduce

Use Release builds and fresh Docker databases for the two relational test projects. Run each provider's `OwnerProcessTests`, `AtomicOrdinaryDispatch` and `StorageReservationTests` filters. Set `ORCA_OWNER_PROCESS_OUTPUT` to retain per-cut process markers. Run `InMemoryInstanceOwnerTests` in ProviderCertification and `ProtectedTransactionTests` in Integration.Tests separately. The latter uses PostgreSQL. Its #77 negative control requires both contested tickets to remain held until verified stop. Ordinary expiry never settles a protected effect.

### Validation record

The Release solution built with zero warnings and errors. All selected checks below passed. The Hosting runner also reported 64 explicitly skipped cases.

| Suite | Passed |
| --- | ---: |
| Core / Ephemeral / Durable / Hosting | 458 / 754 / 424 / 212 |
| InMemory owner and drain selection | 8 |
| Owner processes, ordinary admission and storage reservations on PostgreSQL / SQL Server | 33 / 38 |
| Protected confirmation schedules on InMemory / PostgreSQL / SQL Server | 9 / 9 / 9 |
| Protected transactions on PostgreSQL | 25 |
| Infrastructure / public API against the fresh twelve-package feed | 330 / 14 |

The protected transaction run includes ten #77 retry cases, the unproven rollback control and the verified-stop four-wave drain. The SQL Server confirmation schedules are separate from that PostgreSQL workload. The packaged registration snippet ran in an external consumer with the InMemory provider. It accepted the distributed catalog and rejected Durable local and custom profiles. Strict OpenSpec validation passed all 65 items. R01 through R07 resource inputs and script pins matched.

### Qualification limits

This is a distributed host checkpoint. Keep the live partition and repeated-failure campaign, full contention matrix, store rotation, provider budgets, 10,000-job transaction runs and endurance qualification open. The Stage 2.3 packaged Windows x64 trim probe remains the Ephemeral evidence. Stage 2.6 does not repeat that publish. No online migration or release approval is implied.
