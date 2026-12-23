# SQL Server contention experiments

[Design](../design.md) · [Numeric evidence and cohort hashes](results.json) · [Runner](lab/probe.py) · [Layout experiment](lab/Layout.cs) · [Pool check](lab/Pools.cs) · [File check](lab/sqlite_lab.py)

## What failed

On merged [`045b4caa`](https://github.com/dekrevedko/Workflow-orca/commit/045b4caa9b3997cee86d4e0127555f384087f70f), SQL Server failed a 96-start burst in the regular [grouping workload](../../../../eng/qualification/ContinuationScheduling/Grouping/Program.cs). The foreground append timed out acquiring `orcacore:state:trial0002:workflow` with application-lock return code `-1`. The harness held the first **continuation** claim until the submissions finished or faulted. Other hosted services could run. The failure arose in admission before grouping could select that backlog. PR #141 changed two integration test files. The [previous study](../../bound-durable-continuation-grouping/artifacts/performance.md) also documents an earlier SQL Server scale limit.

One per-instance authority and a schema-wide document are compatible with correctness. They yield very different contention domains. Protecting creation of an absent authority row can block a different ID while the first transaction waits for that document. The experiment below isolates each dependency. A timeout at the authority statement alone is insufficient to identify the root blocker. No deadlock cycle was needed.

## Integrated workload

Windows client, .NET SDK 10.0.403, `DOTNET_PROCESSOR_COUNT=3`, Release, local Docker, Testcontainers. One second of workflow delay then an 80 ms sample step. Eight continuation workers total, defaults of three records per instance and four extra records per host for grouped runs. One-row mode disables extras. The stock runner instruments pump visits. No timeout, lease, resource or recovery budget was increased. Timings cover submission through final output, excluding server startup, drain and audit.

| Current provider, 96 distinct starts in one store | One row per stream | Grouped |
| --- | --- | --- |
| InMemory | 3.20 s, 372 requests | 2.14 s, 267 requests |
| PostgreSQL | 5.48 s, 329 requests | 4.70 s, 238 requests |
| SQL Server | Authority initialization timed out (instrumented) | Document application lock timed out |

Every successful 96-start baseline recorded 96 different instance IDs, expected outputs, 96 body calls, exactly one timer and terminal event per stream, 480 marked continuations and zero outstanding attempts after drain. The [meter](../../../../eng/qualification/ContinuationScheduling/Grouping/ContinuationMeter.cs) checks per-attempt uniqueness, tags, caps, first eligible heads and final dispatch. Each integrated cell is one run except explicitly repeated cases. Treat these timings as diagnostic observations.

### Controlled variations in the real SQL Server provider

The runner makes private source exports. It counts workflow-document text at the client boundary and gates submissions across hosts. A keyed candidate takes a transaction-owned per-ID application lock, checks existence without retaining an empty-key range and retains the authoritative locked reread. This is a mechanism experiment with generated test schema names. It has no mixed-writer or production safety approval.

| Variant | Start acknowledgements | Last output | Verification |
| --- | --- | --- | --- |
| Stock, 16 | 4.10 s | 29.97 s | 16 passed |
| Keyed creation, 16 | 5.17 s | 21.00 s | 16 passed |
| Stock, 96 | Incomplete | — | Workflow application lock `-1` |
| Keyed creation, 96 | Incomplete | — | Same workflow application lock `-1` |
| 4 schemas × 24, 2 workers each | Incomplete | — | SQL command timeout `-2` in authority setup |
| 8 schemas × 12, 1 worker each | 8.92 s | 33.72 s | 96 passed, 480 attempts marked, zero held |

For 16 stock workflows, the measurement at the last output counted 1,362 non-null workflow payload reads totaling 401,103,094 characters and 305 save calls offering 89,715,217 characters. These totals include repeated reads, worker polls and outbox fragments. They are neither wire bytes nor committed database log volume.

Two further grouped runs (`flow:96`) allowed normal continuation claims throughout submission. Both timed out at the [authority initializer](../../../../src/OrcaCore.Provider.Abstractions/RelationalInstanceAuthority.cs#L103-L111) with SQL error `-2`. A one-record control (`single:96`) failed at the same statement. The ungated observer omits the assumption that every stream is ready at the first read. It does not change selection itself.

Independent schemas use separate definitions, routing, keys, stores, pumps and extra-record budgets. They also increase parallel background activity. The positive result does not prove that automatic sharding is safe or that a single logical store now passes. No throughput or loss conclusion is drawn for failed trials.

## Two independent hosts using the actual providers

The [two-host probe](lab/Pairs.cs) inserts [test barriers](lab/pairs.py) in a disposable export. It builds two independent .NET hosts in one process, using the same database schema and workflow definition, separate service containers and no background workers. A foreground `StartOrGetAsync` pauses immediately after authority initialization or after the append has locked authority and checked identity. SQL Server also holds its document lock at the second barrier. A different connection observes the second start finishing or its database wait on the first session, then releases the barrier. Each schedule uses a fresh schema. A matching-key control uses identical input and key.

| Actual provider | B completes during A's initialization, distinct keys | B completes during A's append, distinct keys | Same-key calls converge after release |
| --- | ---: | ---: | ---: |
| PostgreSQL | 3/3 | 3/3 | 3/3 |
| SQL Server | 0/3 | 0/3 | 3/3 |
| SQL Server with keyed initialization | 3/3 | 0/3 | 3/3 |

In stock SQL Server the three initialization blocks were all `LCK_M_RS_U` on keys. The append blocks involved two application locks and one key range. After keyed initialization **all three remaining independent append waits were application locks**. PostgreSQL waited on an advisory lock for matching keys. Every one of the 27 trials verified the expected distinct identity count, exact stored start bindings, one terminal fact per accepted instance and stable identity on a subsequent retry. A wait is an observation while A is paused. The timings in [results](results.json) measure time to observe completion or a wait. They exclude time after release.

These schedules demonstrate why both SQL Server dependencies matter even with two callers. Separate host processes, real crashes and a complete typed SQL Server candidate are still required for production qualification. An earlier probe revision compared the identity objects by reference. Its invalid binding results are excluded. The recorded revision uses their value equality.

## Isolating the locks

A controlled SQL Server 2022 lab (16.0.4255.1) used real transactions and an empty authority table with the provider's key and filtered recovery index. A blocker held the workflow application lock. A first transaction acquired its authority and parked behind the blocker. A second transaction then targeted the same or a distinct GUID. SQL Server's request DMV identified the blocking session, wait and resource. After releasing the barrier the test required the expected count of unique authority rows.

| Creation protocol | B's target | B while A waits | Repetitions |
| --- | --- | --- | --- |
| Range-protected | Distinct ID, shared document | `LCK_M_RS_U` on a key held by A | 6/6 |
| Range-protected | Distinct ID, independent document | Same key-range wait | 6/6 |
| Keyed | Distinct ID, shared document | `LCK_M_X` on the application lock | 6/6 |
| Keyed | Distinct ID, independent document | Proceeds before A resumes | 6/6 |
| Both protocols tested separately | Same ID | Remains excluded | 6/6 each |

Consistent with [SQL Server key-range locking](https://learn.microsoft.com/en-us/sql/relational-databases/sql-server-transaction-locking-and-row-versioning-guide?view=sql-server-ver16). A deliberately held lock identifies possible and observed dependencies under this schedule. It does not give the proportion of time spent in each wait during an unconstrained run.

## Which layout is worth building?

The reduced SQL lab runs 24 concurrent streams in each of four waves, 96 accepted transactions, one immutable fact and one work identity per commit. Each fact includes 512 characters of payload. All three variants protect version and epoch and atomically record the result. The shared and per-instance document variants read and replace JSON with an update lock. The row variant conditionally advances a head and inserts a fact and work row in one SQL batch. It avoids a client read and an extra command. These are end-to-end strategy differences. Timing does not isolate the effect of any one statement or index.

Two independent container series, one warmup per layout per series excluded, three rotated orders per series. Cells show the median elapsed milliseconds across six measured trials and the median of their per-trial p95 commit latencies in parentheses. Workload and correctness checks are fixed.

| Unrelated retained streams | One shared document | One document per stream | Head + fact + work rows |
| ---: | ---: | ---: | ---: |
| 0 | 2,081 (550) | 469 (113) | 521 (136) |
| 256 | 3,581 (938) | 505 (155) | 548 (151) |
| 1,024 | 5,125 (1,266) | 444 (123) | 377 (104) |

The shared document's total submitted payload rose from 3,768,612 to 60,487,332 characters. The per-instance variant stayed at 181,256 and the typed variant at 49,920. This measures application payload characters passed to write commands, excluding keys and control fields.

The second experiment fixed unrelated streams at zero and varied **prior facts on each active stream**. Five measured trials per cell with alternating layouts after warmup. Each stream also had a version-zero base record.

| Prior commits per stream | Per-stream document, median ms | Rows, median ms | Document write characters | Fact write characters |
| ---: | ---: | ---: | ---: | ---: |
| 0 | 410 | 346 | 181,256 | 49,920 |
| 64 | 649 | 446 | 3,417,992 | 50,016 |
| 256 | 689 | 380 | 13,162,376 | 50,112 |

A small per-instance document can be competitive for short histories. Rows isolate the cost of retaining long histories and support indexed work selection. That is the stronger reason to choose them. Timing varied across runs. The experiment excluded definition catalogs, actual workflow logic, durable ownership transfer, resource governance, subscriptions, migrations and queue dispatch. It cannot establish a production speedup.

Each trial checked all heads, facts, payloads and work IDs, including idle state. It rejected a stale epoch, rejected a stale version, rolled back an injected write, verified unchanged state, then required exactly one winner among eight same-version contenders and rechecked all records. These are reduced invariants. Full provider and crash tests remain required.

## Additional scope checks

- **SQL Server resource pools.** Ten `GetPoolAsync` calls and ten `ListPoolsAsync` calls advanced `state_revision` from 1 to 21. A real acquisition advanced it to 22. A disposable change routed four pure lookups to `ReadAsync`. Repeating the two exercised methods gave 1 → 1 → 2 with expected remaining capacity. Release evidence and confirmation lookup still require dedicated concurrency tests.
- **PostgreSQL resource pools.** An independent transaction held a row lock on pool A. The real provider's acquire for pool B requested `ExclusiveLock` on the pool table and waited until release. Both capacities then matched expectations. This identifies a separate dependency. It does not demonstrate a fairness defect or explain the SQL Server start timeout.
- **SQLite.** Python SQLite 3.50.4, a real local file, rollback journal, exclusive locking, immediate writes. A second process received `SQLITE_BUSY` between transactions. Abrupt process exit before commit left version 1 and after commit exposed version 2. Each reopening checked exact facts, work records, database integrity and rejection of stale epoch and version. This is a feasibility check under [SQLite's transaction model](https://www.sqlite.org/lang_transaction.html). The .NET package, bounded worker, alias handling, process supervision and complete provider remain untested.

## Reproduction

Use a clean checkout of `045b4caa9b3997cee86d4e0127555f384087f70f`, the lab folder beside this report, working Docker, the repository SDK and Python 3.11 or later. If the proposal lives in a later checkout, set `$lab` to that folder's absolute path and run the commands from the base checkout. Use a new scratch directory each time. The commands run sequentially. The sample SQL application is expected to exit unsuccessfully on overload. The multi-trial runner logs each process exit separately and continues after expected workload failures. Only a `VERIFIED` line proves that a SQL engine trial reached its final audit.

```powershell
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
$env:DOTNET_PROCESSOR_COUNT = '3'
$lab = (Resolve-Path 'openspec/changes/isolate-workflow-storage-contention/artifacts/lab').Path
$run = Join-Path 'C:\codex_scratch\workflow-orca' ('storage-' + (Get-Date -Format yyyyMMdd-HHmmss))
New-Item -ItemType Directory -Path $run | Out-Null
python -B eng/qualification/ContinuationScheduling/compare_grouping.py "$run/baseline" --revision 045b4caa --providers InMemory PostgreSql --starts 96
dotnet "$run/baseline/Grouping/bin/Release/net10.0/OrcaCore.ProviderCertification.dll" SqlServer 96 grouped *> "$run/base96.log"
python -B "$lab/probe.py" "$run/measure" stock:96 key:96 split8:96 stock:16 key:16 split4:96
python -B "$lab/probe.py" "$run/controls" flow:96 single:96 flow:96
python -B "$lab/pairs.py" "$run/twohost"
python -B "$lab/probe.py" "$run/layout" layout
python -B "$lab/probe.py" "$run/history" history layout
python -B "$lab/probe.py" "$run/pool" pools
python -B "$lab/sqlite_lab.py" "$run/file-lab/lab.db"
```

The runner uses fixed scratch exports. The first layout series used the same shallow workload before the history-depth option was added. The first integrated series preceded the ungated and one-row control options. `results.json` contains the measurements, baseline manifest, and hashes of the consolidated reproduction files. No elapsed values are performance gates. Recheck image identity on reproduction. The local tags resolved to `postgres@sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4` and `mcr.microsoft.com/mssql/server@sha256:e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56`.

## Acceptance before any switchover

A candidate must pass the same 96-start run in **one schema** with grouping on, off and ordinary ungated operation, and repeat with competing hosts. Freeze trial counts, budgets, dataset, versions and thresholds before qualification. Require all terminal outcomes, stable receipts, zero missing work and all attempts accounted for. Include a hot instance, repeated same-key requests, staged lock barriers, long retained history, backlog skew, restart and kill points. Observe physical plans, transaction and log work and lock times independently from managed payload volume. See [qualification delta](../specs/quality-and-verification/spec.md) and [tasks](../tasks.md).
