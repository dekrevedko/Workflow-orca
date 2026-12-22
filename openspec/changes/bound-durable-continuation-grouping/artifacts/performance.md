# Continuation grouping measurements (AC-686)

At 96 concurrent PostgreSQL starts, grouping reduced mean continuation requests by **34%** and SQL calls by **10%** against the preceding scheduler. Most of the reduction in visits came from revisiting completed workflows less often. A single deep backlog cost more reads. SQL Server failed at 96 starts in every configuration. These short comparisons establish no general CPU or latency improvement.

The [102 completed samples](measurements/samples.csv) cover 4,282 correct outputs. Each output had one physical step entry and one terminal event. All 24,410 observed continuation attempts settled by mark or release. These counts include warmups and SQL Server plan probes. The three failed SQL Server runs are excluded and their settlement is unknown.

## What changed

Each results cell shows **baseline / single / grouped**, in that order. All modes used eight workers. The candidate kept the same binary for both settings.

| Label | CSV mode | Source | Ordinary claim path |
|---|---|---|---|
| Baseline | `current` | `3cd3902e` | Preceding scheduler, including its original same-key selection |
| Single | `disabled` | `454f60ae` | Negotiated, one record per key, no extras, eight per read |
| Grouped | `grouped` | `454f60ae` | Negotiated defaults, three per key, four extra permits per pump, eight per read |

All 10,504 candidate requests carried a budget and all 15,474 returned records carried stream metadata. The meter checked worker, extra and read limits on every response. Single had zero extras. Grouped peaked at 12 outstanding attempts and eight keys. The [scheduler tests](scheduler-results.md) exercise fairness, process loss and stale settlement separately. Those tests identify an unsafe mixed-version case with missing worker targets. Drain and fence incompatible readers and writers or verify migration before overlap or rollback.

## Results

Values are arithmetic means. Runs are per mode. A completed revisit starts with the instance already completed. Entry delay runs from timer due time to physical step entry, including any outage. The table averages each run’s nearest-rank p95 in milliseconds. The [dispersion data](measurements/dispersion.csv) include minima and maxima.

| Workload | Starts | Runs | Claim requests | SQL calls | Completed revisits | Entry p95 ms |
|---|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 1 | 2 | 9 / 11 / 9 | 808 / 874 / 808 | 1 / 3 / 1 | 1,028 / 1,024 / 1,021 |
| PostgreSQL | 32 | 2 | 125.5 / 132.5 / 85 | 18,292 / 18,474 / 16,653.5 | 91.5 / 96 / 35.5 | 1,857 / 1,747 / 1,652 |
| PostgreSQL | 96 | 2 | 356.5 / 358.5 / 236 | 54,518 / 54,604.5 / 49,072.5 | 287.5 / 288 / 111.5 | 3,234 / 3,237 / 2,890 |
| PostgreSQL replacement | 32 | 2 | 117 / 125.5 / 80.5 | 18,398 / 18,580.5 / 16,920 | 92.5 / 97.5 / 41.5 | 4,144 / 4,249 / 4,073 |
| Replacement repeat | 32 | 2 | 123.5 / 124.5 / 79 | 18,445.5 / 18,588 / 16,881.5 | 92.5 / 97.5 / 43 | 4,113 / 4,195 / 4,089 |
| PostgreSQL hot key | 1 | 1 | 21 / 137 / 49 | 2,085 / 5,930 / 3,008 | 16 / 132 / 44 | 497 / 387 / 512 |
| Hot key + 15 peers | 16 | 2 | 77.5 / 177 / 87.5 | 10,928.5 / 14,383 / 11,075.5 | 70 / 177 / 71 | 1,369 / 846 / 1,339 |
| InMemory | 1 | 2 | 11 / 11 / 7.5 | — | 4 / 4 / 1 | 1,008 / 1,006 / 514 |
| InMemory | 32 | 2 | 153.5 / 146.5 / 116 | — | 97 / 100.5 / 60 | 645 / 692 / 293 |
| InMemory | 96 | 2 | 427 / 449.5 / 308 | — | 291.5 / 289 / 170 | 1,066 / 1,480 / 1,240 |
| InMemory repeat | 96 | 4 | 456.2 / 438.2 / 317 | — | 291.8 / 292 / 156.8 | 1,665 / 1,031 / 1,261 |
| SQL Server | 1 | 1 | 12 / 11 / 9 | 344 / 329 / 292 | 3 / 3 / 1 | 1,668 / 1,370 / 1,191 |
| SQL Server | 32 | 1 | 64 / 63 / 64 | 8,477 / 8,861 / 8,404 | 77 / 67 / 39 | 40,335 / 42,631 / 40,168 |

### PostgreSQL

With 96 workflows both baseline and grouped returned 497 rows per run on average, including 480 distinct IDs and 17 redeliveries. Baseline made 353–360 requests and grouped made 234–238. Visits fell from 479 to 303.5, including a drop from 287.5 to 111.5 completed revisits. Throughput averaged 18.79 / 19.16 / 20.46 outputs per second. Queue age p95 averaged 936 / 942 / 928 ms. Accumulated planning and execution took 4,891 / 4,480 / 4,022 ms. Process CPU was 4,781 / 4,938 / 4,391 ms and allocations were 222 / 229 / 205 MB.

**A deep backlog changes the trade-off.** The hot case added 128 valid copies of one pending continuation. Baseline could use an entire read for one instance. The three-record limit raised requests from 21 to 49. With 15 peers, grouped used 87.5 requests against 77.5 for baseline. Single used 177 requests but reached 21.27 outputs per second against 14.87 for grouped. All continuation rows in these workloads reached `Dispatched`. The samples give no separate bound for a sparse peer’s latency.

**Replacement time varied.** From replacement startup to last output, the first series took 1,279 / 1,375 / 1,680 ms. A repeat after the slower grouped run took 1,239 / 1,730 / 1,210 ms. This measures a graceful host change on one database. See [interruption checks](scheduler-results.md) for abrupt termination.

### InMemory

At 96 starts the first series delivered 44.23 / 38.34 / 41.02 outputs per second. A four-run repeat delivered 35.00 / 45.01 / 41.70. In the repeat, cumulative waits for the workflow provider’s gate averaged 105 / 112 / 74 ms per run. The measurement itself adds overhead. The reversal in throughput ordering makes a speed ranking unreliable.

### SQL Server

**All three 96-start runs failed during workflow startup.** Baseline and grouped timed out in `RelationalInstanceAuthority.LockAsync` during `StartOrGetAsync` with SQL error `-2`. Single failed to take the exclusive workflow application lock with result `-1`. This is a capacity limit observed on the baseline as well as the candidate. No 96-start throughput estimate follows.

At 32 starts the three runs took 50.3 / 52.3 / 52.1 seconds to last output and allocated 12.7 / 13.6 / 12.9 GB. Aggregate lock waits were 438 / 454 / 447 seconds across sessions. Grouped reduced completed revisits but spent 34.7 cumulative seconds reading workflow documents and 30.2 seconds checking authority rows. Profile transaction duration and access to the shared document before changing timeouts. One run per mode, with unequal warmup, makes small differences inconclusive.

## Repeating the comparison

These short runs used Windows, .NET SDK 10.0.403, Release builds and `DOTNET_PROCESSOR_COUNT=3`. Other builds and tests overlapped. Each batch ran in its own process with a fresh schema or InMemory store per sample. The controls differ from the [earlier comparison](../../unify-durable-continuation-scheduling/artifacts/results.md). The measured candidate predates the later host policy checkpoint `9f06dbd4`. These data do not qualify a package, release candidate or endurance.

1. Use the export procedure in [compare.py](../../../../eng/qualification/ContinuationScheduling/compare.py) with the two revisions above. Its default pins and processor count are different. Use [Load.cs](../../../../eng/qualification/ContinuationScheduling/Load.cs) from `3cd3902e` as the starting point. The additional instrumentation ran in disposable exports. Running the stock script alone will exercise a different comparison.
2. Vary the provider, count and mode according to `batch` and `ordinal` in the samples. Use an isolated PostgreSQL 17 Alpine or SQL Server 2022 container, or one InMemory store. Submit inputs zero through N − 1 concurrently. Preserve the one-second timer, 80 ms step, four execution paths per instance and empty pool catalog. IDs and scheduling vary between runs. Use a 180-second sample timeout and a 2.1-second settling interval after output.
3. For the candidate, use the existing `OrcaCore.ProviderCertification` friend assembly in the disposable probe. Have its `IWorkflowOutboxStore` meter advertise `IGroupedContinuationClaims` only after verifying the inner store supports it. Forward unchanged requests and replies. Record budgets, returned keys, stream tags and outstanding record/attempt pairs. Count visits immediately after the pump loads the aggregate. An unaware wrapper selects the fallback path.
4. In replacement runs stop the first worker’s background services before submission, stop the host afterwards, wait four seconds and start a second host against the same database. In the deep cases copy one pending, correctly targeted `continue` row for the first instance 128 times using fresh record IDs before replacement. Wait 1.2 seconds instead of four. Verify all continuation rows have drained after the settling interval.
5. Measure host CPU and managed allocations from host startup through shutdown. For PostgreSQL reset `pg_stat_statements` per run, track planning, and include transaction control and pool resets. Separate `auto_explain` captures showed the baseline ranked scan and candidate head and extra selections. A lock trace recorded a 12.776 ms authority-row wait at a 10 ms reporting threshold. For SQL Server sum cached statements containing the trial schema from `sys.dm_exec_query_stats` and take instance-wide `LCK_M_*` wait deltas. Three small probes captured 60 cached plans. Server totals can overlap, and coverage differs between providers. For InMemory count failed initial gate entries and time their blocking waits.
6. Run correctness checks separately. The [retry workload](../../../../eng/qualification/ContinuationScheduling/Retry.cs) passed 11/11 on the candidate scheduler source, including delayed and zero-backoff retries. All ten contested second entries preceded release, six across two hosts. The six unpaced DAG batches from the invoice fixture pinned by `compare.py` at `76fa666d` used its existing event writer registration. On the uninstrumented candidate, 24 invoices produced 30 attempts, six matches, 12 disputes and six holds. Debits and credits balanced for each invoice. Final reserved units and queued requests were zero.

## Reading the CSV files

Use `series`, `calls` and the first part of `profile` to group samples by workload, size and mode. The dispersion file calls size `workflows`. Of 102 samples, 75 feed the comparison, two enter the separate `SQL plan` series and 25 have blank `series`. Blank rows retain warmups, cold starts and the initial mixed trial for inspection. SQL Server’s baseline uses the only completed 1- and 32-start samples, labelled cold and warm respectively. The main PostgreSQL and InMemory batches warmed up at 1, 32 and 96, then reversed order on their second pass. The repeated mixed series follows warmup. The hot-only case used the first sample in each batch.

| Sample fields | Meaning |
|---|---|
| `batch`, `ordinal`, `series`, `provider`, `profile` | Source and batch name, position within the batch, selected workload, provider, mode and size. `out` denotes replacement and `deep` denotes copied signals. |
| `calls`, `req`, `empty` | Physical step entries, continuation claim requests, requests returning zero rows |
| `rows`, `unique`, `keys`, `redelivery` | Returned rows, distinct record IDs, distinct workflow IDs, attempts numbered above one |
| `grouped`, `tagged`, `extras` | Requests with negotiated budgets, rows with stream metadata, rows beyond the first per key within a reply |
| `marks`, `rel`, `held` | Successful marks and releases of tracked attempts, then outstanding attempts at the end |
| `vis`, `done`, `peak`, `peak_keys` | All visits, completed revisits, peak outstanding attempts, peak concurrent keys |
| `entry`, `age`, `claim` | Per-run p95 in ms for due-to-entry delay, signal age at claim receipt and claim duration |
| `active`, `ops` | Milliseconds from submission or replacement startup to last output, then outputs per second over that window |
| `cpu`, `MB`, `gate`, `gate_ms` | Process CPU ms, allocated decimal MB, contested gate entries, cumulative gate wait ms |
| `sql`, `sqlms`, `locks` | Statement count, accumulated server ms, SQL Server cumulative lock-wait ms. Unavailable metrics are blank. |

## Comparing grouping on one current revision

Run [compare_grouping.py](../../../../eng/qualification/ContinuationScheduling/compare_grouping.py) from a checkout with Git, Python 3.10+, a compatible .NET 10 SDK and Docker for the relational providers. Choose a fresh output directory outside the checkout. This PowerShell example runs three concurrent starts per mode on all three providers.

```powershell
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
python -B eng/qualification/ContinuationScheduling/compare_grouping.py C:\codex_scratch\workflow-orca\grouping-smoke --revision HEAD --starts 3
```

The runner resolves the commit once, exports its product sources and builds one Release binary with the local probe and three logical processors. The only product instrumentation in the export counts visits and completed revisits after the aggregate loads. It uses the existing provider certification friend assembly. Each mode gets a new InMemory store or a fresh schema in a disposable PostgreSQL 17 or SQL Server 2022 container. Use `--providers InMemory` to run without Docker. Use `--rounds 2` or more to reverse the mode order on alternate rounds. The first sample includes cold startup costs.

The workload retains the one-second timer, 80 ms step, four paths and empty pool catalog. The [meter](../../../../eng/qualification/ContinuationScheduling/Grouping/ContinuationMeter.cs) waits for all starts to return before forwarding the first continuation request. This creates a backlog of real signals. The first claim must serve as many distinct streams as the available slots and submitted starts allow. This checks initial peer admission. Use the [scheduler tests](scheduler-results.md) for sustained contention and recovery.

Both modes must negotiate budgets on a capable store. Grouped uses the exported revision’s defaults and must return supplemental records. Disabled uses one record per instance and zero extra permits. Each response must respect worker, instance, extra and read bounds. Every claimed continuation must carry matching stream, worker target and payload identities. Each record and attempt pair must settle by mark or release, and every observed record must end dispatched. A missing output, duplicate invocation, missing terminal event, incomplete mode or failed check prevents publication of `results.json`. A sample with no grouped extras is inconclusive and fails the run.

Inspect `manifest.json` for the product commit, SDK and probe hashes. The provider logs retain raw samples. In `results.json`, `claims.reads` records each request budget, returned streams, extras and claim duration. `claims.rows` counts attempts, including redeliveries. CPU and allocations cover host startup through shutdown including the measured drain interval. Elapsed time covers submission through last output. The meter then waits for a new empty continuation read, no held attempts and successful dispatch of every observed record. A release alone cannot end this wait. The 180-second sample deadline bounds the wait, and `drainMs` reports its duration. SQL calls come from PostgreSQL statement statistics or schema-matching cached SQL Server statements, with different coverage. Compare within each provider. These short runs check the measurement path and remain separate from the historical series above and from release qualification.
