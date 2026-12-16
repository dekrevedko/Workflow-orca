# Confirmation and quarantine

Use [Invoke-EngineChecks](../README.md) with Properties -Extended and
Schedules from the repository root. The FsCheck histories acquire one to
five full pools, queue a second workflow, race two confirmation IDs,
replay confirmations and try the winning ID against the successor's token.
Each pool must retain exactly its capacity in a new generation owned by
the successor. Independently damaged receipts must fail the production
quarantine guard. The control replaces full ticket comparison with ticket
ID membership alone. It must fail and shrink on changed generation.

Strict Coyote runs 100 paths over a two-pool instance of that harness
and requires each caller to win at least once. These calls use the in-memory
provider with real release evidence. The obligation passed to the engine
guard is synthesized from the request. The process-restart certification
below exercises the separate workflow publication step on real databases.

[Lease.lean](../../lean/Orca/Lease.lean) proves per-pool unit conservation,
stability of the first release, complete group matching, guarded publication
and replay idempotence. Each ticket atom denotes an entire immutable ticket.
The model starts with a complete grant and abstracts from how the provider
discovers it. Its publication rule covers a fresh quarantine. Legacy repair
of an already published wrong ID belongs to the existing confirmation suite.

[LeaseRepair](../../tla/LeaseRepair/LeaseRepair.tla) explores two single-unit
pools, two workflow identities and competing confirmation IDs. One crash
clears discovered revisions and retains governance receipts. Repair progress
requires weak fairness for rescanning and publishing, with bounded revision
changes. A crash witness reaches both repaired tombstones. Removing fairness
permits stalled recovery. Other controls drop version or owner checks, reuse
a confirmation or release twice. This models logical steps, without a physical
database transaction or a proof of arbitrary cluster liveness.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/LeaseRepair -ModuleName LeaseRepair
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/lease-confirmation-race -ModuleName LeaseConfirmationRace -CheckLivenessAtEnd
dotnet test tests/OrcaCore.Hosting.Tests -c Release --filter "FullyQualifiedName~LeaseConfirmationRaceTests.PostgreSqlProcessRestart|FullyQualifiedName~LeaseConfirmationRaceTests.SqlServerProcessRestart" -- xUnit.Explicit=on
```

The last command needs Linux containers. It exercises the separate provider
and workflow commits, worker termination, fresh verification and repair on
PostgreSQL and experimental SQL Server. See the [process scenarios](../../tla/lease-confirmation-race/README.md).
