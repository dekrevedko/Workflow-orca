# Durable recovery and contention tests

This suite exercises the public workflow facade and hosted pumps against a disposable PostgreSQL 17 database. The scenarios extend the existing [real-world examples](../developers/real-world.md) with interacting workflows, application-side transactions, typed signals, multiple worker hosts, and controlled worker replacement.

## Test plan

Use distinct synthetic account batches, operation IDs, and callback IDs. Record both committed SQL balances/receipts and workflow outcomes. A successful result must agree with the ledger; retries must preserve logical operation identity and policy coordinates. Physical invocations may be repeated, so business receipts use the logical operation ID for idempotency.

Run the happy path, force a deterministic failure or scheduling boundary, and check the recovered state through a second worker. Reconcile balances and receipt counts, observe deadlines against the original workflow start, and inspect committed timer/outbox claims for the shutdown cases. Compare the observations with CR-014a, CR-018/019, DU-056, EV-060 and DR-033/034 in the canonical requirements.

### Transaction scenarios

| Scenario | Observable expectation |
|---|---|
| Aborted tax posting | A real PostgreSQL statement error aborts the receipt and balance together; retry commits both. |
| Attempt-local mutation | Failed uncommitted state cannot poison a retry. |
| Exhausted charge | All attempts roll back, no receipt or balance remains, and the workflow fails. |
| Lost bank acknowledgement | Committed posting remains one receipt after replacement and reconciliation. |
| Import retry backoff | Failed transaction rolls back, retry respects the persisted delay after shutdown. |
| Opposite account transfers | Two independent workers create a real PostgreSQL deadlock and retry the victim without violating fund conservation. |
| Repeated authored posting | Distinct visits to the same step class receive distinct operation identities. |
| Identical invoice lines | 16 equal-valued ForEach work items retain distinct receipts and join to the full sum. |
| Settlement batches | Three workers process 24 and 96 postings in waves of 24 concurrent submissions, including rollback failures and transactions holding row locks for up to three seconds. The balance and receipt totals must agree. |

### Payment and event scenarios

| Scenario | Observable expectation |
|---|---|
| Reconciliation following transient receipt failure | The retry keeps the operation ID, reconciles the original receipt, and does not see an already consumed event envelope. |
| Dynamic bank approval | A dynamic typed wait preserves the updated state and resumes on another host. |
| Out-of-order adjustment | An adjustment accepted before the original posting is consumed at the subsequent wait. |
| Offline payment batch | Two callback-only receivers accept 24 correlation-routed payments while workers are offline. Replacement workers settle the exact accounts and amounts. |
| Payroll observer cancellation | Cancelling a caller waiting for output leaves the workflow available to a different observer. |
| Terminated invoice replacement | A terminal direct route rejects a late payment and a new invoice can reuse the correlation. |
| Expired invoice replacement | The local wait fails; the subsequent invoice owns the released correlation. |
| Expired approval provenance | The detached failure must preserve the precise authored location previously exposed by the active wait. |
| Concurrent cancellation | Twelve callers across three hosts elect a single cancellation request. |
| Versioned wait snapshots | Concurrent readers and callbacks preserve version and deadline metadata for each reported wait. |
| Invoice imports during continuation drain | An expired drain window must make unentered claimed continuation work available to the surviving hosts. |

### Deadline and structured execution scenarios

| Scenario | Observable expectation |
|---|---|
| Offline renewal backlog | Hold the producer's test clock while PostgreSQL time passes the first two deadlines. All 32 timers must be unclaimed and due before replacement, with no posts yet. |
| Renewals during submission | Let two accounts finish on a live worker before staging the other 30. In both schedules, two replacement hosts use normal PostgreSQL time and the journal must end with exactly one post per account. |
| Approval followed by delay | A pending typed event survives structural Delay and worker replacement. |
| Workflow deadline while offline | An expired whole-workflow deadline beats its later renewal timer. |
| Rolling billing | An idle ContinueAsNew generation independently times out at the original deadline. |
| Reverse supplier approvals | Two parallel wait branches join in authored order regardless of delivery order. |
| Supplier timeout | The timed-out branch's typed failure appears in WhenAllOutcomes while its sibling settles. |
| Cancelled shipment | A delayed action never posts after cancellation and worker replacement. |
| Interrupted timer claim batch | A blocked PostgreSQL journal write and graceful shutdown must release all 12 outstanding due timers. |

### Transactional outbox scenarios

| Scenario | Observable expectation |
|---|---|
| Graceful dispatch shutdown | All 12 claimed statements, including unentered siblings, become immediately claimable by a healthy replacement. |
| Lost mail acknowledgement | Three workers dispatch 18 statements with retries using one committed public event ID per statement. |
| Permanently rejected mailbox | Poison code is persisted and the remaining eight statements are delivered. |

## Running

The tests require Docker and the SDK pinned by global.json. From the repository root:

```powershell
dotnet test tests/OrcaCore.Integration.Tests/OrcaCore.Integration.Tests.csproj --filter "FullyQualifiedName~TransactionRecoveryTests|FullyQualifiedName~PaymentRecoveryTests|FullyQualifiedName~DeadlineRecoveryTests|FullyQualifiedName~OutboxRecoveryTests"
```

Run a focused case by substituting its method name for the filter. All databases are disposable and the data and dispatch destinations are synthetic. The four classes in the command above construct their worker hosts within the integration-test process. The clearing cases below launch separate operating-system processes. All workloads use bounded development-scale contention.

## Interbank clearing after repeated process crashes

Run the [four clearing controls](../../tests/OrcaCore.Integration.Tests/RealWorld/ClearingCrashTests.cs) with Docker and the .NET 10 SDK on PATH.

```powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~RecoverInterbankClearingAfterRepeatedCrashes"
```

Each bank owns a PostgreSQL workflow schema. Both banks write to the same [clearing ledger](../../tests/OrcaCore.Integration.Tests/RealWorld/ClearingLedger.cs). A batch has 16 sequential slices of 1,000 merchant payments. A single SQL transaction commits the slice receipt and payments together. At slices 2, 7 and 12 the banks also update two clearing accounts in opposite order. A separate connection records each PostgreSQL deadlock victim (SQLSTATE `40P01`) after rollback.

The parent starts one worker process per bank. After each crash it launches either one or two replacements per bank. Two replacements compete for the same bank's workflow. The explicit `ClearingWorker` method is a child entry point launched by the test. Each child exits abruptly when both banks reach the selected boundary, without stopping the workflow host. The database stays online. Each replacement wave advances the injected workflow clock by six minutes to model downtime beyond the previous five-minute claim leases. The tests do not measure wall-clock recovery latency.

| First stop at slice 5 | Second stop at slice 10 | Committed slices per bank after each stop | Payments after recovery |
| --- | --- | --- | --- |
| Transaction open | SQL committed before step return | 4 then 10 | 32,000 |
| SQL committed before step return | Transaction open | 5 then 9 | 32,000 |

After each stop the parent checks every committed payment, both clearing balances, operation identities and deadlock evidence. Interrupted slices must replay with their original operation ID and attempt 1. With one worker per bank, each deadlock victim must also reach attempt 2. With competing workers, another physical invocation can commit before the failed attempt wins the workflow transition (see [#130](https://github.com/dekrevedko/Workflow-orca/issues/130)). Fresh hosts reopen the original instance IDs and check completed status and outputs of 16,000 and 32,000 cents.

### Retry and timeout cases

Run five more cases with two competing replacements per bank. Each case includes six abrupt worker exits across two waves and reopens the original instances on fresh hosts.

```powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~RecoverClearingAcrossAttemptDeadlines"
```

The clock advances six minutes between worker waves. At slices 5 and 10 the test records each physical call's operation ID, policy attempt and worker wave. RetryDelay and WorkflowDeadline stop while both banks have an outstanding four-second timer for attempt 2. A retry starts its timeout on admission, so time spent offline during backoff cannot expire that attempt. ExpiredRetry and ExhaustedRetry instead force the first call to fail and wait for both banks to enter attempt 2 before crashing. One stop follows a rollback and the other follows a commit with a lost acknowledgement. [CR-019](../specs/04-requirements-core-runtime.md#cr-019-stable-step-operation-identity) requires an expired attempt to consume its existing budget before any further dispatch.

| Case | Boundary at worker exit | Expected recovery | Final payment rows across both banks |
| --- | --- | --- | ---: |
| ExpiredInFlight | Attempt 1 was executing with a one-minute timeout | Attempt 2 runs with the same operation ID | 32,000 |
| RetryDelay | Attempt 2 was scheduled with a 15-minute timeout | Attempt 2 runs after the delay | 32,000 |
| ExpiredRetry | Attempt 2 was running with a one-minute timeout | Attempt 2 expires offline and the next physical call is attempt 3 | 32,000 |
| ExhaustedRetry | Attempt 2 was running and is the last allowed | The join reports both timed-out items and completes the remaining slices | 30,000 |
| WorkflowDeadline | The second outage crosses a nine-minute workflow deadline | Both instances time out before any final-wave posting call | 20,000 |

In `ExhaustedRetry` the SQL receipt and workflow outcome answer different questions. Slice 5 committed before the acknowledgement was lost. Slice 10 rolled back. Each bank therefore has 15 committed slices and 14 acknowledged successes. The test checks both item indices and timeout codes in `WhenAllOutcomes`. In `WorkflowDeadline`, slice 5 recovers on attempt 2, slice 10 commits, and no remaining slices may run.

## Historical contract discrepancies

On baseline 232ead5b with .NET SDK 10.0.403 and PostgreSQL 17 Alpine, the complete 32-case run yielded 27 passes and five expected-behavior regressions in 59 seconds. These regressions now run by default. The table records the original observations.

| Regression | Observation | Issue |
|---|---|---|
| ExpiredBankApprovalIdentifiesTheExactAuthoredWaitInPublicFailure | Expected workflow:$/n:00000002, actual workflow:$ | [#108](https://github.com/dekrevedko/Workflow-orca/issues/108) |
| GracefulMailerShutdownReleasesEveryClaimedStatementForPeer | 11 of 12 claims stranded; replacement delivered 1 of 12 after three seconds | [#113](https://github.com/dekrevedko/Workflow-orca/issues/113) |
| GracefulTimerWorkerShutdownMakesUnenteredRenewalTimersAvailable | 11 of 12 timers stranded; replacement completed 1 of 12 after three seconds | [#115](https://github.com/dekrevedko/Workflow-orca/issues/115) |
| RollingBillingGenerationKeepsOriginalAbsoluteDeadline | Remained Waiting beyond the original deadline | [#101](https://github.com/dekrevedko/Workflow-orca/issues/101), independently reproduced |
| ContinuationDrainDeadlineReleasesClaimedButUnenteredInvoiceImports | 15 and 20 distinct instance IDs retained claims across two runs; replacements completed 8 of 20 in each run | [#116](https://github.com/dekrevedko/Workflow-orca/issues/116) |

The bounded-load runs passed for 24 and 96 postings on that baseline. Later runs of ThreeWorkersConserveBalancesAcrossConcurrentSettlementBatches exposed a concurrent start race ([#88](https://github.com/dekrevedko/Workflow-orca/issues/88)). Both sizes run by default.

The settlement deadlock test verifies the PostgreSQL deadlock, balances and receipts. [DR-035](../specs/16-requirements-durable-driver.md#dr-035-multi-host-scale-out-story) permits competing workers to execute the same attempt. The clearing tests verify the retry ordinal of the deadlock victim when there is a single worker per bank.

See the [resource lease and protected transaction catalogue](real-world-resource-leases.md) for multi-pool admission, verified quarantine recovery and management reads. The [recovery follow-up](real-world-recovery-followup.md) covers lease deadlines, DAG recovery, typed payment resumes and ephemeral SQL settlement.
