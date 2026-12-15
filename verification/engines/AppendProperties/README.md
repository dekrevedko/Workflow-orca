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

## Competing continuation owners

~~~powershell
dotnet run -c Release --project verification/engines/AppendProperties -- --competition
dotnet run -c Release --project verification/engines/AppendProperties -- --databases --competition
dotnet run -c Release --project verification/engines/AppendProperties -- --competition --negative-control
dotnet run -c Release --project verification/engines/AppendProperties -- --competition --negative-control --replay 10583536689520296826 7831668272599417759 13
~~~

The [shared race](../ContinuationRace.cs) follows [D03 overlap](../../tla/durable-continuation-overlap/README.md). Each owner reads version 1 before either writes. The second owner claims at expiry. Both prepare a completion with a distinguishable external outbox write and timer. Whichever append succeeds must return version 2. The other must report a concurrency conflict. Only the winning event, external record and timer may become visible through the tested reads and claims.

Only the second claim may settle the continuation. The first claim races it with a retry or release, even if the first owner won the stream write. The control deliberately dispatches with the replacement attempt before the race and should fail the settlement check. The test does not invoke a physical business step or deliver a real external message.

Each seed samples 100 lease durations in memory or six with databases. Both stale dispositions run for each sample. Replay fixes the generated input. The database scheduler and fresh IDs can vary. The strict [Coyote probe](../DurableProbe/Program.cs) runs the same scenario with deterministic identities, a five-second lease and a fresh in-memory provider per path. It requires both stream winners across 50 fair paths for each stale disposition. The local seed-17 run observed 36 first-owner and 14 replacement-owner commits in each set.

## Differential delivery prefixes

~~~powershell
dotnet run -c Release --project verification/engines/AppendProperties -- --databases --differential
dotnet run -c Release --project verification/engines/AppendProperties -- --differential --negative-control
~~~

Each plan varies the lease length, replay count, timer order, retry and disposition.
The three stores receive the same identities within one case. Memory uses a fresh provider for every case and shrink. Database failures retain the original plan without shrinking because claim queues span streams. Replay in fresh containers.
Check journal, checkpoint, inbox and outbox against fixed expectations at selected boundaries,
then compare normalized observations with memory, including timer and claim results.
The control corrupts a single observation after stale rejection to exercise the comparator.
The Lean Projection model equates visible delivery traces across two abstract representations.
Physical rollback is tested separately in [CommitRecovery](../CommitRecovery/README.md).
These tests use serial provider calls and supplied timestamps. They do not establish
concurrent serializability or prove that database implementations refine the model.
