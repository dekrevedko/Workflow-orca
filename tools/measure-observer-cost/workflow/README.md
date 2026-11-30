# Durable workflow output wait subprobe

Run against product commit `ed1caad9`. Copy `WorkflowWaitCost.cs` into `tests/OrcaCore.ProviderCertification/`. Copy `WorkflowPostgreSql.cs` and `WorkflowSqlServer.cs` into their matching `tests/OrcaCore.Providers.<provider>.Tests/` projects. In the disposable checkout only, make each existing `public sealed class <provider>ProviderCertificationTests` declaration partial. The shared project already links the forwarding `DagEventStoreProbe`.

Build each test project in Release with warnings as errors. Set `ORCA_WORKFLOW_COST_OUTPUT` to a fresh absolute JSONL path for one provider and round. Run that provider's project with `dotnet test <project> -c Release --no-build --filter FullyQualifiedName~MeasureWorkflowWaitCost --logger trx`. Run serially with the other database and with the DAG workload. The fixture creates one PostgreSQL database/container per case or a fresh SQL Server schema per case. Require exactly four successful cases per provider per round and one JSONL row for each population (1, 10, 100, 1000). Start a second run with a new output path for repeatability.

Each cohort observes one pending workflow from one host. Another independently constructed host creates and completes that instance. The stores have independent pools with a maximum of 16 physical connections each. Pooling stays enabled. Neither host runs background dispatch or receives an in-process notification from the other. Calls use the normal public start, handle, output wait and event ingress APIs. An untimed pending output query warms the basic reader path before subscriptions start.

Every duration uses a monotonic wall clock. Initial time covers starting all public waits through the last caller arming its first timer. One warmup tick precedes five measured steady ticks. Each tick advances the reader's fake one-shot timer clock by one second only after all the callers have armed. Elapsed time ends when every pending caller has read and rearmed, or when every terminal caller has returned 42. Dispatch time is the synchronous duration of the artificial clock advance, included in elapsed time. Remote event acceptance wall time is recorded separately. The writer verifies the terminal result, the reader performs no reads before the next tick, and every wait is still pending when that tick begins. Timing starts as the permitted tick fires, so it excludes any wall-clock wait for that next tick.

Counts wrap completed public provider-port operations only on the observing host. Pending phases must perform exactly one projection read and zero checkpoint reads per waiter. The terminal phase must perform one of each. Setup, writer verification and timer/SQL writes are outside these counts. An SQL Server provider read may load and decode a workflow document. The measurements do not report distinct rows or physical database I/O per call. Pool queueing, framework scheduling and output decoding are included in the all-caller elapsed time. Synchronous ticks intentionally model a simultaneous burst, not a distribution of client arrival times. Five steady samples in a run support reporting their raw values and median; the terminal value is a single observation in each run.

## Results at ed1caad9

Each cell contains two independent rounds in milliseconds. Each steady value is the median of five synchronized pending ticks. Each terminal value is a single tick-to-last-caller observation. Round A ran PostgreSQL first; round B ran SQL Server first. A short in-memory control build overlapped the opening seconds of the first PostgreSQL round. The reversed round ran without that overlap.

| Provider | Waiters | Steady tick A / B | Terminal tick A / B |
| --- | ---: | ---: | ---: |
| PostgreSql | 1 | 1.3 / 1.3 | 2.8 / 2.5 |
| PostgreSql | 10 | 1.9 / 1.7 | 3.3 / 3.4 |
| PostgreSql | 100 | 12.8 / 13.0 | 19.7 / 20.3 |
| PostgreSql | 1000 | 126.2 / 116.4 | 337.1 / 178.9 |
| SqlServer | 1 | 1.0 / 0.8 | 2.1 / 2.0 |
| SqlServer | 10 | 11.5 / 9.7 | 6.6 / 4.3 |
| SqlServer | 100 | 9.7 / 9.1 | 19.5 / 17.6 |
| SqlServer | 1000 | 93.7 / 94.6 | 245.0 / 219.7 |
