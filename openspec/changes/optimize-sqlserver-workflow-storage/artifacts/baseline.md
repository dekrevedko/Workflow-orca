# SQL Server baseline and failure boundaries

All trials use e5b6bb573325512fc9ef0d066fc0a5695854b8be and the [frozen protocol](protocol.md). The [lock inventory](budgets.md) and [barrier matrix](controls.md) distinguish transaction authority, command timing and the deployment assumptions.

## Reproduction

From the repository root, with Docker available, use fresh output directories. For individual trials below, append the patch path to profile.py and use a new output directory per patch. The last two scripts take the raw output directory.

~~~powershell
$env:STORAGE_BASELINE = 'e5b6bb573325512fc9ef0d066fc0a5695854b8be'
$changes = 'openspec/changes'
$profile = "$changes/optimize-postgresql-workflow-storage/artifacts/lab"
$lab = "$changes/optimize-sqlserver-workflow-storage/artifacts/lab"
$work = 'C:/codex_scratch/workflow-orca/verification'
python -B "$changes/isolate-workflow-storage-contention/artifacts/lab/candidate_storage.py" "$work/sqlcontrol" SqlServer --revision $env:STORAGE_BASELINE --suite all
python -B "$profile/profile.py" "$work/sqlStock" SqlServer
python -B "$profile/summarize.py" "$work/sqlStock"
python -B "$lab/account.py" "$work/sqlStock"
~~~

## Sources of work

Both [placement profiles](stock.json) on 16.0.4255.1 use READ COMMITTED, RCSI off, FULL recovery. The [per-caller breakdown](account.json) reconciles each SqlClient command with a traced Execute call. Each of 96 measured starts made 185 calls including the output read. Checks of identity, retry and terminal cardinality run outside the timed interval. All 120 starts including warmups passed.

| Caller | Calls per start |
|---|---:|
| Authority | 57 |
| Application locks | 50 |
| Activation | 34 |
| Records including writes | 21 |
| Workflow transaction boundaries and setup commands | 15 |
| Catalog | 6 |
| Workflow identity collision check | 2 |

The profiler separately reports 22 asynchronous commits, 30 driver transactions and approximately 245 network trips per start. Driver counts include synchronous and implicit lifetime work. Statements inside multi-statement batches can contribute multiple Query Store samples. The [earlier figure of 122](measurements.md) counts a different filter and workflow. It is not the denominator for this experiment. A single 12 KiB pass on Windows cost 326 ms median to return the handle versus 165 ms on the Linux peer. A lower command count alone cannot establish an improvement.

## Independent failure controls

- The [shutdown trial](drain.md) checks the historical missing dispatch without relaxing the end assertion. The new EmptyPollAfterFirstSettlement test holds a sibling behind its authority lock and demonstrates provisional emptiness, a late claim, release before admission, reopen into Retryable, redelivery with a higher attempt, stale mark rejection and final dispatch. This is a deterministic counterexample to inferring completion from one empty read. It models the release and does not prove the cause of the original failure.
- Shared admission held exclusively yields the defined synchronous 51000 result −1 on the warmed catalog. The independent async leg demonstrates cancellation and pool reuse. This does not identify which wait caused the earlier overlapping combined prototype timeout. Do not combine the candidates.
- UnsupportedPrefixAndTimedOutClaimLeaveOriginalAttemptsIntact uses 2,048 unsupported publications ahead of one eligible item and a 4,097-writer race. The intentional locked timeout leaves attempt one for the eligible record. The earlier large single-write timeout does not justify extending a budget or bypassing paging. The stock focused run passed. Pressure results are distinct from the catalog barrier and shutdown trial.

## Repeated barriers and pressure

The [manifest](control-manifest.json) and [raw records](control-results.json) include 18 independent barrier schedules and nine rotating pressure cells. Each verified a new connection and a new process. Single-session settings are separate from the profiler. Query Store counts use the original filtered storage lab. Each pressure cell has 32 starts, 32 point reads and 32 head claim/release samples.

| Round | Cell | Statements per start | Statements per claim/release | Start p95 ms | Claim/release p95 ms |
|---|---|---:|---:|---:|---:|
| 1 | control | 122 | 15 | 376.64 | 180.17 |
| 1 | history | 122 | 15 | 348.74 | 184.33 |
| 1 | pressure | 122 | 15 | 342.14 | 176.51 |
| 2 | history | 122 | 15 | 336.78 | 189.23 |
| 2 | pressure | 122 | 15 | 363.19 | 184.44 |
| 2 | control | 122 | 15 | 336.16 | 186.90 |
| 3 | pressure | 122 | 15 | 346.49 | 180.84 |
| 3 | control | 122 | 15 | 371.69 | 180.85 |
| 3 | history | 122 | 15 | 383.95 | 194.11 |
