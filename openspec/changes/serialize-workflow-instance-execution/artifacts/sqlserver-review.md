# SQL Server contention checks

The ownership change in `cda70719` reduced the SQL Server application lock wait from 60 seconds to 5. The per-node updates and unconditional governance document writes already existed. Only source was compared with `4224315b`. Its performance under the same load is unknown.

## Large fan-out

The 10,000-dependent run began waiting for root join at 38.6 seconds, then its child pump reported workflow application lock result `-1`. A join held the workflow lock across thousands of individual index updates, and the turn renewal needed that same lock. Shortening only the diagnostic lease exposed four further lock failures. No lease change shipped.

In `c2ee4409`, a single existing-run `ChildJoined` can update ordinary pending-to-ready rows in groups of 512 in the original transaction. The fast path requires the join timestamp and a null failure code. Other changes use the full upsert, as does any chunk with an unexpected row count. The [SQL test](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerDagFanOutTests.cs) checks every ordinal, ID, state, child binding, timestamp and null failure code against the root. The shared no-look-ahead, marker and tail checks retain the 120-second guard and original fan-out. The revised SQL proof on `99eed4b0` with the patch passed in 66 seconds. The unchanged PostgreSQL path passed in 74 seconds on `c2ee4409`.

## Concurrent resize

The explicit six-host, 36-request burst failed with governance application lock result `-1` even when run separately on `c2ee4409`. In `1603a4e3`, a losing compare-and-swap skips the unchanged SQL governance document write. Transaction commit still persists authority observations, including a rejection. The [native conflict check](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerResourceGovernanceCertificationTests.cs) compares both the stored revision and payload after conflict and checks exactly one revision increment on a successful retry.

A scratch run with the corrected provider completed in 52.77 seconds. Of 36 requests, 33 committed immediately or within the existing retry budget and three exhausted it. All replay checks passed. Under heavier concurrent Docker load, the same fix passed 16 ordinary cases but the burst again timed out acquiring the five-second lock. This remains a load-sensitive experimental provider. The lock and transaction budgets and 32-attempt retry policy remain unchanged. If saturated bursts must be supported, test cancellable admission per host before opening the SQL transaction, then repeat the workload under matched load.

## Combined check on the committed revision

A clean Release build of `1603a4e3cf7023b6ece0745f4943610f9cd9dd5a` with SDK 10.0.403 passed 52 of 52 cases in one SQL Server container in 393.81 seconds. The xUnit v3 runner used `-explicit on` and selected the following classes from `OrcaCore.Providers.SqlServer.Tests`.

| Test class | Passed |
| --- | ---: |
| SqlServerDagFanOutTests | 1 |
| SqlServerGovernanceLiveTests | 8 |
| SqlServerGovernanceRetryTests | 2 |
| SqlServerResourceGovernanceCertificationTests | 16 |
| SqlServerResourceManagementTests | 13 |
| SqlServerResourceQueueResizeTests | 12 |

The fan-out test took 61.24 seconds. The concurrent resize phase took 48.79 seconds, with 33 commits and three retry-budget exhaustions. All replays succeeded. Local xUnit XML SHA-256 was `19876eadb1f5872f8240d6ddce1f03b9f9fdf9e5bb607fd1a288cd1e08eb839e`. The earlier loaded run with one failure has log SHA-256 `cb93bc61c5bbf0763d51f1e2e0e78dabae58f2f92ac6416d614df909f2d171a4`.

## Independent SQL Server source review

**APPROVE** for the SQL Server production changes in `c2ee4409` and `1603a4e3`. A second reviewer, independent of the patch author, checked the final diffs before integration. The initial review found that a ready node could carry a failure code. The revised batch excludes those nodes and uses the ordinary upsert for them. The reviewer also checked the conflict path preserves authority commits and writes exactly one governance revision on success. This verdict covers implementation correctness. The loaded timeout above remains open.

## Independent ephemeral engine review

**APPROVE** for `src/OrcaCore.Engine.Ephemeral` at `417877ba1585ebafa763dde31c1a1316ef5abe3e`. The reviewer worked on durable execution and shared infrastructure. This review covers the ephemeral engine and its use of those components. It excludes independent approval of the shared code, the durable engine and release readiness.

The review traced keyed starts, instance admission and retirement, callback routing, retry and timer eligibility, control ordering, and logical completion while physical work remains active. The first review on `08ca8e27` raised four blockers. The [boundary cases](../../../../tests/OrcaCore.Engine.Ephemeral.Tests/Ownership/OwnerBoundaryTests.cs) and source re-review on `bdfe2db3` established the following corrections.

- A queued timer rechecks UTC and restores the same position after clock rollback. A retry also rechecks eligibility after waiting for capacity.
- Workflow expiry wins over ordinary wait failure in either delivery order.
- Shutdown fences a provisional invocation before a blocked selector or step returns. A late unrelated error cannot publish a successful start.
- A branch cannot synchronously route back into its own instance. Another instance and later external delivery still make progress.

The ephemeral production files were identical on `bdfe2db3` and `417877ba`. The latter adds coverage for capacity rollback, late failures and cross-instance routing. The [control cases](../../../../tests/OrcaCore.Engine.Ephemeral.Tests/Ownership/InstanceControlTests.cs) also cover saturation, independent progress, eviction, throwing returns and physical settlement. This was a source and test review. The earlier negative controls and implementation runs are recorded in [implementation evidence](implementation-evidence.md).
