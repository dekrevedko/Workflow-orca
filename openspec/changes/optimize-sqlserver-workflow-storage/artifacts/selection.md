# SQL Server continuation head selection

**Keep the existing worker ranking.** Neither challenger met the [predeclared limits](protocol.md). Grouped minimum helped a concentrated backlog but increased the dispersed median by 33% and its p95 by 25%. The ordered prefix reduced dispersed work but increased the hot median by 11% and its p95 by 20%. Each failed a required distribution independently. No combination advanced.

## Reproduce

Run [selection.py](lab/selection.py) from the repository root with Python 3.11 or later, Docker and the local SQL Server 2022 image pinned by ID in the script. A successful run replaces [selection.json](selection.json). The runner creates a disposable network-isolated container and uses the bundled sqlcmd through loopback. It removes that container on exit.

~~~sh
python -B openspec/changes/optimize-sqlserver-workflow-storage/artifacts/lab/selection.py
~~~

The model isolates the [worker continuation head ranking](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowRecords.Selection.cs#L169) at e5b6bb57 on SQL Server 16.0.4255.1. Each shape materializes a synthetic 32,768-row fixture. It populates the candidate table once per control with the provider's candidate columns, then selects eight distinct heads. The table variables retain the existing keys and head index. No join hints, plan forcing or production changes. Sessions used the administrative fixture, READ COMMITTED, RCSI off, a 5 s lock timeout and a 10 s sqlcmd query timeout.

- Stock ranks by worker turn then the character representation of the record GUID within each stream, before ordering the heads by the same pair.
- Minimum finds each stream's minimum turn, then the lowest sort ID **among ties at that turn**, and joins back to recover the original row. A minimum on each column independently can combine two different rows.
- Prefix ranks the first 64 eligible candidates. With fewer than eight distinct heads, it discards that result and recomputes the full ranking. Prefix timings include that fallback.

The hot and mixed fixtures concentrate most of the first half on one stream. The hot tail cycles through 256 streams and the mixed tail has distinct streams. The dispersed case uses distinct streams except for the explicit controls. Each arm had three warmups and 18 measured samples with rotating order on each distribution.

## Timing and plans

Each cell gives median and nearest-rank p95 milliseconds. With 18 samples, p95 is the largest sample. Server clock readings cluster in roughly 4 ms increments. These times support a rejection screen only.

| Distribution | Stock | Minimum | Prefix with fallback |
|---|---:|---:|---:|
| Hot | 36.81 / 40.91 | 12.26 / 16.37 | 40.88 / 49.06 |
| Dispersed | 12.26 / 16.41 | 16.35 / 20.51 | 4.09 / 8.17 |
| Mixed | 36.77 / 40.90 | 16.32 / 16.51 | 40.89 / 49.11 |

The JSON retains samples in microseconds and separately executed actual plan summaries. Node tuples give physical operator, actual rows, executions and logical reads summed across threads. The stock plan scanned the candidate table once. The grouped minimum plan scanned it twice. Across all shapes the plans reported 465 and 914 total logical reads respectively. On the hot fixture the separate stock plan reported two spill warnings and the minimum plan one. The prefix plan measures just the initial statement. In the concentrated cases, the 64 eligible rows supplied only two heads, 100 and 98. Full fallback added six later streams, starting at 16388. A prefix-only result would leave six slots unused.

## Correctness and limits

All 225 head lists matched an independent Python walk of the full order. Each group of four rows shared a turn and reversed GUID string order relative to ordinal. Cases covered 80 incompatible leading rows, target mismatch, writer and reader versions, trailing spaces in destination, wrong lane, stale store, partition, role, delayed eligibility, a missing witness member, an untagged head and a missing-activation repair owner. The missing-activation owner remained separately visible on both empty and nonempty selections. The controls included no compatible activation, then clock ticks 0, 1, 2 and 0. The stream with two leased siblings remained blocked at tick 1. At tick 2 the selected head had no lease itself but its full sibling set retained the latest expiry of 2. Rolling back to tick 0 excluded the stream again.

Projection and filtering ran outside the measured section. Witness gaps and worker proof were modeled as input fields. This cannot certify real locks, authoritative payload validation, repair writes, after-wait revalidation, clock rollback inside a transaction, extra rounds, settlement, CPU or allocation budgets. Keep the existing live membership witness, authority pins, full sibling expiry, repair, attempt and recovery behavior. See the [provider controls](controls.md) for independent tests. The earlier [ordered anti-join timeouts](measurements.md) remain separate failures.

Three setup attempts failed before measured queries ran. Default hostname resolution did not work inside the isolated container, the startup log appeared before login was ready, and the metadata query needed an explicit SQL variant conversion. The runner now uses loopback, waits for a successful readiness query and converts the version explicitly. No failed selection is retried and no query timeout was increased.
