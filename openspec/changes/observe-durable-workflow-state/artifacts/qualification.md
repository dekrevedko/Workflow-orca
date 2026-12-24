# Durable terminal observation evidence

## Contract and review

The [adoption record](post-gate-amendment.json) identifies the proposal, both synchronized blocks and the independently approved contract and implementation checkpoints. Adoption at `0a5144d0` changed seven of 37 tracked files across the two canonical trees, plus the source map. The [synchronization record](sync-openspec-provenance-2026-12-23.md) applies to all three checkpoints. The canonical record contains 369 rows, 97,919 UTF-8 bytes, SHA-256 `77be59a7b70393babea9fdab4043dfa1288fabdfb0a27a95529342ec018de813`, zero pending operations and semantic approval eligibility. Existing observability requirements in document 15 remain unchanged. Observation introduces no new telemetry, store schema, worker role or operating parameter.

The unimplemented member initially failed compilation on the base and typed handles. Review of the implementation identified two cancellation gaps. The added tests reproduced a caller token mismatch and a checkpoint call after a delayed history read returned. Both passed after the fixes in `ad54bcc9`. The public baseline gained one nonvirtual instance member. Removing that one line restores the previous digest. The exact local feed contains twelve packages. Only the source records for OrcaCore and OrcaCore.Engine.Durable changed.

## Behavioral checks

| Coverage | Evidence |
|---|---|
| Resultless start, replay, cold lookup, typed observation and five terminal statuses | [Observation tests](../../../../tests/OrcaCore.Engine.Durable.Tests/Facade/DurableOutputObservationTests.cs) use a real InMemory workflow and controlled projection substitutions for the status matrix. |
| No typed output access, writes or owner claims on successful observation | The [provider probe](../../../../tests/OrcaCore.Engine.Durable.Tests/Facade/DurableWorkflowFacadeTests.cs) allows only projection and start-history reads during observation of a completed typed instance. |
| Cancellation before finalization | The [in-flight step test](../../../../tests/OrcaCore.Engine.Durable.Tests/Facade/DurableLifecycleFacadeTests.cs) holds a step while the request is visible, then compares the eventual Cancelled result with the committed snapshot. |
| Caller isolation, shutdown, disposal, missing projections, read faults and delayed cancellation | The observer tests hold individual reads and verify timer and subscription cleanup. The [origin test](../../../../tests/OrcaCore.Engine.Durable.Tests/Facade/DurableStartTimestampTests.cs) verifies no failure checkpoint read after cancellation. |
| Unsupported mode and retirement | [Ephemeral tests](../../../../tests/OrcaCore.Engine.Ephemeral.Tests/Failures/OriginalStepFailureTests.cs) exercise retired and current handles, pre-cancellation and the existing settlement receipt. |
| Independent services and cold recovery | [PostgreSQL](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlTerminalTests.cs) and [SQL Server](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerTerminalTests.cs) each passed twice against real containers. The [shared test](../../../../tests/OrcaCore.ProviderCertification/DurableTerminalCertification.cs) disposes the creators, opens a separate observer and explicitly pumps another worker. It verifies the worker-owned WF-WAIT-AMBIGUOUS rejection and successful completion by direct event, compares both snapshots with committed queries and reopens after completion. |

## Controlled observation costs

The same fake clock, shared InMemory store, projection counter and host subscription inspection exercised each API. Values are independently asserted per API. Reads below are calls to the projection store, excluding setup. A projection read need not equal one database statement.

| Schedule | WaitForTerminalAsync | WaitForOutputAsync |
|---|---:|---:|
| Initial reads for 2,048 idle waiters | 2,048 | 2,048 |
| Additional reads after each one-second advance, twice | 2,048 | 2,048 |
| Total after cancellation and three more seconds | 6,144 | 6,144 |
| Additional retained subscriptions and outstanding reads after cancellation | 0 | 0 |
| One held read, 100 matching hints and ten seconds advanced | 1 outstanding | 1 outstanding |
| Additional reads when the held read returns | 1 | 1 |
| Total after unrelated hint and silent remote completion at the next tick | 3 | 3 |
| Additional retained subscriptions and outstanding reads after completion | 0 | 0 |

A waiter schedules one refresh after each pending read. Slow reads do not generate catch-up traffic. Independent waiters still scale linearly. The measurements establish scheduling and cleanup under controlled conditions. They do not establish database throughput or a one-second end-to-end latency guarantee. Real service providers in one process exercise independent notification hubs. Process crashes, network partitions, production scale and RC endurance are outside this run.

## Reproduction

Run with the repository SDK, Docker and the local verification feed. Infrastructure guards also cover the exact public API, executable behavior and canonical synchronization. The reviewed four regression tests remain independent of the new API.

```powershell
openspec validate --all --strict
python -B scripts/verification/check_resource_inputs.py
dotnet test tests/OrcaCore.Engine.Durable.Tests -c Release
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.Core.Tests -c Release
dotnet test tests/OrcaCore.Acceptance.Tests -c Release
dotnet test tests/OrcaCore.ProviderCertification -c Release --filter "FullyQualifiedName~Dag|FullyQualifiedName~Output|FullyQualifiedName~Observation"
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter "FullyQualifiedName~PostgreSqlTerminalTests|FullyQualifiedName~PostgreSqlEnvelopeLimitTests"
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter FullyQualifiedName~SqlServerTerminalTests
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~ProtectedCompositionTests|FullyQualifiedName~ColdRecoveryTests|FullyQualifiedName~DurablePostgreSqlApplicationJourneyTests|FullyQualifiedName~Dag"
dotnet run --project samples/OrcaCore.Examples -c Release -- --terminal
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --filter Disposition=Infrastructure
```
