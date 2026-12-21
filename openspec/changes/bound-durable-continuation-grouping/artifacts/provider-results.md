# Provider selection checkpoint

The base is f8ef86cf. Tests ran on .NET 10.0.403, Release. Each engine first failed the shared certification without the store capability marker. The InMemory regression tests also reproduced a displaced peer and a partial claim before checked staging. Run the following classes with the provider test configuration and a fresh database per relational fixture.

| Provider | Reproduction filter | Boundary |
|---|---|---|
| InMemory | WorkerSelectionTests, InMemoryContinuationClaimTests, ContinuationClaimBudgetTests, ContinuationRefillTests, ContinuationDrainTests | Same-store clients, retained corrupt target, legacy proof, checked overflow, conditional settlement and expiry. 21 passed. |
| PostgreSQL | PostgreSqlWorkerSelectionTests, PostgreSqlContinuationClaimTests | Separate connections, locked prefix, legacy and conflicting targets, activation repair and bounded selection. All four new scenarios and all nine combined selection and continuation tests passed. |
| SQL Server | SqlServerWorkerSelectionTests | Separate clients, retained state on restart, locked authority, interrupted claim and checked overflow. All five new cases passed. |

Review caught a gap in PostgreSQL append. A continuation with a future retry time or a different destination lost that constraint at insertion. The new shared regression reproduced two rows instead of one, using only normal appends. The correction uses the existing retry and destination columns.

The shared [certification](../../../../tests/OrcaCore.ProviderCertification/GroupedContinuationCertification.cs) exercises opt-in claims and ordinary competition. An older worker that cannot enforce exclusion by stored stream must be drained and fenced before overlap. No store-format migration is introduced.

## PostgreSQL plan sample

PostgreSQL 17, warm EXPLAIN ANALYZE of the claim statement with 4,112 streams and eight records each. The request allowed eight distinct heads, eight extras, three per instance and sixteen rows total. The plan scanned the queue, selected ordered distinct keys, locked the base rows with SKIP LOCKED, then ranked extras for the selected heads. Both executions locked eight heads and eight extras and updated sixteen rows without temporary spill.

| Eligibility | Planning ms | Execution ms |
|---|---:|---:|
| 4,096 incompatible streams | 3.440 | 5.538 |
| All eligible | 3.564 | 21.842 |

These are single observations. Sorting and scanning a deep eligible backlog remain costs. End-to-end performance and the scheduler are separate checkpoints.

## Regression boundary

A broader ProviderCertification run found 11 failures in protected restart and settlement. The exact preceding f8ef86cf export also failed those 11 cases in a 35-case rerun. The six settlement schedules failed on both relational providers. All 35 passed on the pre-scheduling e3cbc598 export. Keep these failures visible during scheduler verification.
