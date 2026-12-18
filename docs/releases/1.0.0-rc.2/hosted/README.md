# Rebuilt 1.0.0-rc.2 qualification

**Failed on December 16, 2026. Unpublished.** The twelve-hour PostgreSQL
campaign missed two load limits and the restore deadline. The ephemeral
campaign passed. Keep the integration and promotion hold in place.

[Build record](build.json) · [Twelve package checksums](SHA256SUMS) ·
[Results](qualification.json) · [First hosted build and timer defect](../initial-hosted/README.md)

The [CI archive](https://github.com/dekrevedko/Workflow-orca/actions/runs/49725916717/artifacts/16967598043)
uses source `4230913289738b97e0ac62497df549825fd5cb88`. The controlled clock
probe observed a rearmed one-millisecond wait on the early callback and a
completed result after the next advance. The original hosted build and
[local six-hour result](../README.md) have separate identities. These results
also predate the PostgreSQL inbox change merged in PR #75.

## Continuous local runs

Both package consumers ran on the same Windows 11 x64 host with .NET 10.0.14.
The database ran PostgreSQL 17.10 with four CPUs, 2 GiB, fsync and synchronous
commit enabled. Each consumer measured full 48-workflow windows for at least
720 minutes. Every window had to reach 0.50 workflows/s and keep nearest-rank
p95 at or below 25 seconds in **each** population. Each final drain had a
60-second limit, including restore for PostgreSQL.

| Measure | [Ephemeral audit](ephemeral.json) | [Durable and DAG audit](sustained.jsonl) |
| --- | ---: | ---: |
| Workflows measured | 512,208 | 47,280 |
| Windows within limits | 10,671 of 10,671 | 977 of 985 |
| Lowest workflows/s | 8.701 | 0.485 |
| Worst p95 in first population | Timer 2.463 s | Ordinary 6.706 s |
| Worst p95 in second population | Two-way join 0.082 s | DAG 31.857 s |
| Shutdown or restore through drain | 0.006 s | 61.967 s |

The [ephemeral driver](../../../../eng/qualification/EphemeralV1/README.md)
checked one-second timers, two-way joins, replay of keyed starts, settlement,
bounded retention and 42,684 additional cancelled waits. Its single host
remained alive for all windows.

The [PostgreSQL driver](../../../../eng/qualification/PostgreSqlV1/README.md)
kept the same two workers and database across 43,264 seconds of load. Seven
windows missed DAG p95 (902, 903, 921, 936, 965, 966 and 972). Two missed
throughput (936 and 983). Window 936 missed both. Ordinary latency stayed
within bounds. The first miss was more than ten hours in. The machine was
shared with other work, including short example rehearsals on separate
databases after the initial breaches. These observations cannot establish
the cause of the slowdown. No windows were excluded.

The 3.71 GB database included 1.39 GB of governance data. The 1.48 GB dump
took 16.60 seconds. Archive restore took 46.11 seconds and the remaining
recovery work took 15.86 seconds. The final drain recorded 47,308 effects
including warmup and restore probes, 47,309 dispatch attempts, zero active
workflows or DAGs, zero outstanding work, zero reservations and no external
backlog. The restored state passed the delivery checks but missed the deadline.

The [stopped six-hour campaign](interrupted.json) and
[interrupted twelve-hour attempt](sleep.json) receive no credit. The
completed runs used temporary system-awake requests released at exit.

## Other evidence for these exact bytes

- [Hosted CI](https://github.com/dekrevedko/Workflow-orca/actions/runs/49725916717),
  [engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49725920530)
  and [Lean DAG verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49725923924)
  succeeded. The [test inventory](trx.json) retains the per-file counts and
  hashes, including eight entries outside the passed counts.
- [Runtime checks](native.json) covered 392 cases across Windows 2025 and
  Ubuntu 24.04. The trimmed and native AOT evidence applies to the bounded
  ephemeral profile. Durable and DAG results use JIT.
- [Hosted PostgreSQL](https://github.com/dekrevedko/Workflow-orca/actions/runs/49731263094)
  passed two short runs and one hour per OS. The [results](postgresql.json)
  record 125 Windows windows with 17.54 s recovery and 127 Ubuntu windows
  with 11.69 s recovery. The workflow used a later checkout to fetch the pinned
  package archive.
- [Two local short runs](short.jsonl), [20 worker-loss trials](worker-loss.jsonl),
  [operator drills](operator-drills.jsonl) and [loopback alerts](local-alerts.json)
  passed. The alert sink exercised an initial HTTP 503 and redelivery. Actual
  deployment access and notification routes require separate validation.

A new build or a changed environment needs its own record. These results do
not qualify a stable archive, deployment or publication.
