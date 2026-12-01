# PostgreSQL DAG observer write qualification

[Final PostgreSQL-only build, certification and timings](qualification.md)

Product base `bc6f142b4381cf132b8584749f39727a52dd6805`. First production checkpoint `59d20639c419b9720aae1908f559c8304b9305c1`. The linked relational store snapshots loaded registration values only for PostgreSQL. Under the existing ownership lock, an exact match on subscription ID, run, recipient, cursor and absolute expiry bypasses the subscription UPDATE. SQL Server continues through its existing UPDATE/insert path.

## Reproduction

Use the repository .NET SDK and Docker. From the repository root run the following commands with fresh output directories. Each command builds and tests the actual revision in a disposable checkout. The benchmark driver and all three DAG workload source files are common to the revisions. The JSON metadata label `variant: baseline` means that the driver applied no prototype patch, including when measuring the promoted code.

```text
python tools/measure-observer-cost/measure.py --revision bc6f142b --output baseline-a
python tools/measure-observer-cost/measure.py --revision 59d20639 --output production-a
python tools/measure-observer-cost/measure.py --revision 59d20639 --provider SqlServer --provider PostgreSql --output production-b
python tools/measure-observer-cost/measure.py --revision bc6f142b --provider SqlServer --provider PostgreSql --output baseline-b
python tools/measure-observer-cost/measure.py --revision 59d20639 --races --output wake-races
python tools/measure-observer-cost/summarize.py baseline-a production-a production-b baseline-b
```

The recorded timing runs used the [original #52 fixture](../../README.md) with only the pinned checkout revision supplied externally. Each round used PostgreSQL 17 and experimental SQL Server 2022 on the same Docker Desktop host. Each provider ran alone during timing. The matrix covers 0, 1, 10, 100 and 1,000 stalled subscriptions on one DAG run, and a ten-subscription case in which one host drains nine subscriptions' notices. Run ownership, first append, repeat append, lease release, terminal append and immediate remote claim/read were timed individually. Remote claim/read excludes hosted pump scheduling. The provider clock stays fixed during timing so that subscriptions stay live. See [machine and image details](machine.json).

## First production checkpoint

All four cohorts passed 21 named cases on each database (168 in total). Each pair is round A / round B in milliseconds. Each repeat p95 is the 19th of 20 append samples in ascending order.

| Provider | Stalled subscriptions | Base repeat append p95 | Production repeat append p95 |
| --- | ---: | ---: | ---: |
| PostgreSQL | 0 | 52.8 / 53.6 | 55.7 / 55.4 |
| PostgreSQL | 1 | 57.5 / 56.1 | 55.2 / 55.7 |
| PostgreSQL | 10 | 58.4 / 59.0 | 54.5 / 55.1 |
| PostgreSQL | 100 | 105.5 / 106.6 | 57.3 / 54.6 |
| PostgreSQL | 1000 | 670.3 / 689.8 | 108.7 / 100.1 |
| SQL Server | 0 | 104.4 / 111.0 | 135.2 / 117.6 |
| SQL Server | 1 | 105.4 / 107.4 | 133.1 / 113.7 |
| SQL Server | 10 | 113.6 / 114.0 | 143.7 / 134.1 |
| SQL Server | 100 | 163.1 / 180.2 | 194.7 / 469.6 |
| SQL Server | 1000 | 727.6 / 809.2 | 4,039.6 / 1,405.2 |

At the working population of 100 subscriptions, terminal latency is the largest of 11 paired observations per round (nearest-rank p95). At the 1,000-subscription stress level each round supplies one terminal observation. Each pair sums the terminal append and the immediate remote claim and checkpoint read on that run.

| Provider | Stalled subscriptions | Base terminal + read | Production terminal + read |
| --- | ---: | ---: | ---: |
| PostgreSQL | 100 | 67.7 / 83.9 | 14.1 / 29.5 |
| PostgreSQL | 1000 | 609.1 / 616.5 | 58.7 / 56.8 |
| SQL Server | 100 | 131.9 / 148.3 | 391.1 / 272.9 |
| SQL Server | 1000 | 824.9 / 724.5 | 1,064.6 / 690.7 |

At 1,000 stalled subscriptions, acquire and release are medians of 21 operations. First append is a single observation from the same 21-node workload. The mixed repeat p95 is from the ten-subscription workload that acknowledges nine notices each time.

| Provider | Operation | Base | Production |
| --- | ---: | ---: | ---: |
| PostgreSQL | Lease acquire | 546.2 / 561.8 | 5.5 / 4.0 |
| PostgreSQL | First append | 1,123.9 / 1,154.5 | 622.3 / 588.8 |
| PostgreSQL | Lease release | 550.5 / 564.7 | 6.1 / 4.1 |
| PostgreSQL | Mixed repeat p95 | 61.9 / 64.0 | 60.7 / 60.2 |
| SQL Server | Lease acquire | 602.9 / 604.4 | 637.8 / 639.9 |
| SQL Server | First append | 698.9 / 904.9 | 3,276.2 / 3,881.0 |
| SQL Server | Lease release | 602.0 / 604.7 | 627.3 / 652.4 |
| SQL Server | Mixed repeat p95 | 114.8 / 118.6 | 137.9 / 129.1 |

## Decision after the first checkpoint

At 1,000 stalled subscriptions PostgreSQL's repeated-append p95 fell by 83.8% in A and 85.5% in B. At 100 subscriptions repeat p95 and terminal-plus-read p95 were below the 250 ms working target in both rounds. The zero-subscription control differed by at most 3 ms in these rounds. Creating the first notices for 1,000 subscriptions still took 589–622 ms.

SQL Server used the existing UPDATE path. At 1,000 subscriptions its repeat p95 was higher on the first production checkpoint in both rounds. The corresponding medians also rose at zero subscriptions, from 102.9 / 99.6 ms to 112.0 / 107.7 ms. The middle two intervals of the experiment contained both production runs. These observations and the absence of server wait or resource traces limit causal attribution.

The shared runtime implementation still performed a null check per SQL Server registration. The next checkpoint isolates the optimization at compile time so the SQL Server store can be checked directly against its original Release executable code. Timing evidence and executable equivalence answer different questions.
