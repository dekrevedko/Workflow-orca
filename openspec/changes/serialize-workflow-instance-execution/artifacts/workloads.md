# Execution owner workload qualification

The [measurements](workloads.json) record hashes and raw period results for task 6.3. This is a bounded local exercise. Timings include concurrent Docker and build activity. Do not use these samples to set a service objective.

## Identical package inputs

The twelve local `1.0.0-rc.2` archives came from `1603a4e3cf7023b6ece0745f4943610f9cd9dd5a`. The [package validator](../../../../eng/Test-ReleasePackages.ps1) checked the feed. The SHA-256 of its checksum manifest was `4d6d9bdb69e267062e0e163f17b159a23631e6351f96551bb82efd68a66160c7`. Rehashing all twelve archives and the restored consumer archives matched the manifest. Both the worker and operator restored nine of those packages. The invoice runs restored those same nine and the Ephemeral engine. The packages remained local.

The [worker-loss pilot](../../../../eng/qualification/Invoke-Rc1WorkerLoss.ps1) ran three times against PostgreSQL 17.10. A separate process died after entering a scoped wait. The survivor finished with result 42 in **4.67, 5.38 and 6.12 seconds** from loss to terminal observation. The entering and resuming PIDs differed each time. A replacement took over the second handoff and the pilots drained. The operator drill also passed role, termination, recovery and poison checks. See the [runbook](ownership-operations.md) for the separate writer exclusion, rollback and new incarnation exercise.

## Unpaced invoice profile

Used the [archived invoice workload and audit](https://github.com/dekrevedko/Workflow-orca/tree/7ef9c7fc8802b05e97c1a8806e88d2eae158ff94/eng/qualification/BusinessWorkflows) with eight batches, no minimum minutes and the load argument. Each path ran four warm-up invoices, five periods of 32 at limits 1, 2, 4, 8 and 16, then 32 more at limit 1. All reached every requested peak. The original `check_load` passed all outcomes, including 49 retries per path. There was no pacing delay or deadline adjustment.

| Path | Invoices | Publications | Total period time | Slowest period p95 | Recovery p95 vs initial limit 1 |
|---|---:|---:|---:|---:|---:|
| Ephemeral | 196 | 0 | 13.07 s | 363 ms | 0.83× |
| Durable | 196 | 196 | 629.10 s | 13,023 ms | 1.28× |
| DAG | 196 | 196 | 1,172.10 s | 20,012 ms | 1.08× |

Ephemeral ran unchanged on Windows. For Durable and DAG the only source change replaced Testcontainers creation and its connection string with an injected connection to a separate fresh PostgreSQL 17.10 container per run. Each .NET 10 Linux consumer shared its database's isolated network namespace. PostgreSQL used temporary memory-backed data storage with fsync and synchronous commit on. All other C# files matched the archived pilot. This isolates workload correctness from claims about persistent-disk throughput. See [issue coverage](issue-coverage.md) for the Windows single-host and two-host reproductions using the earlier four-invoice batches.

## Ownership cost and fairness

The [same probe](../../../../eng/qualification/InstanceOwnership/Invoke-OwnershipProbe.ps1) ran against PR #74 at `065cf1f4` and the new PostgreSQL implementation at `c2ee4409`. The [raw results](ownership-probes.json) include both runs. The only subsequent product edits through `1603a4e3` affected the SQL Server governance store.

| Observation | PR #74 | Candidate |
|---|---:|---:|
| 24 duplicate starts, p95 | 30.8 ms | 40.7 ms |
| 36 unrelated requests, p95 | 51.0 ms | 80.4 ms |
| Four remote cancellations, slowest token | 75.6 ms | 679.2 ms |
| Cold recovery | 117 ms | 142 ms |
| Total row updates in about 22 seconds | 495 | 800 |

All four held instances entered once. The 48 idle workflows held zero grants. Four active grants renewed twice each. The 244 authority updates include more than those eight renewals. All nine queued requests completed in FIFO order, leaving zero requests and zero reserved units. Neither run admitted a new step after the three-second deadline.

The additional writes, slower unrelated operations and cancellation delay are material. The slowest observed cancellation was within one one-second activity poll. This small sample cannot establish a worst case. Measure pending controls, lock waits and authority writes separately before increasing polling frequency. Repeat with long histories, production disk latency and matched machine load before setting a rollout threshold. The SQL Server burst has a [separate contention finding](sqlserver-review.md).
