# SQL Server worker-turn allocation

All six initial 96-start trials on `cea5fddb` timed out under concurrent qualification load. Both single and grouped policies failed. The first three exception traces located the wait at the sequence allocation in `SqlServerWorkflowRecords.SaveAsync`. The shared workflow document was already absent. Independent allocation remained a second shared resource.

## Controlled probes

From a fresh copy of each lab directory outside the repository, run `dotnet run -c Release --project Turns.csproj` with .NET 10, Docker and three logical processors. Each program provisions its own SQL Server 2022 container, opens 96 independent connections, starts one transaction per client, releases a common gate, samples waits, then rolls back and checks the next sequence value. Each statement has five seconds. The tests do no workflow work.

| Allocation | Completed, four rounds of 96 | Elapsed range per round |
| --- | ---: | ---: |
| Uncached range procedure | 0/384 | 5,036–5,086 ms |
| Uncached NEXT VALUE FOR | 384/384 | 173–266 ms |
| Cached range procedure | 384/384 | 83–186 ms |
| Cached NEXT VALUE FOR | 384/384 | 73–383 ms |

[Single-turn trial data](lab/sequence/results.json) include wait samples, command timeouts and the position after rollback. A timed-out request can still consume values. SQL Server documents [sequence persistence and rollback](https://learn.microsoft.com/en-us/sql/t-sql/statements/create-sequence-transact-sql?view=sql-server-ver16). These results isolate the allocation command under local I/O pressure. They cannot predict production latency. Other tests were active on the machine.

The [ordered probe](lab/ordered/results.json) kept the original uncached sequence. Batches of 1, 2, 4 and 8 all completed with 96 independent clients, 1,440 allocations unique within each sequence and no reuse after rollback. SQL Server [guarantees ordering with OVER](https://learn.microsoft.com/en-us/sql/t-sql/functions/next-value-for-transact-sql?view=sql-server-ver16) while other clients can consume intervening values. Use each returned value in selection order. Never derive the remaining turns by incrementing the first. A missing, extra or non-increasing result aborts the enclosing transaction.

An ordered-only implementation timed out seeding the 2,049-row skew test. The final version uses ordered values through the existing 256-row statement boundary. For larger rotations it reserves one range, verifies both ends and assigns checked offsets. This trades a shared allocation on unusually large writes for bounded allocation overhead. The provider test checks both 256 and 257 in addition to the concurrent small batches.

The allocator uses one parameterized statement per rotation and retains the existing sequence definition, timeout, eligibility and fairness policy. Offline conversion still reserves a known range once under administrative exclusion so it can restore an independently verified high-water mark. Cold recovery, retry of a blocked target, and lost-reply inspection remain covered by the conversion tests.
