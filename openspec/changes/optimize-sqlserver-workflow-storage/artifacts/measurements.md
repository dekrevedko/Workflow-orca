# SQL Server design evidence

[Selected observations](samples.json) include hashes of the original local result files. Disposable .NET 10, SqlClient 6.1.3 and SQL Server 2022 (16.0.4255.1). These are hypotheses and regression targets only. The [earlier storage qualification](../../isolate-workflow-storage-contention/artifacts/qualified.md#L34) provides the original statement counts.

## Instrumented workflow engine

For the inline integer initialization and completion workflow, 3,904 filtered Query Store executions over 32 starts means 122 per start. A separate 12-start driver trace after three warmups counted 174 commands and about 228 round trips per start. Combining shared admission with activation, aggregate acquisition with conditional creation and read, and reusing the locked authority with fresh time yielded 111 commands and about 165 trips. The prototype retained 20 explicit commits. It did not establish equivalent timeout behavior.

For the 96-workflow, one-second timer workload with eight continuation workers, compare two trials per arm, reversing order. Batching alone on Windows cut mean time to all outputs from 27.97 to 25.26 seconds. With compact transport it dropped to 19.42 seconds. An earlier paired Windows trial improved all-output time but mean handle p95 regressed from 2.54 to 3.02 seconds. The Linux comparison was inconclusive. A stock run failed its post-stop dispatch assertion after outputs. Six more stock runs passed, three instrumented. One combined arm in an excluded overlapping run timed out in synchronous catalog admission. Preserve these failures. Neither the attribution nor a resolution is established.

The observed Windows packet-size sensitivity disappeared on the Linux client inside Docker. Sequence caching failed a new worker's schema check. Forced delayed durability was a disposable negative control only. No setting change is justified.

## Separate storage microbenchmark

Seven synthetic inserts per decision with 256-byte checkpoints, five warmups then 64 writes per case in two opposite orders, yielded average Windows medians of 9.67 ms for generic records, 9.52 ms dedicated and 6.17 ms dedicated batched. The fixture omits the engine's guards and protocol. A schema replacement cannot be inferred from it.

In a separate Linux-client discovery rerun with 65,536 queued records, half for one stream and the remainder across 256, both the ordered earlier-sibling anti-join and its forced-hash variant exceeded 30 seconds. Grouped minimum took 6.48 ms median. With distinct streams grouped minimum took 51.02 ms and the ordered query 0.48 ms. Compare eight eligible heads under alternate ordering for 16 samples after two warmups. This fixture uses a fixed lane, ordinal, delayed record and live exclusion. It omits actual claims. The initial Linux queue run stopped on timeout after the write trials. The rerun recorded timeouts per shape. A passing Windows sample on another database does not explain that failure.
