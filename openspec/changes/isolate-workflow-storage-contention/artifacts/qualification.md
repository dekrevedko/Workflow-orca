# Storage comparison protocol

The [candidate results](qualified.md) include all measured trials, failures, reruns and limitations.

Run the predecessor at `045b4caa` and compare a reviewed candidate with identical inputs. The [initial measurements](measurements.md), [raw observations](results.json) and [two-host schedule](lab/Pairs.cs) record the baseline. The first comparisons are exploratory. Protocol frozen before building the target. Reproduce the predecessor with the [lab commands](measurements.md#reproduction). Use Docker on Windows with SDK 10.0.403. The paired lab uses these local images.

| Image | Content digest |
| --- | --- |
| mcr.microsoft.com/mssql/server:2022-latest | e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56 |
| postgres:17-alpine | dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4 |

In three repetitions per barrier, B finished before A was released on PostgreSQL in 6/6 trials and on SQL Server in 0/6 trials. An experimental keyed initializer raised the SQL Server result to 3/6. All matching inputs converged. Treat those schedules independently of the burst timing tests.

1. Record Git tree, image digest, database product version, SDK and logical processors. Use one clean database per trial, default recovery and isolation policy, and logs outside the checkout. Use the release build with three logical processors for the 96-start trials, eight continuation workers, unchanged 5 s lock and command bounds, 10 s commit budget and 180 s trial timeout.
2. Run cold disjoint keys, matching keys, absent and existing wait keys, held head and stale holder controls on one schema with independent connections. Repeat three times with newly chosen IDs. Require B to commit before unblocking A for unrelated starts. For a matching key require one identity, exact input binding, one terminal fact and idempotent retry.
3. Run one warmup at 16. Measure six 96-start trials per store in the order grouped, single, ungated, ungated, single, grouped. Exclude warmups. Each trial requires the expected distinct stream and output count, one execution, one timer and one terminal event per instance, no outstanding attempts after drain and the existing limits. Retain every failed trial including timeouts. A failed row is never a zero-duration sample. Do not extrapolate from these trials to a capacity envelope.
4. Capture submission, output and drain separately. Report nearest-rank p95 and p99 across the per-start latencies within each trial, with separate end-to-end times for the two runs per mode, total CPU, allocations, request counts, payload work, waits and plans with parameter values suppressed. Compare fixed current state with varying unrelated retained history and active depth separately. Require no unrelated event payload materialization for point operations. Capture actual SQL Server index usage and reads, and PostgreSQL execution buffers. Verify results after a new connection and after process replacement.
5. Separately verify same-key skew, live claims, incompatible routing, multi-host takeover, partial settlement, stop and deadline races, explicit repair, conversion and rollback. A native time floor and exact fence check are mandatory. InMemory compares logical results. SQLite is reserved for its own real-file provider certification.

The committed predecessor scripts pin the exact historical revision. Task 5.1 supplies a separate candidate runner. Preserve the transaction phases in the two-host tests. The predecessor observes the first authority update under the workflow application lock. Move that trigger to the actual keyed append before running the candidate. Require the barrier to fire and observe the blocking session. A timeout cannot count as evidence of blocking.

Keep the SQL Server support tier experimental. Separate successful candidate behavior, failed predecessor behavior, harness limitations, provider-specific results and future release-only qualification.

## Predecessor assertions before production edits

With provider code at b3f286ea the new checks recorded these results. The delayed sessions use observed blocking relationships, with deadlines only for failure containment.

| Schedule | Observed outcome |
| --- | --- |
| InMemory returned requirements | Five aliases reproduced through acquire, retry, get, list and release. The inbound request control passed. |
| PostgreSQL returned requirements | Six passed. Both promotion interleavings failed. The read combined the previous ticket with newer waiter, expiry or audit information. |
| SQL Server returned requirements | Six passed. |
| SQL Server read-only pool inspections | All nine failed only on persistence. The missing document became revision 3. Every pair of identical reads advanced revision 2 to 4. All four interleaved observations advanced the revision beyond the one committed mutation. |
| SQL Server foreground start | Distinct attempts waited on a key range at both pauses. Matching and conflicting retries passed. These two distinct-start regressions stay open until the keyed candidate. |

Use the shared ResourcePoolStoreCertificationTests, PostgreSqlResourcePoolStoreCertificationTests, SqlServerPoolObservationTests and SqlServerStartIsolationTests. Run with dotnet test and filter by fully qualified class or method. The separate PostgreSQL table-lock question remains outside these read-consistency tests.

## Pool observation checkpoint

InMemory passed 25 of 25 pool tests, PostgreSQL passed 28 of 28, and SQL Server passed 35 of 35, with no skips. The PostgreSQL promotion tests also passed in two separate simultaneous runs. The SQL Server totals include a review follow-up. A reader inside a caller's ReadUncommitted scope observed zero available capacity before the grant committed, where the committed state still had one. Suppressing ambient enlistment, requiring read committed and retaining the five-second lock and ten-second operation limits corrected the discrepancy. SQL Server ran in Debug, the other suites in Release with SDK 10.0.403.

The two disjoint server starts are still expected to fail on this checkpoint. No pool mutation, promotion, expiry, reconciliation or PostgreSQL table-lock protocol was changed.
