# RC2 recovery rebuild

**Unpublished. Both twelve-hour reference runs passed on December 17, 2026.** The [previous archive](../hosted/README.md)
missed the twelve-hour sustained load and restore limits. Its evidence is retained separately.

Use the [hosted build](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989369241)
from `46779062ec080c056c0a53b54fcea7c3c2d29e5f`. Match [build.json](build.json)
and [SHA256SUMS](SHA256SUMS) before using any of the twelve packages.
The [test reports](trx.json) record 3,176 passes, eight unexecuted tests and
zero failures. The [six native profiles](native.json) cover 392 cases across
Windows and Ubuntu. [Engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989372777)
and [Lean DAG validation](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989376298)
passed on the same source.

The PostgreSQL pilot uses four parallel restore jobs for this archive alone.
Restore into a fresh, isolated target. Keep consumers fenced until validation
succeeds and discard the target after any failure. Parallel restore commits
objects independently. The [PostgreSQL restore manual](https://www.postgresql.org/docs/17/app-pgrestore.html)
explains the transaction restriction. The 60-second restore-through-drain
limit and per-window load thresholds are unchanged.

## Twelve-hour runs on the hosted packages

Both consumers ran continuously on one Windows 11 x64 host using .NET 10.0.14.
PostgreSQL 17.10 used four CPUs, 2 GiB, fsync and synchronous commits.
Each consumer finished its last 48-workflow window after 43,200 seconds.
Every window had to sustain 0.50 workflows/s and keep each population's
nearest-rank p95 at or below 25 seconds. The final drain had a separate
60-second limit, including restore on PostgreSQL.

| Measure | [Ephemeral](ephemeral.json) | [PostgreSQL ordinary and DAG](sustained.jsonl) |
| --- | ---: | ---: |
| Workflows | 511,968 | 49,536 |
| Passing windows | 10,666 / 10,666 | 1,032 / 1,032 |
| Lowest throughput, workflows/s | 7.544 | 0.546 |
| Highest window p95, seconds | Timer 3.326, join 0.103 | Ordinary 5.454, DAG 24.214 |
| Final drain including any restore, seconds | 0.0043 | 44.705 |

The [summary](qualification.json) records the raw log hash, database sizes
and final counters. The 1,596,727,106-byte backup took 18.06 seconds to
create. Restoring the archive took 29.14 seconds of the 44.71-second
recovery. The restored system recorded 49,564 effects including probes,
49,565 dispatch attempts and no remaining active workflows, DAGs, queued
requests, reservations or external backlog. The tightest DAG window had
less than a second of margin. This workload establishes no production
capacity estimate. The change in restore procedure also limits comparisons
with the [previous result](../hosted/README.md).

The ephemeral run cancelled 42,664 waits. The separate controlled clock
probe delivered an early callback at 999 ms, observed a one-millisecond
rearm and verified completion on the next advance. Both reference runs
finished before extended business samples started.

## Operational and verification scope

- The [hosted PostgreSQL campaign](https://github.com/dekrevedko/Workflow-orca/actions/runs/49993968507)
  used the same package hashes. Recomputing [six results](postgresql.json)
  from raw logs confirmed two short trials and an hour per host. Windows
  completed 5,568 measured workflows in the hour with recovery in 13.63 s.
  Ubuntu completed 5,424 with recovery in 12.91 s. [Two local short trials](short.jsonl)
  recovered in 6.35 and 6.18 s.
- All [20 worker-loss trials](worker-loss.jsonl), the [operator drill](operator-drills.jsonl)
  and [loopback alerts](local-alerts.json) passed. The receiver recorded
  three HTTP 204 responses and, separately, a 503 followed by three 204s.
  A standalone monitor invocation lacked a receiver port and was discarded.
  Real deployments still need to verify access and alert delivery.
- The package API check, 177 ordinary hosting tests and 107 governance
  cases passed. The control campaign killed 43 distinct source mutants with
  86 positive runs, zero survivors, timeouts, skips or compile-error credit.
  The rejection harness checked 23 probes. The eight unexecuted hosted rows
  comprise three resize measurements, four database workers and one old
  reader/writer case. They receive no pass credit.

This record applies only to the identified RC2 archive. Stable packages
require their own build, review and publication decision.
