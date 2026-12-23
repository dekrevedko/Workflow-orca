# Shorter parameterized record commands

**Reject.** Omit the delete or update fragment only when no input can take that branch. Keep the table variable, typed JSON extraction, full key checks, order, revision predicates, inserts and final affected-row check. No user input becomes SQL. The eligible statements are shorter but the additional SQL shapes have separate plan costs. Total bytes sent fell by less than 1% in all cells. No cell cleared the required 10% median handle gain.

## Comparison

Isolated [patch](short.patch) SHA-256 ca4428f6ac9f97e7ed1015a8591bbc97c5dd268e30ca61d2d7f50682cd0bba4c on [stock](baseline.md). See [per-cell samples](short.json) and [callers](short-account.json). Run [compare.py](lab/compare.py) with argument short to reproduce the relative differences. Positive percentages indicate increases. The [predeclared rule](protocol.md) applies independently to every pass. Each arm verified 120 starts including warmup.

| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux large1 | +0.00% | -0.14% | -0.75% | -7.74% | -7.42% | -5.10% | +1.38% |
| linux large2 | +0.00% | +0.00% | -0.23% | -50.63% | -49.80% | -2.18% | -9.02% |
| linux small1 | +0.00% | +0.03% | -6.69% | +23.82% | +22.84% | -6.79% | -1.15% |
| linux small2 | +0.00% | -0.07% | +1.89% | +5.72% | +5.51% | +0.00% | +0.04% |
| win large1 | +0.00% | -0.03% | +5.35% | -26.39% | -25.89% | -8.33% | -0.72% |
| win large2 | +0.00% | +0.03% | +1.48% | -20.75% | -20.25% | +4.55% | +2.79% |
| win small1 | +0.00% | +0.00% | -0.20% | +0.13% | -0.06% | +14.02% | -0.30% |
| win small2 | +0.00% | +0.00% | -0.12% | -14.26% | -14.05% | -8.33% | -0.06% |

## Correctness trial

Apply just this patch to e5b6bb57 plus the [transport tests](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerRecordTransportTests.cs) in a disposable checkout. The focused Release trial passed 15/15. It exercises independent transport values and malformed-input rollback alongside real provider operations on the candidate build. Verify metadata, key identity and clock behavior again on the unmodified path during final qualification.

~~~powershell
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter 'FullyQualifiedName~SqlServerRecordTransportTests|FullyQualifiedName~OutboxSelectionCoordinates|FullyQualifiedName~SqlServerProviderResponseFaultTests|FullyQualifiedName~OverflowInExtraMember|FullyQualifiedName~SqlServerStartIsolationTests|FullyQualifiedName~EmptyPollAfterFirstSettlement'
~~~
