# OrcaCore Benchmarks

This project hosts BenchmarkDotNet scenarios for performance-readiness work.
Normal pull-request CI builds this project but does not run benchmarks.

Implemented benchmark groups:

- Ephemeral execution loop: `EphemeralExecutionLoopBenchmarks`
- Provider serialization and materialization: `ProviderSerializationMaterializationBenchmarks`
- Management query and projection path: `ManagementProjectionBenchmarks`
- Resource pool and timer scheduling: `ResourcePoolTimerSchedulingBenchmarks`
- Provider commit path: `ProviderCommitBenchmarks`
- Structured public authoring: `StructuredFiberExecutionBenchmarks`
- Durable resource snapshots and resize history in `GovernanceRecoveryBenchmarks`
- Early callbacks and on-time settlement in `EphemeralTimerBenchmarks`
- Cancellation and terminal retirement in `EphemeralRetentionBenchmarks`
- End-to-end durable DAG execution in `DagFanoutBenchmarks`

The benchmarks use the public engine registrations, typed definition handles, and provider
ports. The timer scenario measures a workflow start with an atomic timer schedule.
The smoke check verifies that a second workflow cannot redirect that timer. Fenced timer
claims are exercised separately by provider certification. Projection scenarios measure exact-instance lookup and recovery enumeration. JSON
materialization measures application payloads, not the internal fixed codec. Structured
authoring replaces the retired internal scheduler/reducer/envelope microbenchmarks; it does
not claim to measure those internal operations. Mutating scenarios reset their providers
between iterations to bound retained state.

CI runs one correctness check of every scenario (without performance measurements):

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks/OrcaCore.Benchmarks.csproj -c Release -- --smoke
```

Run a short local smoke pass from the repository root with:

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks/OrcaCore.Benchmarks.csproj -c Release -- --filter *ProviderCommitBenchmarks.AppendCommitBatch* --job Dry
```

Run the full local benchmark suite with:

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks/OrcaCore.Benchmarks.csproj -c Release
```

## What the new cases measure

| Scenario | Work per invocation | Outside the timed operation |
| --- | --- | --- |
| Governance recovery | Read the latest pool snapshot on a fresh reader or a reader with the same head cached | Seed 8, 128 or 512 distinct resize receipts in memory and prime the warm reader |
| Ephemeral timer | Deliver one on-time callback, or deliver one 1 ms early and verify the rearm, then wait for output and settlement | Register a one-second delay on a controlled clock. No real second elapses. |
| Ephemeral retention | Cancel and settle a batch of 8 or 64 parked event waits with capacity 16 | Start the waits and check the final state and retirement after the batch |
| DAG execution | Start 2, 8 or 32 children, join their outputs and check the sum with four concurrent slots | Build and dispose a fresh in-memory host. The timed interval includes real coordinator polling. |

Run every combination of the new parameters locally with the following command.
The ordinary CI smoke check uses the smallest history and DAG width to bound runtime.

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks -c Release -- --smoke-all
```

For a focused measurement on an idle host, use a filter. Save the BenchmarkDotNet
report, commit, SDK and host details with the comparison. The DAG cases can take
tens of seconds per invocation. Run those separately. Memory diagnostics report
allocations, while the [sustained ephemeral pilot](../../eng/qualification/EphemeralV1/README.md)
observes process memory over time.

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks -c Release -- --filter '*GovernanceRecoveryBenchmarks*'
```

## Optional PostgreSQL contention

[PostgreSQL benchmarks](../OrcaCore.PostgreSql.Benchmarks/Program.cs) have their own
project outside the default solution. Docker is required. Testcontainers starts
a disposable PostgreSQL 17.10 database. Each iteration accepts a fresh direct event,
then 1, 2 or 8 writers try to transition the same inbox entry from received to
applied. Only one may succeed. Every other writer must receive a concurrency
conflict. Setup and the final stored-state check are outside the measurement.
Results describe a batch including database round trips and client scheduling.

```powershell
dotnet run --project benchmarks/OrcaCore.PostgreSql.Benchmarks -c Release -- --smoke
dotnet run --project benchmarks/OrcaCore.PostgreSql.Benchmarks -c Release -- --filter '*InboxContentionBenchmarks*'
```

Timing results are diagnostic. The [PostgreSQL load and restore pilot](../../eng/qualification/PostgreSqlV1/README.md)
remains the source for sustained throughput, latency and restore qualification.
