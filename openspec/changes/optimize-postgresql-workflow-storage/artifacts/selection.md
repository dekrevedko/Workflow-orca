# Continue-only worker discovery

**Keep the existing selector.** Both alternatives missed the [selection limits](protocol.md). At 65,536 rows the prefix improved the dispersed median by 25% but raised the hot median by 39%. Per-stream seeks reduced the hot median by 38% but tripled the dispersed median. Each also exceeded the 10% p95 regression limit on at least one fixture. No candidate advanced to combined trials or deployment.

## Reproduce the diagnostic

Run from the repository root with Python 3.11 or later, Docker and the pinned local PostgreSQL 17 Alpine image. The script overwrites [selection.json](selection.json) after a successful run.

~~~sh
python -B openspec/changes/optimize-postgresql-workflow-storage/artifacts/lab/selection.py
~~~

[The script](lab/selection.py) applies the [real migration](../../../../src/OrcaCore.Providers.PostgreSql/Migrations/001_initial.sql) to its own network-isolated container and removes it afterwards. PostgreSQL 17.10 used READ COMMITTED and existing indexes. The server enforced 5 s lock and 10 s statement and transaction ceilings. Calls used local psql over a Unix socket. Other correctness tests shared the Docker host. These are diagnostic times for the read-only head selection stage with synthetic authority payloads.

Each fixture used a fresh session. Each query shape reused a prepared statement through empty, one-match, advanced-time and default-time selections. In the last cell, three warmups preceded 32 measurements per arm with rotating order. Reported times include psql request and response. The independent Python reference predicted whether the prefix would yield eight distinct streams. Every short prefix incurred a second complete stock execution. The table sums those two request durations, excluding any branch overhead. The first result was discarded. The script checked every ordered ID in all 619 executions, including preliminary controls and fallback invocations. No query failed or timed out.

## Results

Each pair gives median and nearest-rank p95 milliseconds. The threshold was a median reduction of at least 15% on both large hot and dispersed workloads.

| Rows and distribution | Full DISTINCT ON | Prefix 64 with fallback | LATERAL |
|---|---:|---:|---:|
| 1,024 hot | 1.983 / 2.344 | 3.608 / 4.412 | 1.981 / 2.877 |
| 65,536 hot | 39.871 / 46.784 | 55.469 / 63.279 | 24.713 / 31.576 |
| 65,536 dispersed | 91.723 / 160.707 | 68.539 / 89.472 | 278.723 / 357.744 |
| 65,536 mixed | 63.404 / 71.112 | 102.894 / 110.384 | 136.803 / 165.980 |

The stock arm models the [existing worker head ranking](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.ContinuationClaims.cs) restricted to one kind and eight heads. The prefix selects the first 64 eligible rows in total order before deduplicating. In both hot and mixed cases, one stream occupies most of the first half, leaving three heads in the prefix. Hot then cycles through 256 streams. Mixed and dispersed use distinct streams in their tails. The seek arm enumerates complete eligible authority keys each time, probes the tagged worker index and merges eligible untagged records before ranking in one statement.

The JSON contains the normalized source hashes, samples, expected heads, generic and custom plan counts in that order, and a separate EXPLAIN ANALYZE summary per statement. Node tuples contain operation, index or relation, actual rows per loop and loops. The large hot seek executed 264 worker index scans. The dispersed seek executed 65,530 with 259,405 shared buffer hits across its plan, against 3,298 hits for stock. The large hot stock and prefix statements switched to generic plans after five custom executions. All dispersed statements retained custom plans. Prefix plan counters exclude the fallback, whose plan is listed under stock.

## Correctness boundary

The oracle checks equal worker turns ordered by record ID, execution and reader versions, partition, target, writer key, kind, destination, stale incarnation, untagged heads, due retry and live sibling exclusion. Advancing the clock to equality admits both the deferred retry and the expired head. A version with no eligible binding must return empty.

No arm publishes a lease or runs a worker. Production must retain the selector guard, locked head and membership checks, complete refill before extras after a locked head, full-stream extras, fresh provider time, generation and recovery checks. Read-only plans cannot establish these properties. End-to-end CPU, allocation, client trips, cancellation, timers, recovery and mixed-build compatibility remain unmeasured for these rejected candidates.
