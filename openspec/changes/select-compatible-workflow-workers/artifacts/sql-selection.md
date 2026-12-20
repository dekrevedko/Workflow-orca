# SQL Server worker selection

SQL Server remains experimental. These measurements use the .NET 10.0.403 SDK in Release and a fresh SQL Server 2022 Testcontainers database. The provider retains its workflow document, serialized document writers, five-second lock timeout, ten-second transaction budget and authority-before-workflow append order. No migration or SQL Server migration digest changed.

## Reproduction

Run from the repository root with Docker available.

```powershell
dotnet test tests/OrcaCore.Providers.SqlServer.Tests/OrcaCore.Providers.SqlServer.Tests.csproj -c Release --filter "FullyQualifiedName~SqlServerWorkerSelectionTests|FullyQualifiedName~DagScheduler_PublicRemoteCancellationRetiresLiveLane" --logger "trx;LogFileName=selection.trx"
```

The measured run passed four worker selection tests and the remote DAG cancellation regression. A subsequent review added the foreign-partition and residual-activity case, plus stale-incarnation settlement checks. The timings below are from the five-test run before those additions.

## Observations

| Exercise | Wall time |
| --- | ---: |
| Forward inbox, due retry and expired-owner discovery combined, 4,096 unsupported entries ahead of two eligible entries, page size one | 9,810.67 ms |
| Two simultaneous continuation claims using 1 and 257 keys, 4,096 unsupported entries, page size one | 5,757.46 ms |
| Same race for workflow-event publications | 2,072.19 ms |
| One writer key, 2,048 unsupported publications and one eligible item | 1,284.14 ms |
| Two contenders using 4,097 writer keys for the same released item | 506.79 ms |

The large fixture bulk-loads synthetic metadata and a state document assembled by the provider state engine. Two independent service providers then exercise the real SQL selection and claim paths. Both eligible rows received attempt one. The earlier version retained its original retry count, pending intents and unclaimed outbox entries. Restoring support selected the first older entry immediately. The dedicated lock-timeout test held the workflow application lock, observed a failed contender and verified the next claim still had attempt one. Expiry, reassignment and stale release were checked against the exact attempt.

The initial full-document claim attempt timed out waiting behind another worker under skew. Filtered claims now read and replace only the outbox array under the same workflow lock. They join continuation IDs to current authority metadata, using ordinal comparisons and exact lengths. SQL recovery applies partition, control, deadline, live activity and executor requirements before the page limit. Missing activation repair runs in a separate transaction with a wrapping cursor. Repair alone cannot authorize a claim.

Inbox and diagnostics still read the shared workflow document. SQL Server still scans and rewrites the outbox array on a successful filtered claim. These one-off local measurements include client and database work on a shared machine, so they establish correctness under the tested load only. They provide no throughput guarantee, migration qualification, or production-scale certification. Broader regression totals and post-review reruns are tracked separately.
