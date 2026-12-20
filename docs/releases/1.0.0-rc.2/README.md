# OrcaCore 1.0.0-rc.2 local candidate

For the current source changes, see the [design review and integration map](claims/architecture-review.md) and [held combined archive](correctness/README.md). No archive here qualifies the current source for publication.

**Superseded and unpublished.** See the [timer failure](initial-hosted/README.md) and [rebuilt archive and failed twelve-hour qualification](hosted/README.md).

The [recovery rebuild](recovery/README.md) and [continuation rebuild](continuations/README.md) each have a separate manifest and qualification record.

This record describes the 12 local packages built from
`9d3909c418ffea70a92fc10ee1c45ff74da4f146` on December 15, 2026.
Use [build.json](build.json) and [SHA256SUMS](SHA256SUMS) together.
The [qualification record](qualification.json) identifies the archive, source
comparison, profile and test counts. A rebuild needs its own digest check and
qualification if any bytes differ. This record grants no publication approval.

## Sustained PostgreSQL result

Both runs used PostgreSQL 17.10 with four database CPUs, 2 GiB, fsync and
synchronous commits enabled. Both stopped measuring after the first complete
48-workflow window at or beyond six hours. The final backup, restore and
drain ran after measurement. The [RC2 audit](sustained.jsonl) records every
window and the backup, receipt and raw log hashes. The separate RC1 six-hour
failure is retained as the comparison in the qualification record. The earlier
[RC1 release evidence](../1.0.0-rc.1/README.md) remains unchanged.

| Measure | Published RC1 | Local RC2 | Required |
| --- | ---: | ---: | ---: |
| Measured workflows | 16,848 | 27,504 | 360 minutes minimum |
| Windows outside limits | 39 / 351 | 0 / 573 | 0 |
| Minimum workflows per second | 0.421 | 0.924 | ≥ 0.50 |
| Highest DAG p95, seconds | 28.86 | 17.00 | ≤ 25 |
| Highest ordinary p95, seconds | 10.47 | 7.55 | ≤ 25 |
| Governance storage, decimal MB | 1,704 | 648 | Observed |
| Database size, decimal MB | 2,534 | 1,987 | Observed |
| Archive restore, seconds | 58.05 | 24.17 | Included below |
| Restore through drain, seconds | 70.80 | 35.72 | ≤ 60 |

The final drain recorded 27,532 effects across 27,533 dispatch attempts and
zero reservations, queued or outstanding work, external outbox backlog,
active instances or active DAGs. Each size is the end of that run at its own
completed load. These are single-machine observations at the reference load.

## Governance recovery and compatibility

The host reads the provider head before reusing a validated snapshot. Across
versions it can reuse the exact byte prefix of a canonical release array.
The full reconstructed state and proof positions still undergo validation.
A purge, changed prefix or different JSON layout falls back to a full read.
PostgreSQL can compress large snapshots and share up to two ranges directly
with one group anchor. Retain all records and anchors.

A local profile used the same 6,318,547-byte RC1 snapshot at sequence 20,417
and compared the materialized state digest on every iteration. Across 25
measurements per mode, median decode and validation including the defensive
payload copy took 34.07 ms on RC1, 22.56 ms on cold RC2 and 3.13 ms on RC2
with matching history. Median thread allocations were 20.93, 26.81 and 7.58 MB,
respectively. Cold RC2 allocates more to establish the canonical prefix.
The warm profile exercised the decoder with a primed prefix. It excludes
database I/O and bypasses the same-version cache.

The public API and contract fixtures match RC1. Mixed-history tests replayed
259 records after reconnect, including full and shared RC1 records, and
checked exact bytes, checksums, contention and damaged storage. New compact
writes require RC2 readers. Fence older hosts and verify a full backup before
upgrading. To roll back, fence RC2, restore the pre-upgrade backup with its
matching RC1 build and reconcile subsequent effects. See the
[upgrade and rehearsal guide](../../../eng/qualification/PostgreSqlV1/README.md).

## Other local checks

- A fresh consumer restored all 12 packages. The compiled API, typed workflow,
  DAG, companion and eight offline publication checks passed.
- All 177 ordinary hosting cases, 107 governance cases, 43 fault controls,
  329 infrastructure checks and 49 strict OpenSpec checks passed. The suites
  overlap and their counts should be read separately.
- Both short restore rehearsals and all 20 [worker-loss trials](worker-loss.jsonl)
  passed. The [operator drill](operator-drills.jsonl) and [alert deliveries](local-alerts.json)
  covered loopback, including retry after HTTP 503. A real deployment still
  needs its own access and notification checks.
- This local build has no hosted cross-platform or native qualification.
  Keep the archive and raw logs with the original checksums until promotion.
