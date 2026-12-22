# PostgreSQL design evidence

[Selected observations](samples.json) retain the original run identifiers and input file hashes. Local disposable .NET 10, Npgsql 10.0.3, PostgreSQL 17.10. Windows used a published Docker port. The Linux peer shared the database network namespace. Each used a fresh database. The scratch harness is separate from production. These samples guide design and are insufficient for adoption.

## Transactions

The synthetic transaction inserts one key, stream head, fact, grant, checkpoint, timer and outbox entry. Compare a narrow generic family table for four of those records against dedicated tables. Five warmups and 64 unique writes per case, then reverse the order on fresh tables. Average of the two medians in milliseconds on Windows with 256-byte checkpoints was 3.20 generic, 3.21 dedicated, 0.85 dedicated batched, 0.50 native NpgsqlBatch and 0.48 prepared conditional statement. Native batch and prepared trials included implicit commit. Each tested rollback and checked counts and exact checkpoint bytes. A simplified unique numeric key produced one winner from 16 callers. The real [start key uses hash exclusion](../../../../src/OrcaCore.Providers.PostgreSql/Migrations/001_initial.sql#L185). Do not infer exact conflict or branch compatibility from this fixture.

With 12 KiB checkpoints the prepared trial took 44.01 ms by default, 0.49 ms with a test-only 32 KiB Npgsql write buffer and 0.29 ms with default settings inside Docker. Client placement, connection buffering and workload interact. See [Npgsql buffering](https://www.npgsql.org/doc/performance.html). No general buffer setting follows.

## Discovery

Find the earliest eight distinct streams in one fixed lane with a delayed record and one live stream. Two warmups and 16 alternating measurements per variant. At 65,536 rows, a read-only PostgreSQL function using separate branches took 1.08 ms median when half the rows belonged to one stream and the rest to 256 streams, 0.64 ms with all distinct streams, and 6.26 ms with a hot first half followed by distinct streams. The fixture tried a prefix of 64 eligible rows, then per-stream LATERAL for up to 1,024 keys or DISTINCT ON otherwise. These are experiment constants only. The equivalent three-way CTE took 116.09 ms on the flat fixture, with 116 ms of [JIT](https://www.postgresql.org/docs/17/jit-decision.html) observed in a separate explain sample. A precomputed view missed both newly eligible heads after advancing time until explicitly refreshed.

Discovery did not acquire real leases, maintain a stream directory, account for multiple supported versions or test competing selectors. The design therefore budgets the additional plan and snapshot costs of real provider SQL and keeps a complete fallback. No function or new index is requested.
