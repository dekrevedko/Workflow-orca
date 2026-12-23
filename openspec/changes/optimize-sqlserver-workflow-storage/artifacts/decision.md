# SQL Server qualification decision

**Keep the current admission, write, selection and transport paths.** No optimization passed the [predeclared criteria](protocol.md). The [PostgreSQL decision](../../optimize-postgresql-workflow-storage/artifacts/decision.md) also retains its existing paths. Keep the common provider contract and measure implementations independently. Neither result authorizes a combination, deployment or change in support level.

## What the measurements mean

The [matched profiler](baseline.md) counted 185 client Execute calls through output, approximately 245 network trips, 22 asynchronous commits and 30 driver transactions per start. The separate reproduction of [122 filtered Query Store statements](measurements.md) uses another workflow and filter. These quantities cannot be substituted for each other. Client placement mattered even at fixed command counts. The experiment does not attribute the provider gap to a single cause.

| Isolated trial | Decision under AC-698 |
|---|---|
| [Shared admission and activation](pin.md) | Withhold. About 14% fewer trips, but Linux small pass one increased handle and output p95 by 16.54% and 15.11%. A single command also changes the [timeout boundary](budgets.md). |
| [Aggregate reservation, creation and read](aggregate.md) | Reject. The alias barrier received client timeout -2 instead of server error 51000. The candidate passed 27 of 28 focused checks. The original path passed the failing check after restoration. |
| [Append authority reuse](reuse.md) | Reject. Six fewer calls per start missed the 10% median handle target. Preserve the second check after waits. |
| [Grouped minimum and ordered prefix](selection.md) | Reject both. Grouped minimum regressed dispersed median by 33%. Prefix regressed hot p95 by 20%. Keep the full ranking and [sibling controls](selection-controls.md). |
| [Short commands](short.md) and [compressed transport](binary.md) | Reject both. Compression saved about 24% of sent bytes at 12 KiB. Neither cleared the handle target. |

The [shutdown pair](drain.md) produced correct outputs for both sets of 96 workflows. Two fresh reads agreed on all 480 dispatched records in the diagnostic arm. This bounds the observation window. It does not explain the earlier discrepancy. The [catalog and queue barriers](controls.md) distinguish blocked admission, unsupported prefixes and failed attempts. They do not identify the wait behind the historical overlapping prototype timeout. Keep these failures open as evidence against promotion.

## Compatibility and rollback

Relative to e827b4d9 the only production edits are in [WorkflowRecord.OrderedKeys](../../../../src/OrcaCore.Providers.SqlServer/Internal/WorkflowRecord.cs#L103). New internal occurrence keys use version 7 GUIDs in the existing D representation. [Retention coverage](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerOrderedKeyTests.cs) checks that existing version 4 occurrences and dispatch keys keep their original values. Preserve recorded order independently of GUID order. Do not rekey rows. No SQL schema, index, migration, stored format, public API, provider setting or PostgreSQL implementation changed.

SQL Server remains experimental. There is no new mixed-version authorization under PR-080 or PR-084. Before rollout or rollback, prove actual overlap safety for active leases, control and claims, or stop admission, drain and fence incompatible participants and reconcile outstanding work and ambiguous commits against persisted identities and receipts. Switch code against the same database, reopen and verify authority and recovery before resuming. Never rewind data or blindly retry an uncertain write. Do not deploy any lab patch. No SQLite implementation, deployment qualification or RC endurance claim is included.

## Validation and independent checkpoints

- Proposals 7a40c883 and [synchronized contracts](contracts.md) 80b9f231 precede PostgreSQL completion c1d76900. SQL Server checkpoints cover preflight e5b6bb57, controls e073f461, admission 09c18b81, aggregate 91e83d21, reuse 791e5e6b and selection and transport ac535092. Each received independent review before commit. The storage comparisons are local Docker screens, with no candidate advancing to production qualification.
- On the restored SQL Server path, Release executed 554 tests in one run. **552 passed and two timed out.** Four process worker entry points run through their controllers. The explicit concurrent resize diagnostic ran separately. The 100 Debug maintenance cases covering offline conversion, schema checks, reopens, stale rejection and DAG verification passed. Schema and conversion sources are unchanged. No timeout, retry or assertion was relaxed.
- `DagFacade_TypedDiamondAndParkedAdmissionSurviveProcessRestart` reached the final observer in diamond-resume, then exhausted the 90-second phase deadline. Two isolated runs passed in 42 and 43 seconds. The failed run did not capture sufficient persisted child or lease state to identify the cause.
- `ResourceOwnership_ProcessDeath` cut 2 timed out before the activation marker and before the requested process kill. The [sequence allocation](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowRecords.Write.cs#L119) reads integer offsets, independent of the generated occurrence keys. All four cuts and the concurrent sequence boundary check then passed together, including cut 2 in 33 seconds. The original database wait remains unknown. Both reruns used the same Release binaries and fresh fixtures. Neither repeat erases the first failure or proves a cause. If reproduced, capture the DAG tail, pending duties and leases, and SQL request, blocker and log waits before teardown.
- Shared Release checks passed Core 458, Durable including DAG 423, Ephemeral 739, Acceptance 44 and in-memory provider certification 497. See the [PostgreSQL ledger](../../optimize-postgresql-workflow-storage/artifacts/decision.md) for its Release partitions. Additional maintenance runs passed PostgreSQL 15 and in-memory DAG history 38. All three explicit resize diagnostics passed separately. Overlapping runs are not additive.
- The infrastructure rerun passed 329 after [source provenance](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/package-source-provenance.json) and declaration inventory reconciliation in 29eb5d15. The first run flagged stale test and package records. The intermediate run flagged the matching task 7.20 note. Existing retired dispositions and guard strength are preserved. Strict validation covers both provider changes and quality-and-verification. The whole corpus still reports two pre-existing length failures in isolate-workflow-storage-contention and durable-persistence-and-outbox. Retain the evidence in place until separately reviewed archival.

### Reproduction

From the repository root with Docker available, run these commands separately. The first full Release run overlapped maintenance and shared verification. Use the isolated commands to distinguish reproducibility from co-load. Do not infer causality from the placement.

~~~powershell
$project = 'tests/OrcaCore.Providers.SqlServer.Tests'
dotnet test $project -c Release
dotnet test $project -c Release --no-build --filter 'FullyQualifiedName~DagFacade_TypedDiamondAndParkedAdmissionSurviveProcessRestart'
dotnet test $project -c Release --no-build --filter 'FullyQualifiedName~ResourceOwnership_ProcessDeath|FullyQualifiedName~ConcurrentBatchesKeepEachIssuedTurnAndPreserveSiblingOrder'
dotnet test $project -c Debug -p:DagMaintenance=true --filter 'FullyQualifiedName~SqlServerConversion|FullyQualifiedName~DagRunSqlVerificationTests'
~~~
