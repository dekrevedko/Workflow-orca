# OrcaCore First-Release Integration Gate

Run these commands from the repository root so the local SDK pin in `global.json` is used.

## Prerequisites

The PostgreSQL journey uses Docker through Testcontainers. Before running the
gate locally, clear stale build workers if prior runs were interrupted:

```powershell
dotnet build-server shutdown
docker info
```

## Active gate

The active `CurrentSurface` lane verifies only the approved first-release
application facade and package set:

- an in-memory ephemeral start/signal/output journey;
- an in-memory durable replacement-host and start-binding journey;
- a PostgreSQL durable replacement-host journey;
- exact durable-engine and callback-only ingress role composition.

Run:

```powershell
dotnet build tests/OrcaCore.Integration.Tests/OrcaCore.Integration.Tests.csproj --no-restore
dotnet test tests/OrcaCore.Integration.Tests/OrcaCore.Integration.Tests.csproj --no-build
```

## Real-world integration tests

The full project run also includes [console workflows, enterprise batches,
small-business transactions and worker replacement](../../docs/developers/real-world.md).
The database jobs use disposable PostgreSQL 17 containers. To select only the
console workflows, use `--filter "FullyQualifiedName~RealWorld.WorkflowExamplesTests"`.

The [durable recovery and contention suite](../../docs/developers/real-world-recovery.md) adds real transaction faults, timer and outbox handoffs, retry recovery, and multi-worker load. Seven of its tests cover open defects and are skipped by default.

The [combined journeys](../../docs/developers/real-world-journeys.md) add 25 scenarios for events, load, in-process work and DAG runs. The same folder holds
`KnownContractGaps`, which is also skipped by default. Set `ORCACORE_RUN_KNOWN_GAPS=1` to run every skipped test and check whether a listed defect is fixed.

## Recoverable provisional sources

The project file excludes 115 provisional `[Fact]`/`[Theory]` declarations
without deleting their source files. They remain recoverable and are classified
in
`docs/review/developer-facing-interface-section-07-inactive-test-project-audit-2026-07-30.md`.
Do not re-enable them wholesale: port supported behavior through the public
application facade and the exact split hosting roles.
