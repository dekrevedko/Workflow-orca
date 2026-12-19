# PostgreSQL 1.0 load and restore pilot

This pilot exercises the [1.0 reference targets](../../../docs/v1-acceptance-checklist.md#reference-postgresql-workload-and-exit-thresholds).
It extends the [preview.4 rehearsal](../PostgreSqlPreview4/README.md) with
ordinary durable workflows alongside DAGs, retained history, a real logical
backup, and an outbox delivery that spans restore.

## Package and restore boundaries

A push that changes the optimized RC1 build record runs the pinned packages
on both hosted systems. Other source pushes on the operations branch build
a unique diagnostic feed. Manual runs can select any of the three RC1
records, the [RC2 recovery archive](../../../docs/releases/1.0.0-rc.2/recovery/README.md)
with `rc2`, or a [stable rehearsal](../../stable/README.md) with `stable`.
RC2 and stable runs check out the recorded package source, verify checksums
and use isolated four-job restores. Historical audits require the original
harness from the source recorded in `build.json`.
For the optimized build, use `-Optimized` with `Test-Rc1.ps1` and
`Invoke-Rc1WorkerLoss.ps1`. The original and first rebuild keep their
existing selectors.
Keep the source revision and all package checksums with the backup, even
when two builds carry the same version.

The optimized PostgreSQL provider reads full v1 governance rows and can
write `pg-shared-64-v1` rows. Each group of 64 starts with a full row.
Later rows can reuse one byte range from that row. The provider reconstructs
the logical v1 payload and verifies its checksum. Retain all rows. Losing
the group anchor can make the latest state unreadable.

Both earlier RC1 builds lack the shared-row decoder. Use a fresh schema and
fence all older writers and connections before admission. Never mix the builds
or roll back binaries over the new store. Restore a full backup with the exact
matching build and reconcile effects since the cut before reopening ingress.

## RC2 candidate and compatibility

RC2 reads both RC1 representations without rewriting a row. It keeps the v1
logical payload and checksum. The PostgreSQL writer may start a compact group
at sequence 1 + 256k when a 64 KiB to 64 MiB snapshot compresses well.
A `pg-brotli-256-v2` group has one independently compressed anchor. A later
compact record includes up to two ranges from that same anchor. Full records
remain valid, and small groups continue to use the RC1 writer. Full replay
checks every logical record. A latest read checks the selected head and
reconstructs it using at most one anchor. It does not certify older rows.
Keep every record, including superseded receipts and all group anchors.

Before upgrading, stop ingress, drain and fence RC1 writers and connections,
then take and verify a full backup with the exact RC1 package hashes. Start
only RC2 against the restored copy and validate replay before admitting work.
RC1 cannot decode compact writes. For rollback, fence RC2 and restore the
pre-upgrade backup with the matching RC1 build. Reconcile effects since
that cut before resuming. Do not mix versions or downgrade in place.

For RC2 pass `-Version 1.0.0-rc.2 -ReleaseRecordDirectory $record` to the
API and worker-loss scripts. The record must contain `build.json` with the
exact source commit and `SHA256SUMS` for the original packages. The alert
drill uses `--version 1.0.0-rc.2 --release-record-directory $record`.
For sustained qualification use one repetition with `-SoakMinutes 720` and
audit the logs with `check_rc1_load.py`, supplying the RC2 version, source
and checksum file. The same reference thresholds apply to every window.

## Run

Use PowerShell 7, the SDK pinned by `global.json`, Docker with Linux containers,
and PostgreSQL 17.10. Pack a clean checkout of the candidate with
`eng/Pack-Packages.ps1` into an empty local feed. Run the pilot from the
checkout containing this harness. Supply the commit recorded in those packages.

```powershell
./eng/qualification/PostgreSqlV1/Invoke-Pilot.ps1 `
    -PackageDirectory $feed -Version '0.1.0-v1pilot.local.1' `
    -SourceCommit '3980eaf793716f92a956f9c1651d0cd71dc4200f' `
    -PostgreSqlImage 'sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4'
```

The runner validates all twelve archives before a fresh restore and verifies the
nine OrcaCore archives actually restored. It prints a local evidence directory
with the package receipt, build and run logs, and raw JSON observations. The
default runs two fresh repetitions sequentially. Each gets its own PostgreSQL
container and loopback port. `-Repetitions 1` runs a diagnostic repeat. The runner
retains failure logs and removes each container and its anonymous volume.

For a one-hour run, add `-Repetitions 1 -SoakMinutes 60`. For an extended local
campaign use `-Repetitions 1 -SoakMinutes 720` (twelve hours). The local limit is 720
minutes. The hosted operations job keeps its one-hour duration and 95-minute timeout.
The same workers and database process consecutive 48-run windows. For
`1.0.0`, the [log auditor](../check_rc1_load.py) records throughput and p95
misses in `breachedWindows` and flags a restore over 60 seconds with
`restoreTargetMissed`. Only timing is advisory. The full run, successful
restore, state and effect reconciliation and complete drain are required.
Prerelease pilots still fail on timing misses after measuring recovery.

## Workload and restore boundary

- Two workers host the real engines. One worker also waits for public DAG
  terminal signals. The controller uses an unhosted durable output wait, so its
  typed results rely on remote work. A projection decorator counts only reads
  made by those output waits. Readiness messages and worker PIDs identify the
  processes that entered and resumed protected work.
- Two warm-up waves retain history before four timed waves. Each wave parks six
  ordinary workflow waits and six DAGs. Two DAG children hold the shared pool
  and four are queued. The controller records actual provider pressure and
  releases all parked work through callback-only typed ingress. The provider
  pressure samples observe the pool and outbox at discrete times. The authored
  publications use an independent database sink. The other external dispatcher
  acknowledges lifecycle publications without creating business effects.
- A final cohort leaves two leases held and a third queued. The sink commits one
  designated publication but withholds the dispatch acknowledgement. After both
  workers stop, the controller records the database and governance relation sizes,
  takes a custom-format schema dump with Zstandard level 1, and performs a
  restore into an empty database on the same server. An ingress
  event accepted only on the source after the dump demonstrates the cutoff.
  The sink database is outside the dump. [PostgreSQL dump documentation](https://www.postgresql.org/docs/17/app-pgdump.html) Ã‚Â·
  [PostgreSQL restore documentation](https://www.postgresql.org/docs/17/app-pgrestore.html)
- The restored controller compares the held ticket, wait and child identities,
  committed history counts and start-key replays before starting two fresh
  workers. Pre-cut ingress remains deduplicated, while the post-cut event is
  accepted on restore. The two held children resume and the queued child gets a
  distinct ticket. The replayed publication retains its original event ID and
  payload, with one durable sink effect and an increased dispatch attempt count.
  Each wave and the restore finish with an exact sink census and zero outstanding
  leases or external outbox backlog.

The restore clock includes `pg_restore`, the restored identity checks, worker
startup, ingress, and drain. Backup time is separate. This is a fenced schema
restore with a surviving sink and local worker processes. The observations apply
to this workload and machine. Managed failover, point-in-time recovery, active
writers during backup, and restoration of the sink are separate recovery cases.

## Fenced recovery modes

By default the pilot uses `pg_restore --single-transaction --exit-on-error`.
For a fresh, isolated target, `-ParallelRestore` selects `--jobs=4 --exit-on-error`.
Use `--restore-jobs 4` when auditing that profile. The receipt and controller
must agree. The auditor also accepts historical serial receipts when the mode
is unspecified. The same archive format, four database CPUs, 2 GiB limit,
durability settings, identity checks, full drain and 60-second reference target apply.

PostgreSQL commits individual objects during parallel restore. A failed
restore can leave a partial target. Never open that target to any consumer.
The pilot creates its own server and empty database, waits for successful
restore before reopening state, checks identities before launching workers
and destroys the disposable server on failure. For real deployments use
parallel restore only with an isolated, disposable destination and explicit
cutover. The single-transaction cutover drill retains its original semantics.

## Diagnosing the twelve-hour miss

The [previous archive](../../../docs/releases/1.0.0-rc.2/hosted/README.md)
missed eight windows and took 61.97 seconds to restore and drain. Two
disposable PostgreSQL 17.10 experiments informed the next campaign.

- With 1,100,000 synthetic outbox rows (24 pending) and 23,640 DAGs, six
  alternating query pairs gave median lane-count times of 120.35 ms before
  and 0.12 ms after filtering by the four reported states. The query plan
  used the outbox state index. With no classification changes the median
  stuck-state update fell from 2,159.61 ms to 96.56 ms. The old statement
  wrote at least 43 MB of WAL per pass. The filtered statement wrote none.
  The PostgreSQL regression test checks row versions when three flags clear
  and when no flags change.
- The restore comparison used a 2.59 GB synthetic database with 1,100,000
  outbox rows, 23,640 DAGs, 900,000 workflow events and 71,000 synthetic
  governance rows. One custom-format Zstandard archive restored to four
  new databases in serial, parallel, parallel, serial order. Archive times
  were 40.70, 24.15, 24.91 and 33.16 seconds. Each table census matched.
  The synthetic payloads compress especially well. These timings exclude
  business replay and drain.

These experiments measure individual operations. Only a complete new
package campaign can qualify end-to-end performance.

## Results from `3980eaf7`

Both repetitions passed from the unsigned private candidate archives. The host
was Windows 11 x64 with a Ryzen 9 9950X, 32 logical CPUs, Linux Docker, SDK
10.0.403 and runtime 10.0.14. Each dedicated PostgreSQL 17.10 service used a four
CPU quota and 2 GiB memory. It had 100 maximum connections, 128 MB shared buffers,
and both `fsync` and `synchronous_commit` enabled. [Raw observations and hashes](evidence-2026-12-06.jsonl)

| Repetition | Measured drain | Runs/s | DAG p95 | Ordinary p95 | Dump | Restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 32.05 s | 1.498 | 7.93 s | 2.79 s | 0.400 s | 8.16 s |
| 2 | 32.07 s | 1.497 | 8.94 s | 2.89 s | 0.402 s | 7.15 s |

Each repetition retained 24 warm-up runs with 456 committed workflow events and
72 DAG events, completed all 48 timed runs, and saw 48 accepted releases plus
48 duplicate dispositions during the timed waves. Each recorded 72 remote
output-wait projection reads and up to six observer registrations. Sampled
external outbox backlog peaked at 32 and 30 across both dispatchers. The pool
peaked at two reserved units. Both repetitions ended with 76 expected sink
effects, zero extra effects, zero poison or governance retry exhaustion reports,
and zero outstanding leases. The designated effect had two attempts in the first
trial and three in the second, with exactly one additional attempt after restore
in each trial.

A development run timed out waiting for the aggregate external outbox to drain
because it had no lifecycle consumer. The recorded runs use both dispatchers.
In a separate negative control, the restored callback client deliberately used
the source database. The run reached the backup and restore stage and rejected
the cut because `v1-release-73` was already a duplicate on the source.
