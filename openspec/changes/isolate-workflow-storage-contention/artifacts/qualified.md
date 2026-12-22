# Workflow storage qualification

Scope is the reviewed candidate in this change. SQL Server remains experimental. This is local engineering evidence on disposable databases. No release, supported throughput, production migration or SQLite certification is implied.

## What changed under contention

The [predecessor](measurements.md) blocked a disjoint SQL Server start at both the authority and append pauses in all six trials. Changing only initialization recovered three of six. A shared workflow document still made unrelated work compete. The replacement stores immutable stream facts separately from indexed work and locks the affected keys. The [protocol](qualification.md) distinguishes server-observed blockers from observation deadlines.

- PostgreSQL at `cea5fddb` and SQL Server at `e799591f` each completed all six disjoint authority and append trials and all six wait-key trials before release. All six matching or conflicting starts on each store waited on the writer. Each successful pair was checked again on a new connection and in a different process. The wait names, session IDs, verdict and time of observation are in the tables and JSON. Reopening cleanly is distinct from crash or multi-host takeover testing.
- Under competing load the earlier SQL Server authority and existing-wait observations each missed one four-second deadline. No peer block was observed in those two trials. They remain failed observations. Tail scans in the PostgreSQL history experiment returned one row via the stream/version index, with two shared buffer hits. SQL Server used clustered seeks for the head and suffix. Full history grew from 42 to 168 event rows with the same target. The lab counts event characters decoded for other streams, excluding framing and other record families.
- Every 96-start SQL Server attempt in r1 failed. The [allocator experiments](turns.md) isolated range allocation as a separate source of contention. The revised allocator in r2 completed both grouped and both ungated trials. Both single-record trials failed the first-head assertion after output. The logs lack the count and cannot attribute those failures conclusively.
- A separate two-connection test proved a gap at `e799591f`. After selecting a page and before the final capability check another writer could lock a selected authority. The final read could skip that workflow after refill had ended. The first two attempts to combine a forced seek with JSON evaluation produced SQL 8622. In `71af9ca9` selection seeks and pins the chosen authority payloads, then checks their coordinates separately and refills skipped slots. The test verifies an unrelated writer can still enter, the chosen authority rejects a competing exclusive lock, and a skipped workflow preserves its turns and attempt. All 27 selection, grouping and mixed-outbox cases passed including process restart. The burst assertion remains in place.

## Final burst results

All six measured 96-start trials passed on each provider, using the last measured revision for that provider. Each SQL Server trial recovered 96 distinct streams, returned the expected values, recorded one execution, timer and terminal fact per stream and left zero claimed attempts at drain. Both grouped and both single-record trials served eight distinct heads on the first read. The two ungated trials first read an empty queue and later served all 96.

| Provider | Grouped requests | Single-record requests | Ungated requests |
| --- | --- | --- | --- |
| InMemory | 341, 304 | 444, 454 | 296, 365 |
| PostgreSQL | 214, 225 | 291, 332 | 224, 227 |
| SQL Server | 145, 141 | 173, 180 | 144, 147 |

The two grouped SQL Server trials used about 19% fewer continuation reads in aggregate than the two gated single-record trials (286 vs 353). SQL Server took 28.65 to 61.99 seconds to produce all results, across modes. PostgreSQL took 5.37 to 7.79 seconds and InMemory 3.17 to 3.21 seconds. Runs were local, at different times and with different background work. Fewer requests by themselves do not establish lower latency. There is still substantial SQL Server overhead. Measure the per-claim work and repeated eligibility scans under representative active and retained data before promoting this provider.

## Pressure and restart results

The final concurrent SQL Server series passed 26 of 27 schedules. In all three rounds, both unrelated start schedules and both wait-key schedules completed before the barrier was released. All six matching or conflicting submissions waited. Each of these eighteen schedules then passed the independent connection and process checks. All three control and all three retained-history rounds passed. Each point-tail plan used a clustered seek on the event table returning one row. Point-tail reads decoded only the requested stream and claim/release decoded no workflow events. Through r5 the start metric excludes reads outside the batch of 32 starts. It cannot distinguish cross-reads within that batch.

With sixteen eligible heads the first pressure round timed out (SQL -2) on the wide claim in the stale-holder check, after the timed loops. This round is excluded from the percentile table. It ran alongside native provider tests. Two later rounds under pressure passed, including rejection of the retired attempt. This does not establish that host load caused the timeout. Keep the original limits in place and follow up on the cost of a full page of claims under contention.

In a separate repeat without competing suites (r4), all three high-pressure repetitions passed on the same revision with the original bounds. The second control showed a negative delta of 65 statements on point reads. That observation is invalid, even though the returned events were correct. It is preserved in the raw results and excluded from the percentiles. The revised collector flushes Query Store outside the timed region before each snapshot. All timings include the documented workload and instrumentation specific to that run. The counters cover statements mentioning the provider prefix. A single command can include several statements. Use them to locate expensive paths and separately count commands before choosing a batching strategy.

All nine isolated r5 repetitions passed, including 99 rejections of superseded attempts and nine clean reopens in a fresh process. For each group of 32 operations the collector counted 96 provider statements for point reads, 480 for claim and release, and 3,904 for starts. Across the three cohorts (96 samples per operation per cohort), point-tail p99 ranged from 3.99 to 6.18 ms, claim and release from 189.16 to 230.73 ms, and start from 421.52 to 442.36 ms. These are sequential operations on a host without competing qualification suites. Compare the concurrent results separately. Inspect the start path first, especially the repeated authority, projection and reservation commands. Preserve their atomic boundaries in any optimization.

The r6 follow-up checked individual operations in a full-size retained-history cohort on each server. Each of the 32 starts on each server decoded events only from its own returned stream. The 32 point reads each decoded one event for the intended target. None of the 32 claim/release cycles on either server decoded an event. Both fresh-process verifiers passed. These checks cover the measured operations in that cohort. Earlier start observations retain their batch-level interpretation.

See [verification by suite](verification-results.md) for crash, takeover, recovery and deployment coverage.

## Reading the results

The [tables](qualification/tables.md) include individual trials and nearest-rank percentiles. [Burst data](qualification/bursts.json) retain all per-start latencies, warmups, failures, outcomes and claim summaries. Burst manifests record the revision, SDK, processor count, template hashes and instrumented pump. The two C# template hashes precede the transformations by candidate.py. They identify the inputs and cannot establish the identity of the executed binary. The paired lab records separate source hashes for its generated test project. The paired and pressure files contain server versions, wait and resource samples, plan operators, reads, payload work, counters and fresh-process results.

| Run | Revision | Evidence |
| --- | --- | --- |
| r1 and storage1 | `cea5fddb` | All three bursts, [PostgreSQL](qualification/storage1-native-PostgreSql.json) and [SQL Server](qualification/storage1-native-SqlServer.json) |
| r2 | `e799591f` | SQL Server burst and [storage](qualification/r2-native-SqlServer.json) |
| r3 | `71af9ca9` | SQL Server burst and [storage](qualification/r3-native-SqlServer.json) |
| r4 | `71af9ca9` | [Isolated pressure repeat](qualification/r4-native-SqlServer.json) |
| r5 | `71af9ca9` | [Isolated pressure with boundary flushes](qualification/r5-native-SqlServer.json) |
| r6 | `71af9ca9` | Per-invocation scope on [PostgreSQL](qualification/r6-native-PostgreSql.json) and [SQL Server](qualification/r6-native-SqlServer.json) |

Each successful 96-start row is a separate process with one schema. p95 and p99 cover 96 individual starts through handle return. Submit is wall time for all submissions, output is elapsed time from starting submissions through the last result, and drain is additional. CPU and allocated MiB are for the host process, including startup and shutdown. Requests count continuation reads, including empty reads. SQL calls are diagnostic statement counts from PostgreSQL statistics or the SQL Server plan cache, subject to eviction. They do not count network round trips. Grouped and disabled both gate the first continuation read until submission completes. Disabled takes one record per instance. Flow opens the gate immediately, so it checks first-read capacity without assuming future submissions already exist. A failed run has no verified latency sample. The 16-start warmups are excluded from the tables.

Pressure percentiles pool the individual measurements of successful rounds only, grouped by run, store, cohort and operation. The controls leave one head eligible. Pressure leaves sixteen eligible. Each round measures 32 suffix reads, 32 claim/release cycles and a separate series of starts. Keep r1 and r2 failures visible. The first SQL Server history run lost a sampler and another had invalidated plan counters. All three history repetitions in r2 lost counter validity. The revised pressure lab uses Query Store in isolated SQL Server databases. Its three smoke cases passed. [Lab notes](lab/storage-lab.md) explain capture differences and limitations. CPU load, competing local tests, container startup and different counter sources rule out a precise speedup claim. Two burst replicates per mode cannot support a service-level objective.

## Reproduce

Use the pinned SDK and Docker images in the protocol. In PowerShell, run from the repository root with fresh paths. Repeat with the other revisions and supported stores listed above. The current runner includes more first-claim failure detail and the revised SQL Server pressure counters. Earlier observations are retained as recorded. The benchmark exports production sources by Git revision and changes only its own disposable measurement copy.

~~~powershell
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
$lab = 'openspec/changes/isolate-workflow-storage-contention/artifacts/lab'
$dest = 'C:\codex_scratch\workflow-orca\storage-repeat'
$rev = git rev-parse 71af9ca9
python -B "$lab/candidate.py" "$dest/r3/burst-SqlServer" SqlServer --revision $rev
python -B "$lab/candidate_storage.py" "$dest/r3/native-SqlServer" SqlServer --revision $rev
python -B "$lab/candidate_storage.py" "$dest/r5/native-SqlServer" SqlServer --revision $rev --suite pressure
foreach ($store in 'PostgreSql','SqlServer') {
    python -B "$lab/candidate_storage.py" "$dest/r6/native-$store" $store --revision $rev --suite scope
}
python -B "$lab/summarize.py" "$dest/report" "$dest/r3" "$dest/r5" "$dest/r6"
~~~

## Remaining risks

1. Measure governance separately. Shared governance and resource documents, reverse subscription validation and maintenance can still create contention. Track history bytes, claim depth, lock waits, query plans and write amplification before selecting further projections.
2. Investigate PostgreSQL table-level serialization under concurrent pool mutation separately. The observation fix ensures consistent reads. It leaves the mutation protocol in place.
3. Keep the SQL Server admission, large-batch turn allocator and continuation guard under mixed-load observation. Query Store and cache counters can disagree. Retain separate performance and correctness decisions. Repeat with representative data and defined budgets before any support-tier change.
