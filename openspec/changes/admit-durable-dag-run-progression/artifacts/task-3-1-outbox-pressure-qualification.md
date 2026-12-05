# Provider outbox pressure and observable gauges

Base `786e9d09`. Isolated stores commit four DAG runs, seven addressed
subscriptions and ordinary application outbox rows. The test checks real
claim ownership and each marked disposition. It verifies different exact
distributions for Pending, Retryable, Claimed and Poisoned rows:

| Lane | Pending | Retryable | Claimed | Poisoned |
| --- | ---: | ---: | ---: | ---: |
| Internal DAG ready and child-start | 3 | 2 | 4 | 3 |
| Addressed DAG observer | 1 | 1 | 3 | 2 |
| External application | 2 | 3 | 2 | 1 |

Provider statistics include the expected run, stream event and checkpoint
counts. Nonparallel wrappers publish one snapshot and scrape actual BCL
gauges with exact state tags. The aggregate outbox gauge excludes addressed
observer rows and records 5, 5, 6 and 4 respectively.

The Release build passed with warnings as errors, and the focused
pressure case passed on in-memory, PostgreSQL and experimental SQL Server.
Strict OpenSpec and the exact test-source crosswalk passed. The matrix
covers emitted start and ready rows. Join and cancel notice pressure,
stuck-run refresh, and active or retired mapper gauges remain distinct
checks under DG-P20 and DG-P23.
