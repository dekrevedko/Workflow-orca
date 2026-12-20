# Durable step completion and timeout recovery

In the model, two workers can read the same admitted step attempt and prepare different outcomes. Each submits its own observed stream revision. The first successful compare-and-swap (CAS) fixes both the policy outcome and the committed workflow state. The SQL providers also check the execution grant before comparing stream versions. A replacement that reads an expired in-flight attempt applies its timeout policy before invoking user code. [DR-019 and DR-AC-024/025](../../../docs/specs/16-requirements-durable-driver.md)

## Model bounds

The initial state contains one committed, in-flight visit outside `UnderLease`, ordinal 1, version 1, one absolute deadline and known initial bytes. Each worker holds a separate snapshot. Their successful bodies produce distinguishable bytes, so overwriting the winner with the other body's result is observable. A physical replay uses the same operation, ordinal and deadline. Worker A can die before writing or lose the acknowledgement of a committed success. Worker B remains available for recovery.

The clock distinguishes the interval before each persisted deadline from expiry. Crossing the boundary makes the timeout selectable and stops new successful body observations for that attempt. A success already selected can submit after expiry. The model abstracts timer delivery and the local task selector. The code observes author results before capture and compares the persisted absolute deadline independently of timer callback delivery. [Step execution](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Helpers.cs) and [winner selector](../../../src/OrcaCore.Engine.Durable/Driver/DurablePolicyWinnerSelector.cs)

Each journal entry represents one winning policy command. With budget left, the model combines retry preparation and admission into one action that retains the previous state and sets a new deadline with zero backoff. On the last attempt it commits failure. A token-ignoring body can return after the next ordinal succeeds. A late physical return carries no authority to change the committed bytes. The logical revision advances once per winning command and abstracts provider-specific journal event counts. [Admission, retry and completion](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs)

In this model, preparing and committing a zero-backoff retry share one logical timestamp. The driver writes two checkpoints. The timeout decision reserves the next ordinal without an in-flight attempt or a deadline. A later dispatch admission computes the new deadline and marks the attempt in flight. The model abstracts the interval between these commits. “Completed” in the model means the step outcome has committed. A real workflow can still have an End transition to drive. [Retry preparation](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs)

## What TLC checked

| Profile | Result |
|---|---|
| Safety1, Safety2 | At D04 qualified source `9cc435c0`, all374 and5,973 reachable states respectively satisfy unique winners, identity and deadline stability, exact budget accounting, and winning-state preservation. |
| Progress1, Progress2 | Under weak fairness for clock advancement and the actions of recovery worker B, the visit settles and every lost success acknowledgement leads to a terminal reread. Progress allows an abandoned body to run forever. |
| ReplayBeforeDeadline, RecoverAtDeadline | After A dies, B can physically replay before the original deadline or prepare timeout on an expired read. |
| TimeoutWinsCAS | A has selected success. B commits timeout first and the store rejects A's stale success. |
| LostSuccessAck | A selects success. B reads the expired attempt. A commits and loses the acknowledgement. The store rejects B's stale timeout, and B rereads A's exact bytes and committed revision. |
| LateBodyAfterRetry | The first attempt times out. The retry succeeds. The first body's subsequent physical return preserves the retry's bytes. |
| SkipCAS, RefreshDeadline, PublishLateBytes, ExtraRetry | TLC detects each mutation through its named invariant. |
| LateBusinessElection | With CAS intact, a success elected at the deadline violates the independent TimelyBusinessSelection invariant. |
| NoClock, NoRecovery | Removing either fairness assumption admits a trace that never settles. |

Reachability profiles deliberately negate the target state. Their expected invariant violations supply traces. Safety uses no fairness assumptions. The scope covers two policy budgets (1 and 2), one logical visit and one optional loss of A. Fixed-delay timers, external effects, leased execution, workflow-level deadlines, provider transactions and real host timing require separate executable checks.

Run from the repository root. The runner writes the checked inputs, per-profile TLC logs, source manifest and results under the ignored `.codex-run` directory.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/durable-step-outcome -ModuleName DurableStepOutcome -CheckLivenessAtEnd
```

## SQL restart schedules

Two hosts share a database in the seed process. A admits attempt 1 at time zero with a 60-second
deadline. The test pauses A's success before the provider append. B observes provider time at
60 seconds. PostgreSQL and SQL Server use the same schedules and check for the exact
`Workflow execution authority was superseded.` error.
[Driver scenarios](../../../tests/OrcaCore.Hosting.Tests/DurableStepOutcomeTests.Scenarios.cs) and
[provider clock](../../../tests/OrcaCore.ProviderCertification/OutcomeProviderClock.cs)

- **Timeout wins.** B takes ownership and prepares a timeout against the original stream version.
  The provider rejects A's delayed success while that version is still current. B then commits.
  None of the rejected event IDs can appear in the journal.
- **Success commits and the acknowledgement is lost.** A commits while its grant is valid.
  The test withholds the response and resubmits the same packet through B's store at expiry.
  That duplicate uses the winner's event IDs. The provider rejects it and B never prepares a timeout.

The [controller](../../../tests/OrcaCore.Hosting.Tests/DurableStepOutcomeTests.ProcessRestart.cs)
kills the seed. At 91 seconds the replacement checks the checkpoint version, payload hash and
journal IDs before calling `StartOrGetAsync` with the original key. Background pumps stay stopped.

| First SQL commit | Retry budget | Crash boundary | Expected after restart |
|---|---:|---|---|
| Timeout | 1 | Step failure and terminal failure committed. | Failed with step timeout, state 10 and zero further body calls. |
| Timeout | 2 | B reserved ordinal 2, then admitted it with a deadline at 120 seconds and entered its body. | The replacement replays ordinal 2 with the original operation ID and completes once with state 22. |
| Success | 1 or 2 | A is still waiting for its append response after the duplicate was rejected. | Recovery drives End with state 11 and zero further body calls. |

The earlier run at `43bb9f6` passed four cases each on PostgreSQL 17 and SQL Server 2022,
with a hard-killed seed and a new recovery PID in each case. Those fixtures checked
expected-version conflicts. That evidence predates grant validation. The
`DurableDeadlineWinnerRaceTests` cover local winner selection separately. The older
`DurableDeadlineExecutionTests.cs` file is compile-excluded.
[Durable test project](../../../tests/OrcaCore.Engine.Durable.Tests/OrcaCore.Engine.Durable.Tests.csproj)

A token-ignoring body's return after timeout and an already completed retry is a separate TLC witness.

Run the explicit SQL cases on a Docker host from the repository root. Each command executes four
cases and records the killed PID, replacement PID, final status, state and recovery ordinals.

```powershell
dotnet run -c Release --project tests/OrcaCore.Hosting.Tests -- -explicit only -method OrcaCore.Hosting.Tests.DurableStepOutcomeTests.PostgreSqlProcessRestart -showLiveOutput -xml postgres.xml
dotnet run -c Release --project tests/OrcaCore.Hosting.Tests -- -explicit only -method OrcaCore.Hosting.Tests.DurableStepOutcomeTests.SqlServerProcessRestart -showLiveOutput -xml sqlserver.xml
```


D04 extends the model with selection-time ghost evidence. TimelyBusinessSelection checks success selection against the actual attempt deadline in both local and committed state; it permits a timely decision to commit later. LateBusinessElection removes only the selection guard, leaving CAS intact, and must violate exactly that invariant. There are now16 profiles. The D04 runtime matrix directly covers absolute clock boundaries, early timer notification, slow capture in all three adapters, requested cancellation, late physical slot/token ownership and timer cleanup. Historical SQL and model executions above are not current-tree qualification; see durable-coverage/D04-evidence.json when finalized.
