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
