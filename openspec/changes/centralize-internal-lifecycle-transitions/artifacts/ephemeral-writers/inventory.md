# Ephemeral status writers

This is the inventory that [task 2.4](../../tasks.md) asks for before it changes the engine. It records the current behavior and makes no product change. Task 2.4 stays open.

**Source:** `1ae2fb34`. Its `src` tree differs from master `341adb1b` only by tasks 2.1 to 2.3, and `341adb1b` has the same `src` tree as `1f3014f2`. Line numbers refer to this source. [decisions.md](../decisions.md) keeps the older baseline `5aa87e41`.

## Result

- `WorkflowInstance.Status` has a private setter, so its 17 assignments in [WorkflowInstance.cs](../../../../../src/OrcaCore.Engine.Ephemeral/Execution/WorkflowInstance.cs) are all the status writers.
- Only line 975 applies the target that the rule table returns. Six sites check the table and then assign a status separately. Two of those skip the check when the instance is already waiting. Failure does not use the table at all.
- Four behaviors disagree with the table or the specifications. They are listed under [Disagreements](#disagreements). The first one must be resolved separately before task 2.4 can route failures through the table.

## Who may write

One reader per instance runs every status write, including controls that arrive while a step body is running. Step bodies and selectors run elsewhere on detached state. `TryRequestCancellation` is the exception that runs on the caller's thread. It changes a flag and two timestamps under `snapshotGate`, never the status.

## Status assignments

| Line | Method | Change | Kind | Rule used today |
|---|---|---|---|---|
| 80 | Constructor | new to Running | Creation | None. Ephemeral never stores `Pending`. |
| 975 | `ApplyTerminalTrigger` | Running or Waiting to Cancelled, Terminated or TimedOut | Command | Applies the table's target under `snapshotGate` |
| 391 | `FireDelayAsync` | Waiting to Running | Command | Checks `MatchWait`, discards the target |
| 446 | `FireWaitTimeoutAsync` | Waiting to Running | Command | Checks `MatchWait`, discards the target |
| 512 | `ResumeWaitAsync` | Waiting to Running | Command | Checks `MatchWait`, discards the target |
| 226 | `EnterWait` | any to Waiting | Registration | `InMemoryExecutionStateAdapter.Steps.cs:34` checks `EnterWait` only from Running |
| 348 | `EnterDelay` | any to Waiting | Registration | `SuspensionScheduler.cs:19` checks `EnterWait` only from Running |
| 696 | `Complete` | Running to Completed | Command | `InMemoryExecutionStateAdapter.cs:377` checks `Complete` first. The method then checks the deadline, the cancellation flag and terminal status again. |
| 749 | `Fail` | Running or Waiting to Failed | Command | None. It has its own status check and builds the same error text. |
| 112 | `ApplyStructuredStatus` | Running to or from Waiting | Projection | `ExecutionStatusDeriver` |
| 371 | `RestoreRunningWhenRuntimeWorkIsClear` | Waiting to Running | Projection | No waits or timers left |
| 415, 494, 553 | After a resumed turn | Running to Waiting | Projection | Some wait or timer remains |
| 407, 481, 540 | Failed turn that committed nothing | any to Waiting | Rollback | None, and no terminal check |

Callers of line 975:

- **Cancel:** `ApplyStop`, `EvaluateAsync` and `AcceptResultAsync`.
- **Terminate:** `ApplyStop`, `StopInstanceAsync` before acceptance and `AbortProvisionalStartAsync`.
- **Timeout:** `ApplyStop`, timer dispatch, event delivery, subscription wake, the interpreter loop, the deadline alarm, `MatchPendingEventAsync`, selector and step supervision, and the redirects inside `Complete` and `Fail`.

## Related state that is not a status write

| State | Where | Why it matters to 2.4 |
|---|---|---|
| Cancellation flag | `TryRequestCancellation`, line 789 | Ephemeral never stores `CancellationRequested`. `EphemeralWorkflowFacade.cs:479` projects it from this flag. The table's three `CancellationRequested` rules are therefore never evaluated here. |
| Published snapshot | `ToSnapshot` line 838, `PublishState` line 907, `PublishStepSnapshot` line 1048 | Only `PublishState` exposes a terminal snapshot, after the root state is detached. Keep this order. |
| Lifetime | `SignalTerminal` in `Complete` and `ClearRuntimeWork` | The reader, timers and controls use `Lifetime.IsTerminal`, not the stored status. |
| Off-reader status reads | `InMemoryExecutionStateAdapter.Resources.cs:151` | Cleanup reads the raw status without the gate. It names three terminal statuses and grants nothing. |
| Off-reader snapshots | `MarkStuckStep` from its timer callback, `EvictInstance` and `EvictTerminalInstances` | They read the status under `snapshotGate` and can publish a nonterminal snapshot. |

## Where the winner is chosen

`InstanceDecisionOrder.Elect` has two callers: `ApplyStop` and `StepAttemptDecision.Elect`. Every other path compares the clock with the deadline itself. All of them treat equality as due.

- **Engine:** `EphemeralWorkflowEngine.cs` lines 206, 215, 689, 753, 822 and 887. Line 206 tests the remaining time.
- **Interpreter:** `InMemoryExecutionStateAdapter.cs` lines 132, 529 and 697.
- **Supervision:** `InMemoryExecutionStateAdapter.Callbacks.cs` lines 29, 49 and 62.
- **Instance:** `WorkflowInstance.cs` lines 326, 688 and 733.

Task 2.3 tested which due control wins. It did not test these comparisons, so 2.4 needs equal-deadline cases for the paths it changes.

## Disagreements

These are recorded, not resolved. Each was reproduced on an instrumented copy.

### 1. A waiting instance can fail, but the table has no such rule

`Fail` accepts Waiting. The reviewed matrix leaves `Waiting` with `Fail` empty, so the current table would refuse this call. The refusal can be silent: `HandleBackgroundResumeFailure` catches the lifecycle exception, and the instance never ends. Forcing `Fail` through the current table left probe P1 unsettled and failed three existing cases. That run had to be stopped at its time limit, so there may be more.

There are two causes:

- **The stored status is stale.** A step that resumes after a retry delay or a resource grant runs while the stored status is still Waiting. If it fails, the instance goes directly from Waiting to Failed.
- **The instance really is waiting.** `HandleBackgroundResumeFailure` ends an instance when its resource grant or retry continuation faults. By reading, the fiber can still be blocked at that point.

The suites produced each path twice.

**Governing requirements:** [CR-014](../../../../../docs/specs/04-requirements-core-runtime.md) requires a step that fails after its policy is exhausted to move the instance to `Failed`. The [failure requirement](../../../../specs/state-driven-runtime/spec.md) requires an explicit transition with error details. Neither exempts a waiting instance. CR-030 requires an explicit table but does not list this transition.

**This change cannot add the rule by itself.** [contracts.md](../contracts.md) allows no new legal business edge, and the [design](../../design.md) says to withhold the migration and resolve a missing edge separately, without blessing observed behavior.

**Recommendation:** propose `Waiting` with `Fail` to `Failed` as a reviewed contract amendment or a separate change, based on CR-014. Keep `Fail` on its current check until that is approved. Correcting the stale status alone would not cover the second cause.

Durable is weak support for the rule. Both failure handlers in [DurableLifecycleCommandHandler](../../../../../src/OrcaCore.Engine.Durable/Aggregates/DurableLifecycleCommandHandler.cs) check only that the instance is not terminal. That admits Waiting, but also `CancellationRequested`, from which CR-030 does not permit `Failed`. Checks before those handlers were not examined. Task 2.5 must examine them.

### 2. The public status says Waiting while a step is running

Delayed retries and resource grants enter `RunUntilBoundaryAsync` without refreshing the status. It stays Waiting until the step returns. Probe P3 read `Waiting` from the public handle while the retried step body was running. The suites started 55 steps this way, 36 after a resource grant and 19 after a retry.

This contradicts [state-driven-runtime](../../../../specs/state-driven-runtime/spec.md), which requires `Running` while a fiber is runnable. Fixing it changes a visible status and its timestamps, so it belongs in a separate change. Durable was not checked.

A related effect is brief. `EnterWait` stores Waiting even when a sibling can run, and `MatchPendingEventAsync` publishes that snapshot before the interpreter corrects it. The suites did this 114 times.

### 3. Registering a wait is not always a transition

A step that returns a wait after a delayed retry registers it while the status is already Waiting. Probe P2 reproduced this, and no existing test did. `EnterWait` from Waiting has no rule, so evaluating it unconditionally would break this path. Registration must stay separate from the instance transition, as the capability specification already requires.

### 4. A rollback can replace a terminal status

Lines 407, 481 and 540 restore Waiting without checking for a terminal status. In the suites every rollback started from Running. The probe made publication of a timeout throw once during a delay continuation. The stored status then went from `TimedOut` back to `Waiting`. The lifetime stayed terminal. The public handle still returned `TimedOut`, because this fault came after the terminal snapshot was published. By reading, a later `ToSnapshot` call could publish `Waiting` again.

This needs an internal fault, and no ordinary path to it was found by reading. That is not proof that none exists. Lines 481 and 540 were not probed.

## Guidance for task 2.4

1. Withhold line 749 until disagreement 1 is resolved separately.
2. Use the decision's target at lines 391, 446, 512, 696 and 975, and later at 749. Evaluate it under the same gate or reader turn as the assignment.
3. Keep the `EnterWait` check limited to Running. Treat a registration from Waiting as no transition, but keep its updates to `UpdatedAt` and `CurrentStatusEnteredAt`.
4. Leave lines 112, 371, 415, 494 and 553 as projections.
5. Guard the three whole rollback blocks against a terminal status, not only the status line. They also restore the wait or timer and reset `UpdatedAt`, which the facade returns as the terminal time. Test each one. Line 540 may need a test that drives the instance directly, because the interpreter commits the event before it continues.
6. Do not replace the stored status with `CancellationRequested` when evaluating a wake. An event turn can run between the flag and its control turn, and `MatchWait` is accepted then. The table would refuse it.
7. Keep the silent returns. `Complete` returns when cancellation was requested or the status is already terminal, and `Fail` returns when cancellation was requested. These are existing responses, not illegal triggers.

## Test coverage

The Ephemeral test project excludes 23 source files from compilation, including `TerminalCommandTests`, `RetryPolicyTests`, `InterpreterTests` and `StructuredFiberExecutionTests`. They are not evidence. The tests named below are in the compiled list.

| Required case | Existing test | Gap |
|---|---|---|
| Runnable sibling | `SelectedParallel_RemainsRunningWhileSiblingWaitsAndAnotherFiberExecutes` | None for retry or resource resumption |
| Last blocker | `FailedBranchWaitsForItsParkedSiblingAndSkipsTheMergeAndContinuation` | |
| Wake and rollback | `FailedTimeout_RestoresWaitAndEarlierBufferedDelivery`, `CancellationAfterTimerProgress_DoesNotRestoreTheDischargedTimerBeforeTerminalCommit` | Rollback after a terminal status |
| Repeated controls | `CancellationRequest_IsObservableAndIdempotentWhileStepRemainsInFlight`, `ConcurrentTerminationRequests_AreClassifiedFromTheSerializedWinner` | |
| Late completion | `ExceptionAfterTimeout_PreservesTerminalAndProtectsRemainingAttempt`, `ControlFencesABlockedOutputSelector` | |
| Failure from Waiting | `TransferredGrantObserverFailure_ReturnsUnusedCapacityAndPublishesSelectedFailure` (two cases), `CapacityWaitDoesNotSpendTheRetryBudget` | They detect a refused failure, but none asserts the transition itself |
| Wait after a delayed retry | | Missing |

## How this was measured

An instrumented copy of `1ae2fb34` recorded every status write, rule check, snapshot and step start with the status that `ExecutionStatusDeriver` gave at that moment. All 757 Ephemeral and 44 Acceptance tests passed on it. No rule check was refused. Five more cases ran as probes.

- [instrumentation.patch.txt](instrumentation.patch.txt) has the source changes, without context lines.
- [probes.cs.txt](probes.cs.txt) has the recorder and the probes.
- [observed.txt](observed.txt) has the counts. They vary slightly between runs because some tests race.

`derived=none` means the recorder had no interpreter state to derive from, either because the instance was still being created or because a test drove it directly. Lines 371, 415, 481 and 540 were seen only in directly driven tests, and lines 494 and 553 were not seen at all. `derived=invalid` means `ExecutionStatusDeriver` reported a failure for the intermediate state. It appeared in three snapshots that `MatchPendingEventAsync` took, and the cause was not examined. Not seen does not mean unreachable.

## Checks to repeat

- PR 161 changes `EphemeralSubscriptionRouting.cs`. That file writes no status, but it is on the wake path. Check it again after PR 161 merges.
- Repeat the line numbers if any Ephemeral source changes before 2.4 starts.

## OpenSpec provenance

This inventory adds no requirement and changes no canonical specification. The checkpoint stays at 391 rows, 103,776 bytes and SHA-256 `ad4453b45f91ce659d348b3e9d0b96703d2ea25ce191cac39b6583ba3e970382`. Semantic approval is not available because five additions from other changes are pending: two in `durable-runtime` from `plan-resource-aware-scheduling`, and three in `workflow-contracts` from `add-managed-resource-integration`. Strict validation checks structure only.
