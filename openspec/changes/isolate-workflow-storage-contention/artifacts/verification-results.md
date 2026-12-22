# Local verification and activation

The local integration branch can advance only to the complete reviewed candidate. The package remains experimental on SQL Server. No package is published. No deployment or production data is changed by this checkpoint.

## Scope and evidence

The Release runs below used SDK 10.0.403 with real PostgreSQL 17 and SQL Server 2022 containers for native cases. Counts refer to executed cases. The runs span checkpoints. No single CI run or release qualification is implied. See [workload data and limitations](qualified.md), [candidate checks](candidate.md) and the [conversion procedure](cutover.md).

| Surface | Results |
| --- | --- |
| InMemory and shared provider certification | 497 passed. The separate concurrent resize measurement passed. |
| PostgreSQL | 472 passed. Another 15 DAG maintenance tests passed with the maintenance build. The concurrent resize measurement passed separately. |
| SQL Server | 546 passed across 133 certification, 163 resource and governance and 250 other tests. This includes every executed case in the prior 545-case run plus the allocator regression. The earlier multi-pool owner-change and companion terminal report failures both passed. Concurrent resize also passed separately. |
| SQL Server maintenance | 100 passed, comprising 73 offline conversion cases and 27 DAG verification and repair cases. Two earlier invalid test savepoints were corrected and the corresponding cases rerun. |
| Durable engine | 423 passed. With an external artifacts directory six tests could not find the source or archived old-writer bytes. Rebuilding under the repository restored those exact inputs. |
| Hosting | 212 normal cases passed. The explicit run passed 58 and skipped six child-process entry points. |
| Integration | 416 passed in the normal run. The explicit PostgreSQL invoice batch with worker loss passed separately. The unattended protected load case remains skipped under issue #77. |
| Public consumers | All eight local-feed fixtures built, including both server providers and the custom provider host. All 12 current-source packages built with the Release solution and the provenance comparison changed only the provider abstractions and three providers. |
| Developer surface | 329 green and infrastructure cases passed. The early source ledger and task crosswalk failures were corrected and rechecked. Fourteen historical expected-red scenarios are excluded from the green count. |

The ordinary SQL Server repeat used three disjoint filters. One selected the SqlServerProviderCertificationTests class, one selected classes with SqlServerResource or SqlServerGovernance in their qualified name, and the third excluded those three patterns. Compare the executed TRX case names as multisets to retain repeated names.

The ordinary suites use the repository's default discovery. Standalone worker methods require their parent harness and are excluded from independent test counts. The opt-in resize cases used six hosts and 36 management calls. They are diagnostics, with no production throughput claim. The release-only endurance campaign and file-provider certification are out of scope.

## Native fault and deployment coverage

- At `cea5fddb` both provider lanes completed P01–P05. The P01–P04 evidence controls passed on both. The promotion checks included negative mutations and passing runs before and after restoration. Source controls for response, restart and SQL lifetime passed. The P03 source mutation still matched the predecessor digest code and stopped. Its new anchor at `e799591f` produced the intended failures and both passing flanks on each server.
- At `e799591f` the frozen PostgreSQL P06 package rehearsal verified all twelve packages built from `2bb5e46c` at version `1.0.0-rc.p06`. P06 binding and P07 recovery on new feeds also passed. Historical versions are fixtures only. The final SQL Server head-selection fix has separate native and burst evidence.
- The SQL Server fail-closed checks include a recognized predecessor journal, wrong digest, partial schema, missing or replaced seal, another store's valid marker, altered native shape, unpublished import and previously opened handles. See [schema tests](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerSchemaTests.cs) and [conversion restart tests](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerConversionCoordinatorTests.cs).
- The [registration extension](../../../../src/OrcaCore.Providers.SqlServer/OrcaCoreSqlServerProviderServiceCollectionExtensions.cs) gives workflow, timers, catalog, diagnostics, pool and governance access the same physical store. Hosted readiness and direct operations converge on schema initialization. Operations pin the opened incarnation in the database. The maintenance-only converter cannot activate a normal host by creating the schema. The package has no rolling mixed-writer mode.
- The populated rehearsal uses a physical backup and restore, a separately supplied manifest, a read-only source, disabled writers, independent DAG heads and turn limits, interrupted copies, reconciliation and inspection after a lost publication reply. Retain both copies on uncertainty. Recovery after new acceptance must account for every effect before restoration.

## Recheck

Run from the repository root. Restore the solution and provide Docker before testing. Run ordinary tests directly under the checkout so the repository-relative guards can locate their fixtures. The SQL Server filters in the local repeat split one test assembly by class, without changing test code or limits.

~~~powershell
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
dotnet build OrcaCore.slnx -c Release -warnaserror
foreach ($project in 'ProviderCertification','Providers.PostgreSql.Tests','Providers.SqlServer.Tests','Engine.Durable.Tests','Hosting.Tests','Integration.Tests') {
    dotnet test "tests/OrcaCore.$project" -c Release --no-build
    if ($LASTEXITCODE) { throw "Test failure in $project" }
}
dotnet tests/OrcaCore.Hosting.Tests/bin/Release/net10.0/OrcaCore.Hosting.Tests.dll -explicit only
dotnet tests/OrcaCore.Integration.Tests/bin/Release/net10.0/OrcaCore.Integration.Tests.dll -explicit only -method OrcaCore.Integration.Tests.RealWorld.LoadRecoveryTests.InvoiceBatchesFinishAfterAWorkerVanishesMidRun
./tests/OrcaCore.DeveloperSurface.Guards/run-package-fixtures.ps1
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --filter 'Disposition=Green|Disposition=Infrastructure'
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release -p:DagMaintenance=true --filter 'FullyQualifiedName~SqlServerConversion|FullyQualifiedName~DagRunSqlRepairTests|FullyQualifiedName~DagRunSqlVerificationTests'
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release -p:DagMaintenance=true --filter 'FullyQualifiedName~DagRunSqlRepairTests|FullyQualifiedName~DagRunSqlVerificationTests'
openspec validate --all --strict
~~~

Use fresh checkouts for [native qualification](../../../../scripts/verification/provider_fault_qualification.py), [promotion](../../../../scripts/verification/provider_promotion_qualification.py), [binding](../../../../scripts/verification/provider_binding_qualification.py) and [recovery](../../../../scripts/verification/provider_recovery_qualification.py). These tools check the producer revision. Never run source mutation controls against a checkout with work in progress.
