# Observer measurements

## Environment

Product tree `ed1caad9de2a0af3f74abbedd7661f8d9c0f6671`, .NET SDK 10.0.403, Release, Windows, AMD Ryzen 9 9950X. Docker Desktop 29.9.3 reported 32 CPUs and 32.4 GB available memory. Each workload ran locally against one provider at a time. Image digests were `postgres@sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4` and `mcr.microsoft.com/mssql/server@sha256:e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56`.

## Redundant write attribution

Each acquire, append and release issued one subscription UPDATE per loaded subscription. At 1,000 stalled subscriptions each of those commands affected one row whose persisted values already matched. The table gives the fraction of total client elapsed time spent in these commands across the cohort. Each denominator covers 20 repeat appends or 21 fence operations.

| Provider | Repeat append at 100 | Acquire at 1,000 | Repeat append at 1,000 | Release at 1,000 |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 48.7% | 99.1% | 85.4% | 99.1% |
| SQL Server | 30.6% | 64.0% | 53.4% | 54.2% |

Both stress runs passed the 50% threshold for a scratch prototype. This measures unchanged assignments and synchronous database round trips. The database engine decides how many physical log or page writes follow each UPDATE. The first-usable-wake rule already held the stalled backlog at exactly one pending notification per subscription.

The diagnostic cohort passed all 11 cases on each provider, including the mixed acknowledge case. [PostgreSQL samples](baseline-profile/PostgreSql.jsonl) and [SQL Server samples](baseline-profile/SqlServer.jsonl). Run `python tools/measure-observer-cost/summarize.py <cohort-directory>` for the size breakdown.

## Uninstrumented comparison

The four timing cohorts ran in baseline A, prototype A, prototype B, baseline B order. Round A ran PostgreSQL first. Round B reversed the provider order. Each cohort passed 21 cases on each provider. Cells show the two independent rounds in milliseconds. Each repeated append p95 has 20 samples per round.

| Provider | Stalled subscriptions | Baseline repeat p95 A / B | Prototype repeat p95 A / B |
| --- | ---: | ---: | ---: |
| PostgreSQL | 0 | 53.1 / 52.1 | 55.3 / 55.8 |
| PostgreSQL | 1 | 58.9 / 55.4 | 55.1 / 55.6 |
| PostgreSQL | 10 | 58.3 / 59.8 | 55.4 / 55.9 |
| PostgreSQL | 100 | 105.9 / 105.3 | 52.0 / 55.0 |
| PostgreSQL | 1000 | 660.7 / 658.5 | 108.8 / 103.2 |
| SQL Server | 0 | 111.2 / 106.8 | 1,837.6 / 116.4 |
| SQL Server | 1 | 110.8 / 106.6 | 123.0 / 117.1 |
| SQL Server | 10 | 110.6 / 126.8 | 1,768.6 / 153.0 |
| SQL Server | 100 | 163.8 / 163.5 | 124.4 / 412.0 |
| SQL Server | 1000 | 843.2 / 704.0 | 849.3 / 308.7 |

The terminal measure pairs one terminal commit with its immediate remote claim and checkpoint read. At 100 subscriptions there are 11 independent pairs per round. At 1,000 subscriptions there is only one pair per round. The target at 100 was 250 ms.

| Provider | Subscriptions | Baseline terminal + read A / B | Prototype terminal + read A / B |
| --- | ---: | ---: | ---: |
| PostgreSQL | 100 | 69.6 / 76.9 | 17.9 / 22.4 |
| PostgreSQL | 1000 | 617.5 / 614.4 | 61.9 / 57.3 |
| SQL Server | 100 | 153.3 / 162.4 | 99.3 / 1,340.8 |
| SQL Server | 1000 | 667.6 / 801.7 | 161.2 / 140.9 |

At 1,000 subscriptions the following fence timings use median acquire/release across the 21 calls in the stalled cohort. First append is a single observation per round from the same 21-node stalled workload. The mixed repeat append is at ten subscriptions with nine notices acknowledged after each admission.

| Provider | Operation | Baseline A / B | Prototype A / B |
| --- | ---: | ---: | ---: |
| PostgreSQL | Fence acquire | 550.2 / 551.9 | 5.7 / 4.5 |
| PostgreSQL | First append | 1,126.6 / 1,104.4 | 628.3 / 659.7 |
| PostgreSQL | Fence release | 547.9 / 549.3 | 6.3 / 4.6 |
| PostgreSQL | Mixed repeat p95 | 65.9 / 63.8 | 60.4 / 61.0 |
| SQL Server | Fence acquire | 604.3 / 602.6 | 64.5 / 63.5 |
| SQL Server | First append | 848.4 / 695.5 | 632.4 / 234.2 |
| SQL Server | Fence release | 606.6 / 603.7 | 66.1 / 73.0 |
| SQL Server | Mixed repeat p95 | 110.3 / 136.1 | 127.9 / 189.6 |

## Decision

The scratch patch eliminated all unchanged subscription UPDATEs in both provider profiles. At 1,000 subscriptions PostgreSQL repeated-append p95 fell by more than 83% in each clean round. The PostgreSQL prototype also met both 250 ms working targets at 100 subscriptions. At zero subscriptions the PostgreSQL p95 increased by 2–4 ms across these cohorts. A first append at 1,000 still took 628–660 ms to create the initial notices. Subscription scanning and first fan-out still grow with the subscriber count.

SQL Server's stress medians improved from 674 / 679 ms to 145 / 138 ms. Its stress p95 increased slightly in A and improved in B, missing the requirement for a 20% improvement in both rounds. At 100 subscriptions the B prototype also missed both 250 ms targets. The slowest of its 11 terminal pairs spent 1,275 ms in the append and 66 ms claiming and reading. In A the zero-subscription control also had second-scale outliers. The measurements do not isolate the cause of those stalls.

Qualify the skip for production PostgreSQL. Keep the change experimental for SQL Server and repeat longer, interleaved SQL runs with an observer-free control and server wait/transaction-log measurements before enabling it there. The working population and thresholds are experiment inputs. These runs establish neither a subscriber cap nor a hosted end-to-end completion SLA.

All 24 named [wake, cleanup, and renewal checks](skip-races.json) passed with the scratch patch. An independent mutation deleted only the absolute-expiry comparison. On each database the expiry-only control then failed at the first sliding renewal. A fresh connection could no longer find the expected row at t+32 seconds. The unchanged control and the shortened renewal both pass on the actual prototype.

The workflow experiments independently exercised the existing bounded recheck and its linear read cost. [Workflow results](../workflow/README.md)
