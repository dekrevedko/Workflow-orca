# Should OrcaCore adopt Marten for persistence?

**Decision for this change.** Retain the existing provider ports and use database-native implementations. Borrow indexed document fields and transactional event and projection writes. The libraries passed meaningful correctness checks. Replacing the three stores would still leave the hard scheduling and migration work, and would require replacing a functioning PostgreSQL provider to address a SQL Server bottleneck.

## What full adoption would buy

[Marten](https://jasperfx.net/our-products/marten/) supplies PostgreSQL document and event storage. [Polecat](https://polecat.jasperfx.net/introduction) and [Fisher](https://github.com/JasperFx/fisher) provide similar capabilities on SQL Server and SQLite. They are separate packages. Each offers a familiar session model, optimistic concurrency, event history and document queries. That could remove custom plumbing for a new event-sourced application. It is also a credible option for application-owned read models outside the workflow engine.

[Appending with an expected version](https://martendb.io/events/appending) guards the stream version **after** adding the batch. Our contract starts with an expected **prior** version. Adapting it would require careful conversion, especially on first creation, retries, position-only facts and multi-event commits. Stream append alone cannot establish that the worker still has authority to execute, release capacity or settle an earlier attempt.

## What ran

[Source and runner](lab/jasper/sessions.py) · [Results, exceptions and plans](lab/jasper/trials.json). Fresh stores on .NET 10.0.403. No repository dependency added. Run from the checkout with Docker and an unused path.

```powershell
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
python -B openspec/changes/isolate-workflow-storage-contention/artifacts/lab/jasper/sessions.py C:\codex_scratch\workflow-orca\jasper-repeat
```

| Package tested | Actual store | Outcome |
| --- | --- | --- |
| Marten 10.6.0 | PostgreSQL 17 | Expected-version rejection, atomic conflict rollback, indexed filter and external transaction rollback passed. |
| Polecat 6.3.0 | SQL Server 2022 | `UseNativeJsonType=false` passed these session and query checks using a computed integer column over JSON. |
| Polecat 6.3.0 | SQL Server 2025 | Native JSON mode passed the session and query checks with a typed computed index. |
| Fisher 2.2.0 | Local SQLite file | The same workload passed. A second independently opened store also wrote successfully with defaults. OrcaCore would need to enforce its exclusive ownership policy. |

For each store, two sessions attempted the same next version. Exactly one committed. A stale version and a duplicate work ID were rejected. Fresh queries verified the exact winning bytes, event count, document version, original work and winning work. For the indexed query the test inserted 4,096 records and checked the first eight eligible values in order. Three bursts of 96 independent event, head and work writes per run all passed readback. The client submitted overlapping tasks. SQLite may execute them synchronously. Trial A used the base checks, B added provider-specific probes and C added the second PostgreSQL query plan. These are reduced commits without OrcaCore dispatch, restart or multi-host execution. Timings cannot be compared with full-engine runs.

The Marten session using `SessionOptions.ForTransaction` rolled back both event and work through an external Npgsql transaction. We did not establish equivalent coverage of externally owned SQL Server transactions or all supported isolation modes. [Polecat's documented target](https://github.com/JasperFx/polecat) is SQL Server 2025. The observed fallback is useful evidence for this slice only.

## Which indexes are worth their cost?

[Marten duplicated fields](https://martendb.io/documents/indexing/duplicated-fields) moved the lane predicate into a separate column. A PostgreSQL `EXPLAIN (ANALYZE, BUFFERS)` on the equivalent filter and order used the lane index, visited 64 candidate rows, discarded 48 on the due predicate, then sorted for the first eight. Adding a composite index on lane, the integer due expression and ID changed this to an ordered index scan with eight returned rows and no sort. The execution buffers changed from 66 hits to eight hits plus two reads. This one plan demonstrates the access path. Compare index size, write amplification and plans under skew before shipping. Marten [manages indexes on its tables](https://martendb.io/documents/indexing/), so a hand-added experimental index needs explicit ownership before adoption.

Polecat generated an indexed computed `cc_lane` in both modes. For OrcaCore, keep immutable opaque bytes and materialize the small metadata used by seeks and fences. Bind metadata and payload in one transaction. Validate the correlation with authoritative bytes during import, repair and before dispatch. Avoid broad indexes on arbitrary application JSON.

## Costs and revisit criteria

- Our [stack decision](../../../../docs/implementation/00-stack-decisions.md) uses scoped native clients. The restored packages brought Npgsql 11.0.0 and Microsoft.Data.SqlClient 7.1.2 versus repository pins 10.0.3 and 6.1.3. Fisher resolved Microsoft.Data.Sqlite 10.0.15. The three NuGet packages declare MIT. These are observed package versions in separate test projects. Combined dependency compatibility has not been certified.
- A full switch would require retaining exact source identity, bytes, ordered operations, trusted DAG repair, protection receipts, versioned wait membership, capacity and recovery. Both the old PostgreSQL schema and the new SQL Server target would need verified conversion. Any automatic schema management would need to respect the first-create digest and operator activation gates.
- We still need provider-specific transactions for conditional claim, fair stream ranking, live exclusion, renewal, expired work, failure episodes and conditional settlement. A background projection cannot replace a decision that must be visible atomically with an append.
- Reopen adoption if an adapter can cover the full existing transaction envelope through a supported connection and schema lifecycle and beat the native design on repeatable end-to-end evidence including failure paths and conversion. A first candidate could be an optional, rebuildable business read model. It must never decide ownership, work eligibility or delivery.
