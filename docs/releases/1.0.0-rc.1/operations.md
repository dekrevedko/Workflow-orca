# PostgreSQL operations for OrcaCore 1.0.0-rc.1

## Optimized RC1 qualification

The [pinned RC1 packages](optimized/SHA256SUMS) from [`2445b284`](README.md#optimized-rc1)
passed the [hosted qualification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49224263113)
and a separate Windows 11 run. All three hosts used PostgreSQL 17.10.
The controller restored the nine packages required by the workload into a
fresh cache. Each matched the twelve-package feed. Each server also passed
two short runs on fresh databases.

| Host | Load time | Timed workflows | Windows passed | Lowest runs/s | Highest DAG p95 | Highest ordinary p95 | Restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows Server 2025 | 3,617 s | 4,896 | 102/102 | 0.873 | 13.94 s | 4.19 s | 24.78 s |
| Ubuntu 24.04 | 3,630 s | 5,280 | 110/110 | 1.000 | 12.84 s | 4.21 s | 15.40 s |
| Windows 11 with Docker | 3,637 s | 4,800 | 100/100 | 1.044 | 12.73 s | 4.37 s | 13.78 s |

The [audited results](optimized/sustained.jsonl) cover 14,976 timed workflows.
An independent review matched the restored package and harness hashes,
recomputed each window from the raw latencies and verified the worker,
lease, wait and publication identities across recovery.
Each 48-workflow window exceeded 0.5 workflows per second. Both nearest-rank
p95 latencies stayed below 25 seconds. All three full-schema restores met
the 60-second recovery budget, including identity checks, redelivery and drain.
The pending publication retained the same identity and produced one effect
in two attempts. Each final drain had zero active workflows, active DAGs,
reserved units, queued requests, outstanding leases and external outbox backlog.

These runs recorded 180, 116 and 23 stop confirmations respectively.
The single-machine fence described below limits this evidence to the tested
topology. Multi-day retention, live database failover and independent
external stop proof require separate validation.

[Twenty worker-loss trials](optimized/worker-loss.jsonl) completed in 441.749 seconds.
Each replacement ran in a distinct process and drained the remaining work.
[Two operator drills](optimized/operator-drills.jsonl) checked six isolated roles,
ingress credential rotation, three denied requests, one approved termination,
four audit decisions, quarantine release and replay, and recovery of the same
poisoned record. Both observers received the expected local quarantine and
poison notifications.

## Local access and alert qualification

**Passed for the RC1 library prerelease.** On December 14, 2026 the release
owner accepted a disposable local deployment for this gate. There is no
shared staging service for the library. This decision applies to the
[optimized package hashes](optimized/SHA256SUMS). RC1 was subsequently published;
this local acceptance does not approve an actual deployment or a stable release.

Two fresh Windows 11 host runs used the PostgreSQL 17.10 container and
the six roles from the [reference drill](#reference-deployment-drills).
Each recorded three denials, one approved termination and four audit
decisions, then verified quarantine recovery and a poison record restored
under the same identity.

The [test adapter](../../../eng/qualification/Rc1Operator/LocalMonitor.cs)
polled lease diagnostics and outbox pressure. A separate
[HTTP receiver](../../../eng/qualification/Rc1Operator/check_local_alerts.py)
on loopback checked the exact sequence, signal, status and count. It allowed
no additional message fields. The adapter waited for each acknowledgement
before the drill advanced. These are host adapter behaviors, with no delivery
or retry guarantee for other integrations.

| [Recorded run](optimized/local-alerts.json) | Quarantine raised | Quarantine cleared | Poison raised |
| --- | --- | --- | --- |
| Normal | HTTP 204 | HTTP 204 | HTTP 204 |
| Transient failure | HTTP 503, then HTTP 204 with the same sequence | HTTP 204 | HTTP 204 |

Each run binds the nine restored OrcaCore packages to the optimized feed.
The receipts include seven harness hashes from [`f7a1eaad`](https://github.com/dekrevedko/Workflow-orca/commit/f7a1eaad8ce9622dd0e9fb48d4744026716c773d).
The poisoned delivery remained available for restore verification. The drill
did not resolve that alert or contact a real on-call service.

### Repeat the local check

Use Python 3.10 or newer, PowerShell 7, the pinned .NET SDK, Docker with
Linux containers and the exact [optimized feed](README.md#verify-the-optimized-packages).
The recorded PostgreSQL image must be available locally. The script creates
the output directory and two disposable databases. Use a new output path
for each run.

```powershell
$results = Join-Path ([IO.Path]::GetTempPath()) ("orca-alerts-" + [guid]::NewGuid())
python -B eng/qualification/Rc1Operator/check_local_alerts.py "$work/packages" $results
```

## Staging access and alert delivery

**Required for each actual deployment.** Before approving a deployment,
validate its own identities, secret handling, grants and alert route.
The local harness creates temporary roles and a schema. Keep it isolated
from shared databases.

For the staging drill, record the environment, schema, build hashes, test
route and time window. Use the host's configured identities and synthetic
work scoped to the drill.

1. Verify ingress, worker, observer and operator access against the deployment's
   grant model. Record the allowed and denied actions and their audit IDs.
2. Exercise quarantine and poison notifications using the staging service's
   approved test path. Correlate each event with a redacted receipt at the
   destination. Check the intended routing, payload redaction and resolution.
3. Reconcile the test work, confirm no residual holds or queued work, and
   record the final state. Retain only nonsecret identifiers and outcomes.

## PostgreSQL scalability rerun

**All 302 sustained windows passed.** The [diagnostic campaign](https://github.com/dekrevedko/Workflow-orca/actions/runs/49207089969)
used the same [twelve packages](scalability/SHA256SUMS) on all three machines.
Build `1.0.0-ops.49207089969` came from [`46d9b6ba`](https://github.com/dekrevedko/Workflow-orca/commit/46d9b6bacad6ad82703d89f58923b0c40ab40792).
The subsequent [optimized RC1 qualification](#optimized-rc1-qualification)
records the separate measurements for the release package bytes.

Each 48-workflow window had to sustain at least 0.5 workflows per second.
Both DAG and ordinary nearest-rank p95 had to stay at or below 25 seconds.
Recovery from a full backup into an empty database had to finish within
60 seconds, including identity checks, redelivery and drain.

| Host | Load time | Timed workflows | Windows passed | Lowest runs/s | Highest DAG p95 | Highest ordinary p95 | Restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows Server 2025 | 3,620 s | 4,704 | 98/98 | 0.895 | 13.60 s | 4.25 s | **19.07 s** |
| Ubuntu 24.04 | 3,648 s | 4,992 | 104/104 | 0.952 | 12.77 s | 4.18 s | **17.89 s** |
| Windows 11 with Docker | 3,625 s | 4,800 | 100/100 | 0.908 | 14.78 s | 7.55 s | **13.73 s** |

| Host | Database at cut | Governance storage | Dump | Archive restore | Earlier RC1 restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: |
| Windows Server 2025 | 349 MB | 111 MB | 2.46 s | 11.24 s | 141.28 s |
| Ubuntu 24.04 | 366 MB | 111 MB | 2.79 s | 10.58 s | 74.39 s |
| Windows 11 with Docker | 349 MB | 105 MB | 2.27 s | 6.49 s | 50.03 s |

The [audited measurements](scalability/sustained.jsonl) include all 14,496
timed workflows plus two short repetitions on each server. Each hour kept
the same two worker processes until the fenced cut. Each restore preserved
the expected leases and waits, redelivered the pending publication with
one effect, and finished with zero active instances, active DAGs, reservations,
queued requests, outstanding leases and external outbox backlog.

The runs recorded 136, 124 and 29 stop confirmations respectively. They
depend on the single-machine fence described below. These measurements cover
one hour per platform on PostgreSQL 17.10. Longer retention, multi-machine
failover and staging access and alerts remain outside this evidence.
Different runs retained different amounts of history.

### What changed

A start or replay now reads the checkpoint for its own instance. Full lease
diagnostic and stop-confirmation scans still include retained terminal records.
PostgreSQL reads up to 128 candidate IDs per query, preserves discovery order
and releases the reader before additional work. Other providers and decorated
stores keep the point-read fallback. Periodic scoped-reservation recovery still
reads individual checkpoints.

Governance history previously repeated much of the same payload in every row.
PostgreSQL now stores a full record at sequences 1, 65, 129 and so on. Later
rows can reference a single shared byte range in their group's full record.
The provider verifies the reconstructed v1 payload against its original checksum.
Reading the head needs at most one historical row. Full audits still read all
records. No retention cutoff, deletion or pruning was used.

**Restore with matching binaries.** The optimized reader accepts legacy full
rows. Earlier RC1 binaries cannot read `pg-shared-64-v1` rows. A missing anchor
or damage to referenced bytes can prevent recovery. Back up the complete
schema and retain the package hashes. Use a fresh schema and fence old writers,
including existing connections. Never roll back binaries in place. A return to
an older store requires its pre-cut backup, original build and reconciliation
of intervening work and effects. [Cutover procedure](../../v1-acceptance-checklist.md#initial-postgresql-cutover-policy)

### Profile measurements

Three nine-minute diagnostic runs used disposable PostgreSQL 17.10 databases
in Docker on Windows 11, with four CPUs and 2 GiB for PostgreSQL. The
[profile data](scalability/profile.json) records source, sample sizes, digests,
backup measurements and the final drains. The samples were taken during
active writes. They have slightly different counts, and local validation jobs
overlapped some profiling. Use the full-hour runs above for throughput.

| Sample | Projections | Governance rows | Governance storage | Point checkpoint queries | Batch queries |
| --- | ---: | ---: | ---: | ---: | ---: |
| RC1 rebuild `c25899c8` | 1,008 | 1,009 | 61.81 MB | 257,650 | 0 |
| Scoped reconciliation and shared storage `fa4a92b4` | 1,006 | 1,009 | 8.17 MB | 99,404 | 0 |
| With batching `46d9b6ba` | 970 | 973 | 8.39 MB | 49,183 | 828 |

Each run started with fresh `pg_stat_statements` counters. We counted calls
to the checkpoint SELECT by query shape, including 93,410 rows returned by
batch reads in the final profile. Storage uses `pg_total_relation_size` with
indexes and TOAST, in decimal MB. These are cumulative query counts and
storage snapshots. They do not establish a bound on memory or history growth.

To isolate archive cost, we made a second custom-format dump of each of
the first two source schemas and restored it into four empty databases in
full, omitted, omitted, full order. Each full restore had 1,120 checkpoints
and 1,122 governance records. Each omitted comparison excluded only
governance table data via the `pg_restore` table of contents. All used
`--single-transaction --exit-on-error`.

| Source | Full restore, seconds | Without governance rows, seconds | Restored governance storage |
| --- | ---: | ---: | ---: |
| RC1 rebuild | 3.21, 3.70 | 0.67, 0.64 | 75.62 MB |
| Scoped reconciliation and shared storage | 0.97, 1.10 | 2.98, 0.69 | 8.91 MB |

The omitted-row measurements include a slow outlier. Those incomplete
databases served only to isolate work during restore. Every load and recovery
run restored the full schema and checked application state.

## Rebuilt RC1

**Historical hold on the superseded rebuild.** The [full-hour campaign](https://github.com/dekrevedko/Workflow-orca/actions/runs/49191914333) used the same [twelve replacement packages](rebuild/SHA256SUMS) from `c25899c8` on every machine. Both servers exceeded the 60-second restore-to-drain limit. Ubuntu and Windows 11 also missed the load targets. The [audited observations](rebuild/sustained.jsonl) include the short server repetitions, per-window throughput, nearest-rank latency, process memory, stop confirmations, backup hashes, restore times and final drain counts.

| Host | Load time | Measured workflows | Passing windows | Lowest runs/s | Highest DAG p95 | Highest ordinary p95 | Restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows Server 2025 | 3,646 s | 4,416 | 92/92 | 0.768 | 18.75 s | 7.39 s | **141.28 s** |
| Ubuntu 24.04 | 3,630 s | 2,592 | 42/54 | **0.372** | **30.01 s** | 13.50 s | **74.39 s** |
| Windows 11 with Docker | 3,633 s | 2,640 | 48/55 | **0.422** | **26.58 s** | 20.04 s | 50.03 s |

An independent review of the raw logs confirmed the load misses, recovery times, final drains and publication hold. All 9,648 timed workflows completed. Each host retained its two workers until the fenced cut. All three restores reached the expected sink census and drained to zero active workflows, active DAGs, reservations, queued requests, outstanding leases and external outbox backlog. The pending publication made a second delivery attempt with the same identity and one effect. The measured outcomes include 89, 163 and 1 confirmed stops respectively. Those confirmations depend on the single-machine fence described below. The isolated [operator drills](rebuild/operator-drills.jsonl) do not qualify staging.

| Host | Database at cut | Governance records including indexes and TOAST | Dump | Archive restore alone |
| --- | ---: | ---: | ---: | ---: |
| Windows Server 2025 | 2,805 MB | 2,580 MB | 27.45 s | 131.73 s |
| Ubuntu 24.04 | 1,060 MB | 923 MB | 14.64 s | 55.92 s |
| Windows 11 with Docker | 1,071 MB | 930 MB | 10.06 s | 34.78 s |

Sizes use decimal MB. The archive restore alone exceeded the entire Windows Server recovery budget. Governance records accounted for 87–92% of database bytes at the cut. These measurements identify where to profile. They do not isolate the cost of a specific relation or explain differences between hosts with different history sizes. The [subsequent profile](#profile-measurements) isolates governance restore cost and measures checkpoint reads. The rerun kept the full history and all thresholds.

### First attempts on the rebuild

The [replacement archive](rebuild/build.json) uses `c25899c8`. In the [first campaign](https://github.com/dekrevedko/Workflow-orca/actions/runs/49184594202), all six short repetitions passed, two on each machine including the Windows 11 Docker reference. The slowest short restore took 7.36 seconds. Every sustained attempt missed the required minimum of 0.5 workflows per second in one window, despite meeting both latency limits. The [observations](rebuild/initial-load.jsonl) retain the failed windows. All completed waves drained, including those in the missed windows.

| Host | Passing windows | Timed workflows | Lowest runs/s | Highest DAG p95 | Highest ordinary p95 | Confirmed stops |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Ubuntu 24.04 | 76 of 77 | 3,696 | 0.49485 | 24.45 s | 11.49 s | 58 |
| Windows Server 2025 | 45 of 46 | 2,208 | 0.49044 | 23.43 s | 8.50 s | 310 |
| Windows 11 with Docker | 48 of 49 | 2,352 | 0.48948 | 21.60 s | 16.93 s | 4 |

The pilot initially stopped on the first missed window, before backup. The follow-up runs retain the same gates and record every performance breach before returning failure after recovery. An integrity failure still stops execution immediately.

## Sustained load

**Hold the original RC1 build.** We tested the twelve packages from `98036f1c` on Windows Server 2025 Datacenter and Ubuntu 24.04.5 LTS, both x64 with four logical CPUs and .NET 10.0.16 JIT. Each job ran two independent reference repetitions, then started fresh workers and a fresh database for a one-hour attempt. The workers and database stayed in place across the timed windows in each attempt. We applied the [reference thresholds](../../v1-acceptance-checklist.md#reference-postgresql-workload-and-exit-thresholds) to each window of 48 workflows. The hour is a qualification target for this campaign.

| Host | Short runs passed | Lowest runs/s | Highest DAG p95 | Highest ordinary p95 | Slowest restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ubuntu 24.04 | 4/4 | 1.548 | 7.964 s | 3.388 s | 6.589 s |
| Windows Server 2025 | 4/4 | 1.500 | 7.967 s | 3.331 s | 7.642 s |

PostgreSQL 17.10 used loopback, 100 connections, 128 MB shared buffers, `fsync` and synchronous commit. Ubuntu used a Linux container. Windows used a native cluster in a job limited to four logical CPUs and 2 GiB of committed memory. The job limit and Docker memory limit use different accounting. The short runs completed 384 timed workflows in total and all eight restores. None of the original sustained attempts reached the final backup cut.

| Campaign | Host | Completed measured workflows | Last observation |
| --- | --- | ---: | --- |
| [Initial](https://github.com/dekrevedko/Workflow-orca/actions/runs/49169893228) | Ubuntu | 300 | A parked child failed a combined lease and wait assertion. |
| Initial | Windows Server | 1,524 | Same assertion. The log does not identify which condition failed. |
| [Instrumented](https://github.com/dekrevedko/Workflow-orca/actions/runs/49170721060) | Ubuntu | 648 | Child 678 retained its ticket under `AmbiguousHeld` on both reads. |
| Instrumented | Windows Server | 0 | Child 4 entered the same state during warm-up. |
| Local | Windows 11, Linux container | 960 | An ordinary start raised `AmbiguousWaitRegistrationException` for `v1-996` after 20 complete windows. |

The [campaign records](host-campaigns.jsonl) include host details, raw log hashes, worker memory samples and per-window results. The [auditor](../../../eng/qualification/check_rc1_load.py) recomputes throughput and nearest-rank p95 and returns a failing exit code for an incomplete campaign. The archived results include all failures. The [two-host regression](../../../tests/OrcaCore.Integration.Tests/CurrentSurface/DurableInMemoryApplicationJourneyTests.cs) reproduced a stale start observing the same instance's newly committed wait. The original local log does not prove the schedule that produced its exception.

The [durable contract](../../../openspec/specs/durable-runtime/spec.md) retains capacity during ambiguous ownership. A valid ticket alone cannot establish that the previous attempt has stopped. The initial harness accepted only `Held`. The revised pilot waits for quarantine, checks the same token, child, pool, generation and ticket, fences the synchronous body on the single pilot machine, then requires release and an idempotent confirmation replay. This proof is specific to the pilot. A distributed executor must independently establish settlement for its own external identity.

## Diagnostic builds after the original failure

These builds have separate versions and checksums. Their [campaign records](diagnostic-campaigns.jsonl) include the eight passing short runs and the six unsuccessful sustained attempts below. Each count excludes warm-up. A completed wave contributes twelve workflows even when a later check fails.

| Build source | Host | Measured workflows | Stop confirmations | Result |
| --- | --- | ---: | ---: | --- |
| `9d93f198` | Windows 11 | 396 | 4 | Timed out waiting for the next protected child. |
| [`99bde301`](https://github.com/dekrevedko/Workflow-orca/actions/runs/49172710627) | Windows Server | 96 | 7 | Same timeout. |
| `99bde301` | Ubuntu | 1,056 | 11 | Window 22 fell below 0.5 runs/s and DAG p95 reached 47.388 s. |
| `99bde301` with the `f90af7de` pilot | Windows 11 | 720 | 24 | Window 15 reached 0.522 runs/s and DAG p95 of 25.144 s. |
| [`f90af7de`](https://github.com/dekrevedko/Workflow-orca/actions/runs/49173685845) | Windows Server | 576 | 6 | Wait registration failed for `v1-612`. |
| `f90af7de` | Ubuntu | 912 | 0 | Wait registration failed for `v1-947`. |

The controller could confirm a stop without running the background worker that drains promotion hints. The revised pilot submits the confirmation to a live worker and checks the replay there. In the second server campaign, both hosts then encountered a wait collision. The [PostgreSQL regression](../../../tests/OrcaCore.Integration.Tests/CurrentSurface/DurablePostgreSqlApplicationJourneyTests.cs) reproduced the problem after the in-memory fix. PostgreSQL reconstructs the instance ID on read. Comparing its value lets a stale driver reload only when the same workflow's authoritative stream has advanced. The test still rejects a different workflow competing for the same wait.

As the history grows, an individual lease lookup can read many historical checkpoints. The next diagnostic build searches current holders first and retains the full fallback for other obligations. The load thresholds, retained history, and complete drain checks stay unchanged.

### Diagnostic run with both fixes

[Run 49175982544](https://github.com/dekrevedko/Workflow-orca/actions/runs/49175982544) used `1.0.0-ops.49175982544` from `3d49b62c`. Four independently initialized short runs passed including restore. Both servers then completed the full load hour. The harness deadline cancelled both schema dumps before restore could start. No full-hour restore passed. The [measurements](diagnostic-fixes.jsonl) include a separate Windows 11 repeat that missed the load thresholds. All observed ambiguous tickets in these runs matched confirmed stops.

| Host | Passing windows | Timed workflows | Lowest runs/s | Highest DAG p95 | Highest ordinary p95 | Confirmed stops |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Ubuntu 24.04 | 78 | 3,744 | 0.50036 | 24.57 s | 11.29 s | 80 |
| Windows Server 2025 | 71 | 3,408 | 0.55304 | 21.20 s | 8.84 s | 123 |
| Windows 11 with Docker | 38 of 39 | 1,872 | 0.49488 | 26.85 s | 18.73 s | 23 |

The follow-up harness records database and governance storage at the cut, uses Zstandard level 1 for the custom archive, and hashes the Windows archive as a stream. The entire schema is retained. Dump duration is separate from the 60-second restore budget.

## Reference deployment drills

[Two isolated drills](operator-drills.jsonl) exercised the original packages with the [operator harness](../../../eng/qualification/Rc1Operator/Program.cs). Each used six PostgreSQL login roles. The worker owns the pilot schema for migrations. The direct ingress identity can read projection and inbox data, insert inbox rows, update routing state and use the delivery sequence. A first attempt granting only instance ID and status failed projection loading. The final grants include instance and active-wait projection reads. The test changed the ingress password before opening the application connection and verified accepted and duplicate ingress. It did not revoke live sessions.

The host authorized one termination and denied an observer, a missing confirmation and a wrong target. Four decisions were audited. A simulated external task stayed live through termination. Its exact stop allowed release, confirmation replay and a successor with a different ticket. A deliberately rejected delivery produced one poison record and no sink effect. An observer received redacted quarantine and poison notices through PostgreSQL LISTEN/NOTIFY. After the writers stopped, separate backup and restore roles used the container's local socket and recovered the same poisoned record in a separate database.

This fixture tests host authorization and local notification delivery. Staging credentials, role mapping, external stop proof and the real alert route require a separate drill. Run only against the isolated container created by the harness.

```powershell
./eng/qualification/Invoke-Rc1WorkerLoss.ps1 -OperatorDrill -PackageDirectory $feed -EvidenceDirectory $results -Image $image
```

## Reference load and fenced restore

Two independently initialized repetitions passed using the private RC1 archives from source
`98036f1c81338b7f85e3dc75ba39b5059e559a67`. The runner verified all twelve package
archives, then checked the nine restored OrcaCore dependencies against the candidate
feed checksums in a fresh cache. Each repetition ran two .NET 10.0.14 JIT worker
processes on Windows 11 Pro x64 and a dedicated PostgreSQL 17.10 Linux container
bound to a loopback port. Each container had a four-CPU quota, 2 GiB of memory,
100 maximum connections and 128 MB of shared buffers, with `fsync` and
`synchronous_commit` enabled. [Sanitized observations and provenance](postgresql-pilot.jsonl)

| Repetition | Timed runs | Load window | Runs/s | DAG p95 | Ordinary p95 | Dump | Restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 48 | 33.07 s | 1.451 | 7.948 s | 2.992 s | 0.422 s | 6.295 s |
| 2 | 48 | 33.06 s | 1.452 | 7.946 s | 3.041 s | 0.403 s | 6.255 s |

Both repetitions passed the [reference thresholds](../../v1-acceptance-checklist.md#reference-postgresql-workload-and-exit-thresholds).
Each retained 24 warm-up runs with 456 committed workflow events and 72 DAG
events. Each accepted 48 timed releases and reported 48 duplicate dispositions.
Remote output waits made 73 and 72 projection reads respectively. Each repetition
observed up to six observer registrations, two reserved units and a sampled outbox
backlog of 30. Both drained to 76 expected sink effects with zero extra effects,
observer denials, over-reservation, governance retry exhaustion reports, poisoned
outbox items, queued requests, outstanding leases, or external outbox backlog.

After workers stopped, the pilot restored a fenced schema dump into a separate
empty database on the same PostgreSQL service. The restored workers resumed the
two held children under their original tickets and granted the queued successor
a distinct ticket. The source-only ingress probe demonstrated the backup cutoff.
Pre-cut ingress remained deduplicated, and the surviving sink received the same
publication ID and payload with one additional attempt and one durable effect.
Restore-to-drain includes the archive restore, identity checks, replacement worker
startup, ingress, and drain. The results apply to this workload and machine.
Managed failover, point-in-time recovery, live-writer backup, and sink restore
require separate qualification.

## Repeated worker loss

The [RC1 worker-loss runner](../../../eng/qualification/Invoke-Rc1WorkerLoss.ps1) restored nine application packages from the same verified feed and reused the [existing two-worker scenario](../../../eng/qualification/PostgreSqlPreview4/Program.cs). All 20 sequential trials passed over 463.521 seconds on one PostgreSQL 17.10 container with a fresh schema per trial. Each trial stopped the original worker during contention, checked that the surviving worker retained the wait and ticket, then exercised another handoff to a replacement. All trials ended with zero reserved units, queued requests and outstanding leases. The [trial summaries](worker-loss.jsonl) include elapsed time and log hashes.

To repeat the runs, set `$feed` to the extracted package directory and choose a new evidence directory. The recorded image ID is local to the Docker host. On another host supply the PostgreSQL 17.10 image available there and record its ID.

```powershell
$source = '98036f1c81338b7f85e3dc75ba39b5059e559a67'
$image = 'sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4'
./eng/qualification/PostgreSqlV1/Invoke-Pilot.ps1 -Version 1.0.0-rc.1 -SourceCommit $source -PackageDirectory $feed -PostgreSqlImage $image
$results = Join-Path ([IO.Path]::GetTempPath()) ("worker-loss-" + [guid]::NewGuid())
./eng/qualification/Invoke-Rc1WorkerLoss.ps1 -PackageDirectory $feed -EvidenceDirectory $results -Image $image -Repetitions 20
```

The campaign measures repeated handoffs across fresh processes. Long-lived process memory growth, multi-day traffic, managed failover and platform-specific production throughput remain unmeasured.

## Operational fault checks

At the candidate source, 36 selected engine, host and in-memory certification
tests exercised telemetry, poison handling, durable recovery and resource
ownership. Another 30 passed in the lease, companion and management selection.
The counts describe test executions and can overlap. Explicit host scenarios
are excluded from those totals.

The [protected-work scenarios](../../../tests/OrcaCore.Hosting.Tests/ProtectedStepLeaseRecoveryTests.cs)
ran separately with explicit selection. All eight PostgreSQL and eight SQL Server
cases passed. Each crossed late work with grant or retry wakeups. The cases
cover a confirmed stop, a fenced owner and an empty lookup. An empty lookup
alone cannot prove physical settlement. The servers used disposable Linux
containers. The SQL Server results retain the experimental support tier.

## Operator walkthrough

1. **Prepare the deployment.** Record the package checksums, workflow and DAG definition versions, PostgreSQL version, schema, governance partition, and external dispatch destinations. Start RC1 with a fresh schema. Use host-managed secret storage and authenticated operator endpoints. Review grants separately for worker, ingress, backup, restore, and maintenance identities. Verify that each identity can perform its required operations with the intended schema and that it cannot act outside its deployment boundary. The local pilot uses a disposable database administrator credential. [Production readiness and security guidance](../../production-readiness.md#security-checklist) · [Cold cutover procedure](../../v1-acceptance-checklist.md#initial-postgresql-cutover-policy)
2. **Recover a lost worker.** Record the run, child, wait, lease ticket, protection token, and external operation identity from authoritative state. Start a replacement worker with the same packages and definitions against the same schema. Verify that it resumes the committed occurrence and check that queued successors advance only after the existing obligation resolves. The external executor should create or observe the same operation by operation ID. A lost process leaves the external executor's state unknown until the executor supplies authoritative evidence. [Worker process loss rehearsal](../../../eng/qualification/PostgreSqlPreview4/lease-handoff-follow-up-2026-12-06.md)
3. **Investigate poison.** Inspect the queue lane, record ID, dispatch attempt, diagnostic code and detail, and committed runtime position. For definition-binding issues, verify package and definition availability on the worker. For poisoned delivery, reconcile the event ID with the sink before deciding on host-owned remediation. Preserve the original evidence and deduplication identity. Continuation poison calls for advanced operational recovery. The ordinary application surface has no poison rearm. [Continuation poison contract](../../specs/16-requirements-durable-driver.md#dr-036-poison-and-stuck-handling) · [Outbox attempt fencing](../../durable-driver-lane-host.md)
4. **Resolve a quarantined lease.** Inspect the exact obligation through `IDurableResourceLeaseDiagnostics`. Treat its units as reserved while the work could still be active. Require authoritative stop or fencing evidence for the exact external identity and protection token. In the Kubernetes companion, match the original Job UID, verify terminal status, and verify that owned or token-labelled Pods have stopped. A stop request acknowledgement or elapsed review interval leaves the obligation reserved. After host authorization, submit the token and a stable confirmation ID through `IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync`. Verify the recorded disposition and the successor's distinct ticket. [Companion stop-proof rehearsal](../../../eng/qualification/KubernetesCompanion/README.md)
5. **Observe pressure and drain.** Export the host's operational snapshots with authorized, redacted access. Check queued requests, reserved and quarantined units, quarantine age, outbox counts by lane and state, and late physical bodies. Inspect the expected sink effects by event ID and payload. A zero in-flight backlog should coincide with zero outstanding leases and the expected committed effects before declaring the release rehearsal drained. [Metric names and collection behavior](../../observability/resource-governance-dashboard.md)
6. **Restore at a fenced cut.** Stop admission, stop and fence source writers, and retain a logical backup along with its cut time and package, schema, and definition identities. Restore into an empty destination and validate retained keys, waits, run and child IDs, tickets, and pending dispatches before starting the destination workers. Reconcile any admissions and effects after the backup boundary before reopening ingress. Keep the destination stopped if the interval cannot be reconciled. An idempotent surviving sink should record one effect when the same publication is redelivered after restore. [Fenced restore contract and workload](../../../eng/qualification/PostgreSqlV1/README.md)
7. **Authorize destructive changes explicitly.** Verify the target deployment, requested scope, and expected effect before passing the API's explicit destructive confirmation for termination. The host must authenticate and authorize the operator and retain an audit record. Termination fences workflow progression. Use the protected-work stop procedure when physical work might still hold capacity. Run retention or purge through authorized provider maintenance, which protects active instances and live inbox and outbox references. [Management contract](../../specs/09-requirements-management-operations.md) · [Provider maintenance boundaries](../../observability/resource-governance-dashboard.md)

The RC1 pilot exercises loss of the source workers at a fenced backup cut, replacement workers, retained leases, queued capacity, ingress deduplication, and outbox redelivery. The [reference drills](#reference-deployment-drills) exercise selected procedures in an isolated host. The previously recorded Kubernetes probe supplies separate local evidence for quarantine and stop-proof behavior. Deployment-specific authentication, database grants, secret rotation, and alert delivery require qualification in the intended host environment.
