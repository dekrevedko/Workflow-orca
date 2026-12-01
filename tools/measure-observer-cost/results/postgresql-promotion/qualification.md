# Final PostgreSQL-only build

The final product revision is `f81a9a07d6e5b1ea173ae66a4a9b9846e7fe8b83`, based on `bc6f142b4381cf132b8584749f39727a52dd6805`. PostgreSQL alone defines `ORCACORE_POSTGRESQL_DAG_STORE`. It snapshots the registration rows under the run lock and skips a subscription UPDATE if its ID, run, recipient, cursor and absolute expiry match the persisted values. The compile-time split keeps that snapshot, parameter and loop condition out of SQL Server. Both providers still use the existing wake, claim and transaction rules.

The [first production measurement](README.md) motivated this split. SQL Server had higher measured tail latency in two rounds even when its original write policy was selected at runtime.

With 1,000 stalled subscriptions on one DAG, PostgreSQL repeated-append p95 fell from 758.8 ms on master to 98.4 and 103.3 ms in the two final rounds, an 86–87% reduction. At 100 subscriptions it fell from 105.9 ms to 55.2 and 57.2 ms. The first append at 1,000 still created the notices and took 586–588 ms in the final runs. These measurements support the PostgreSQL write skip for repeated appends. They measure one writer on one run and do not establish a deployment-wide latency bound.

SQL Server repeated-append p95 at 1,000 was 719.4 ms on master and 719.3 and 739.5 ms in the final rounds. Its compiled method bodies and database-side UPDATE counts independently confirm that it kept its existing write path. [Reference samples](baseline-c/) · [Final round A](final-a/) · [Final round B](final-b/)

## Reproduce the final qualification

Build Release from the two named source commits using the repository SDK. Run the real PostgreSQL regression `DagObserverUpdates_OnlyWriteChangedRegistrations` and run the following commands from the repository root. Each run needs a fresh output directory. Both the reference and final benchmark use the same #52 fixtures and ship the normal product code.

```text
python tools/measure-observer-cost/measure.py --revision f81a9a07 --races --output final-wake-races
python tools/measure-observer-cost/measure.py --revision f81a9a07 --output final-a
python tools/measure-observer-cost/measure.py --revision bc6f142b --provider SqlServer --provider PostgreSql --output baseline-c
python tools/measure-observer-cost/measure.py --revision f81a9a07 --provider SqlServer --provider PostgreSql --output final-b
python tools/measure-observer-cost/summarize.py final-a baseline-c final-b
```

The PostgreSQL regression counts both executed statements and affected rows with a native statement trigger and transition table. It checks an identical renewal, same-cursor sliding expiry, a fenced acquire/append/release, and a cursor advance at unchanged expiry with another registration present. A separate connection reads the committed cursor and expiry of each registration. The #52 controls also check shortening a lease, foreign-recipient rejection, unsubscribe and claim fencing.

## SQL Server executable equivalence

A fresh Release build at the exact final source revision was compared with the SQL Server provider built from `bc6f142b`. All 1,563 methods with bodies matched byte for byte, including local-variable signatures, generated async state machines and 241 exception clauses. Type, field and method metadata, and the embedded migration also matched. The files have different build identities. The earlier runtime-guard build failed the same comparison in the two affected async methods.

The compact check uses the Windows SDK IL disassembler and compares token-resolved instructions, raw operands and exception regions. It accounts for the build revision, module identity and process load address. Run it against the Release provider DLLs from separate checkouts. [Reproduction script](Verify-SqlProviderListing.ps1) and [exact comparison results](sql-executable-equivalence.json).

## Database-side UPDATE counts

Test-only statement triggers inspected the old and new rows in a separate, untimed run against the final binaries. For each provider, 11 cases covered 398 acquire/append/release operations, nine expiry-only renewals and four terminal claim/reads. Every tested shape retained its expected wake backlog. The four measured terminal claim-and-read pairs issued zero subscription UPDATEs.

| Database | Statements / affected rows during acquire, append and release | Statements / affected rows during nine renewals | Registration values changed by renewals |
| --- | ---: | ---: | ---: |
| PostgreSQL | 0 / 0 | 9 / 9 | 9 |
| SQL Server | 75,067 / 75,067 | 2,232 / 2,232 | 9 |

The nine renewals are positive controls. PostgreSQL updated only the renewed registration. SQL Server updated the loaded registration set according to its original policy. Counts describe SQL statements and matched rows. Physical I/O was outside this measurement. [PostgreSQL counters](native-audit/PostgreSql.counts.jsonl) and [SQL Server counters](native-audit/SqlServer.counts.jsonl).

To rerun the [native counter probe](native-audit/native-attribution.py), pass the repository checkout as `--runner`, the full final product commit as `--revision`, an unused `--output` directory and the absolute path to the pinned SDK executable as `--dotnet`. The probe adds triggers only in the disposable certification fixtures.

## Qualification on the final source

The Release solution build with warnings as errors produced zero warnings and zero errors. All 12 packages were packed and checked against the source record. The following counts come from the completed test records.

| Suite | Passed | Not executed |
| --- | ---: | ---: |
| Core | 408 | 0 |
| Ephemeral | 477 | 0 |
| Durable | 158 | 0 |
| Hosting | 127 | 42 |
| Acceptance | 37 | 0 |
| In-memory provider certification | 162 | 0 |
| PostgreSQL provider | 174 | 1 |
| SQL Server provider | 144 | 1 |
| Integration | 11 | 0 |
| Infrastructure | 323 | 0 |

The standard Hosting lane excludes opt-in database restart/process probes. Each relational project also excludes its opt-in governance resize performance test. The repository benchmark smoke suite passed. There were no failures in these suites.

All 24 extended wake/expiry checks passed (6 in memory, 9 PostgreSQL, 9 SQL Server), including cursor-before-append, append-before-cursor, both relational acknowledgement orderings, claim lease/history, collision rollback and cleanup. The separate PostgreSQL statement/row regression passed in the real provider suite and failed on the base with two additional statements and two additional row writes on an identical registration. [Exact wake case identities](wake-certification.json).

## Final uninstrumented benchmarks

The order was final A, fresh base C, final B. The two final rounds share the single intervening reference C. Each of the three cohorts passed 21 independent provider-fixture cases on each database (126 cases total). [Earlier base A/B and intermediate comparison](README.md) supply two further reference rounds on the same host. All five subscriber populations run on one DAG with a fixed transaction clock. Per round, repeat p95 is the 19th of 20 repeated appends. Times are in milliseconds.

| Provider | Stalled subscriptions | Base C repeat p95 | Final A repeat p95 | Final B repeat p95 |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 0 | 54.5 | 53.8 | 55.1 |
| PostgreSQL | 1 | 52.5 | 55.9 | 52.6 |
| PostgreSQL | 10 | 61.4 | 55.4 | 52.7 |
| PostgreSQL | 100 | 105.9 | 55.2 | 57.2 |
| PostgreSQL | 1000 | 758.8 | 98.4 | 103.3 |
| SQL Server | 0 | 106.3 | 104.1 | 107.0 |
| SQL Server | 1 | 107.2 | 110.6 | 110.1 |
| SQL Server | 10 | 117.9 | 110.0 | 114.6 |
| SQL Server | 100 | 163.8 | 165.1 | 164.2 |
| SQL Server | 1000 | 719.4 | 719.3 | 739.5 |

The terminal measure pairs each terminal append with its immediate remote claim and checkpoint read. At 100 subscriptions this is the largest of 11 pairs (nearest-rank p95). At 1,000 there is just one pair per cohort. It excludes scheduler latency and dispatch to end-user callers.

| Provider | Stalled subscriptions | Base C terminal + read | Final A terminal + read | Final B terminal + read |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 100 | 70.4 | 13.4 | 13.5 |
| PostgreSQL | 1000 | 595.7 | 63.0 | 63.9 |
| SQL Server | 100 | 161.0 | 165.7 | 139.9 |
| SQL Server | 1000 | 826.0 | 823.4 | 674.3 |

Lease acquisition and release show the median of 21 calls at 1,000 stalled subscriptions. First append is the first admission of the 21-node workload. Mixed repeat p95 is the ten-subscription case in which one recipient acknowledges nine notices after each append.

| Provider | Operation | Base C | Final A | Final B |
| --- | --- | ---: | ---: | ---: |
| PostgreSQL | Lease acquire | 562.2 | 4.1 | 4.1 |
| PostgreSQL | First append | 1,137.2 | 587.7 | 586.1 |
| PostgreSQL | Lease release | 559.6 | 4.3 | 4.1 |
| PostgreSQL | Mixed repeat p95 | 65.9 | 62.1 | 63.7 |
| SQL Server | Lease acquire | 614.2 | 614.4 | 613.0 |
| SQL Server | First append | 721.6 | 694.4 | 802.4 |
| SQL Server | Lease release | 615.6 | 611.7 | 614.9 |
| SQL Server | Mixed repeat p95 | 115.6 | 120.2 | 120.1 |

## Durable workflow wait control

Two adjacent rounds ran the #52 workflow wait fixture on the exact final revision, in opposite provider order. The SQL observer optimization applies to DAG storage. This control measures the separate public durable workflow output wait with one observing host, one pending instance and a pool of 16 connections. The fake clock releases all waiters at the same tick. A steady value is the median of five synchronized pending ticks. The terminal measure is one tick-to-last-caller observation per round. All 16 provider/round/population cases passed.

| Provider | Waiters | Steady tick ms (A / B) | Terminal tick ms (A / B) |
| --- | ---: | ---: | ---: |
| PostgreSQL | 1 | 1.3 / 1.4 | 3.5 / 4.2 |
| PostgreSQL | 10 | 1.8 / 1.8 | 3.3 / 3.4 |
| PostgreSQL | 100 | 12.0 / 12.0 | 18.9 / 18.5 |
| PostgreSQL | 1000 | 123.7 / 129.5 | 340.4 / 330.5 |
| SQL Server | 1 | 0.8 / 0.9 | 2.0 / 2.1 |
| SQL Server | 10 | 10.4 / 9.4 | 3.0 / 3.2 |
| SQL Server | 100 | 11.0 / 10.8 | 24.1 / 27.1 |
| SQL Server | 1000 | 89.5 / 92.4 | 211.4 / 265.2 |

Each pending tick performed one projection read per waiter. The terminal tick performed one projection read and one checkpoint read per waiter. [Workflow fixture and original protocol](../../workflow/README.md) · [Final workflow samples](final-workflow/)
