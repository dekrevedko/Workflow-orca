# Ordinary workflow append and replay

Run from the repository root. The default process checks 500 generated histories against the in-memory provider. The optional database mode checks 12 histories against all three stores, using identical batches within each history and a fresh stream on every run or shrink. It requires Docker and uses disposable PostgreSQL 17 Alpine and SQL Server 2022 containers. It accepts no external connection strings. The cancellation budget is four minutes including startup.

~~~powershell
dotnet run -c Release --project verification/engines/AppendProperties
dotnet run -c Release --project verification/engines/AppendProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/AppendProperties -- --databases
dotnet run -c Release --project verification/engines/AppendProperties -- --databases --replay 971 31729
~~~

## Oracle

The [store interface](../../../src/OrcaCore.Provider.Abstractions/ProviderPorts.cs) uses optimistic concurrency. Every history begins with a start event. The next five commands append one or two step completions, resubmit that batch, submit a different stale write, append a pair and replay the original start. Eight generated operations mix further appends, old batches, stale versions and future versions.

An accepted batch advances the head by its event count. Replaying a committed nonempty batch carries an old expected version and must return a concurrency conflict. After every call the pilot checks the entire ordered event history and the suffix after the previous head. A rejected write must leave that suffix empty. This covers plain workflow streams. DAG creation replay, start-key deduplication, concurrent writers, crash recovery, inbox and outbox effects have separate contracts.

## Sensitivity and reproduction

~~~powershell
dotnet run -c Release --project verification/engines/AppendProperties -- --negative-control
dotnet run -c Release --project verification/engines/AppendProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
~~~

These commands deliberately submit the current version for a stale write. The model still expects rejection. Both should exit 1 with the same mismatch and shrink to a single Stale operation after the fixed start. Replay reproduces command choices with fresh identities. For a database failure put --databases before --replay and use the last-step seed, odd gamma and size printed by FsCheck.
