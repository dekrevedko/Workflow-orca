# Continuation scheduling evidence

Compared `e3cbc5980d5c5ed810179cfc6893f2f5dd58e233` with `cd2b955470eeb120d7f77e6f313aaafbe51d845a`. Release source builds used .NET SDK 10.0.403, five logical processors, PostgreSQL 17 Alpine and SQL Server 2022 containers. The [observations](observations.json) include the retry and workload measurements, invoice outputs and six handovers. The captured candidate label `candidate34` refers to the exact source manifest in the second commit. Export checks covered 480 baseline and 483 candidate source and build files.

## Findings

The previous pump held later work behind an entire outstanding batch. Recovery could also stop after admitting an attempt that the ordinary caller would immediately dispatch. An unrelated blocked body could therefore add seconds to the wait between a runnable retry and entry. The shared [visit policy](../../../../src/OrcaCore.Engine.Durable/Driver/DurableDriveVisit.cs) fixes the second gap. [Reserved worker refill](../../../../src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.Scheduler.cs) fixes the first. The one-slot timer hint can shorten discovery without adding durable messaging. See the [prototype comparisons](verification.md) for isolated variants.

### Retry and timeout reproduction

One control, four single-host contested starts and six concurrent starts with two eligible hosts. Count an instance only if output matches, the physical attempts are 1 then 2 of the same operation, exactly one terminal record exists and the blocker entered once. All ten contested candidate retries entered before release of the blocker. Times are milliseconds from timer due to second physical entry. For zero backoff that timer precedes the first entry. A step deadline starts at its own admission.

| Source | Passed | First contested 5 s case | Zero backoff | p50 / p95 among observed second entries |
|---|---:|---:|---:|---:|
| Baseline | 8/11 | 8,838 | No second entry | 1,002 / 8,840 (9 entries) |
| Candidate | 11/11 | 909 | 1,778 | 940 / 1,905 (11 entries) |

Two baseline cases ended in `WF-STEP-TIMEOUT`. The third produced the expected output on a single physical call with the wrong attempt sequence. The reproduction runner repeated 8/11 versus 11/11, with candidate p50 and p95 at 936 and 1,857 ms. Missing entries are excluded from the nearest-rank percentiles and count as failures. Do not infer a timeout violation from timer delay alone. Keep [#76](https://github.com/dekrevedko/Workflow-orca/issues/76) open for the separate exact-package conditions.

### Database work and fairness

One host, 32 keys, one-second delays and 80 ms bodies. The outage variant stops background consumers before seeding, stops the first host and waits four seconds before starting a fresh one. Each run required all 32 distinct outputs, 32 body entries and one terminal per key. All measured claims settled. Entry times run from timer due to business entry. Queue age runs from the continuation's recorded occurrence to claim return. Both are in milliseconds. CPU is process CPU for startup through stop, including a final 2.1-second observation window, excluding the database process.

| Run | Calls / rows claimed | Rows per output | Peak leased rows / keys / bodies | Entry p50 / p95 | Queue age p50 / p95 | CPU ms |
|---|---:|---:|---:|---:|---:|---:|
| Baseline | 6 / 160 | 5.00 | 72 / 32 / 8 | 1,937 / 2,303 | 805 / 1,041 | 5,297 |
| Candidate | 117 / 175 | 5.47 | 9 / 8 / 7 | 1,105 / 1,813 | 277 / 878 | 6,078 |
| Baseline after outage | 5 / 162 | 5.06 | 92 / 32 / 8 | 4,636 / 5,583 | 768 / 4,345 | 3,172 |
| Candidate after outage | 117 / 174 | 5.44 | 9 / 8 / 7 | 3,751 / 4,190 | 222 / 4,320 | 3,813 |

One read requested at most eight rows on the candidate and 100 on the baseline. Multiple rows for the same key can share a worker, explaining nine transient leases across eight keys. A separate repetition recorded 114 and 119 candidate claim calls with p95 entry of 1,744 and 4,290 ms. In a separate 11.25-second idle window each build issued 12 continuation calls and claimed zero records. The call frequency stayed the same while the maximum request fell from 100 to eight.

The cost of smaller reads is substantial. Candidate claim calls per output rose from 0.19 to 3.66 on the uninterrupted run, and CPU grew about 15%. The outage run also increased CPU and did little to reduce p95 queue age. Monitor calls per output and CPU alongside entry delay. Evaluate provider-side coalescing by eligible key before changing refill limits. Preserve immediate progress with a blocked sibling and per-attempt settlement. Two short observations on a shared machine cannot establish production throughput or a latency guarantee.

### Mixed versions and rollback

Each case ran separate worker processes sharing only one database. Seed a six-second delay and stop before due. For rollback and upgrade, launch the next binary only after due. For competition start both before due. The supervisor polls committed history until terminal before opening the handle. All six cases produced one first-attempt body entry, output 73 and one terminal. The definition fingerprint, timer, instance and completion history agreed. Neither a new start nor process-to-process signaling was used to resume.

| Provider | Candidate to baseline | Baseline to candidate | Mixed hosts |
|---|---:|---:|---:|
| PostgreSQL | 3,417 ms | 1,762 ms | 1,027 ms |
| SQL Server | 4,355 ms | 3,502 ms | 980 ms |

The numbers measure due to entry, including cold startup where applicable. The previous binary won both mixed races in this run. The comparison runner also passed all six scenarios on repetition. [Rollout and rollback](../../../../docs/durable-driver-lane-host.md) assume both versions already implement the same claim and ownership protocol.

### Invoice workload and protected transactions

The [historical invoice sample](https://github.com/dekrevedko/Workflow-orca/tree/76fa666dd80801afac6cfce0fce7ffb1ebf63988/samples/OrcaCore.BusinessWorkflows) ran six unpaced DAG batches on each build. The runner registers the required posted-event writer and permits the existing CS8602 warnings. Steps, deadlines, retries, pacing and capacity are unchanged. Both runs produced 24 matching invoice records across 30 attempts, including 6 retries. Outcomes were 6 matched, 12 dispute and 6 hold. Debits and credits agreed, and final reserved and queued capacity were zero. Six batches took 258 s on the baseline and 242 s on the candidate.

[#77](https://github.com/dekrevedko/Workflow-orca/issues/77) remains separate. With `ORCACORE_RUN_KNOWN_GAPS=1`, the unproven rollback case stalled at 21 receipts, four quarantined leases and eleven queued requests per pool. Both attested rollback and verified-stop recovery drained 64/64. Faster scheduling cannot establish the outcome of an external transaction. The quarantine rule remains in effect.

## Reproduce

Use a full checkout with all three pinned commits, Python 3.10+, the repository SDK and a Docker engine capable of the two Linux database images. Choose a fresh output directory outside the repository. The [comparison runner](../../../../eng/qualification/ContinuationScheduling/compare.py) exports only the inputs it needs. It preserves the logs and fails on unexpected candidate outcomes. Select a subset with `--probes Load Mixed Retry` or compile with `--build-only`. The complete invocation also runs the historical invoice workload.

```powershell
python -B eng/qualification/ContinuationScheduling/compare.py C:/codex_scratch/workflow-orca/comparison/run01
dotnet test tests/OrcaCore.Engine.Durable.Tests -c Release
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.Hosting.Tests -c Release
dotnet run --project tests/OrcaCore.Hosting.Tests -c Release -- -explicit only
```

- [Fairness](../../../../tests/OrcaCore.Engine.Durable.Tests/Driver/DurableContinuationFairnessTests.cs) and [admission](../../../../tests/OrcaCore.Engine.Durable.Tests/Driver/DurableContinuationSchedulingTests.cs) cover due retries, recovery, shared budgets, stop at admission, throttle waits, identity and protected handoff. [Wake schedules](../../../../tests/OrcaCore.Engine.Durable.Tests/Driver/DurableContinuationWakeTests.cs) exercise disabled, lost, incompatible and saturated hints. [Hosted refill](../../../../tests/OrcaCore.ProviderCertification/ContinuationRefillTests.cs) covers one slot, partial reads, sibling progress, failure backoff, blocked release after reclaim and a throwing cancellation callback that outlives stop.
- The ordinary Release runs passed 417 Durable and 739 Ephemeral cases. Six checks initially failed to locate source or fixture files when output was redirected outside the repository. The full Durable run passed with ordinary repository output paths. The targeted provider certification run passed 29 tests. The 24 integration regressions include the #116 replacement of all 20 imports and #126's eight-worker concurrency policy.
- Each SQL provider passed 37 ownership, process-loss, handoff and stale-owner cases using `FullyQualifiedName~DurableContinuation_StaleOwner|FullyQualifiedName~OwnerProcessTests|FullyQualifiedName~InstanceOwner|FullyQualifiedName~DurableHandoff_`. All 198 ordinary hosting tests passed. Explicit mode passed 58 tests, skipped six worker-only entry points and excluded the 198 ordinary tests. The parent scenarios start their own worker processes.
- Independent reviews required the production DI limit, bounded cleanup, observation of blocked and throwing cancellation callbacks, and evidence against a newer attempt before approval. These results cover local source builds. Exact-package qualification, release-candidate endurance and any GitHub issue disposition remain separate.
