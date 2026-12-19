# DAG child start during parent cancellation

A owns the only node admission slot. Its workflow stream is still empty, and independent sibling B is ready. The parent commits cancellation. That transaction marks B cancelled and publishes a cancellation notice for A. To deliver the notice, a worker must first create or reattach A. Creating A commits both its workflow start and a runnable continuation. The worker dies before its next command can record cancellation in A's stream.

The parent barrier closes admission to new nodes. CP-028 requires the runtime to request cancellation of admitted children and wait for their terminal outcomes. The child start and child cancellation are separate commits. An already-admitted child can enter its first step in between. [CP-023 through CP-025 and CP-028](../../../docs/specs/08-requirements-composition.md#cp-023-one-durable-child-instance-per-node-occurrence) / [Parent cancellation](../../../src/OrcaCore.Durable.Hosting/Dag/DurableDagRunCancellation.cs) / [Child start and cancellation commands](../../../src/OrcaCore.Engine.Durable/Dag/DurableDagChildEngine.cs)

## Recovery orders

| First action after restart | First-step body | A's terminal fact and joined node | Parent after the join |
|---|---|---|---|
| Drive A through successful completion, then deliver child cancellation | Entered | Completed joins as Succeeded | Cancelled |
| Deliver child cancellation, then drive the stale continuation | Never entered | Cancelled by the owning DAG joins as Cancelled | Cancelled |

In either order, the parent must remain `CancellationRequested` until the authoritative join, even if A is already terminal. B must have no admission and no child stream. A late copy of A's original start notice must reattach to the same child. [Authoritative join](../../../src/OrcaCore.Durable.Hosting/Dag/DurableDagChildCoordinator.cs)

An earlier local run passed all four process-restart cases on PostgreSQL 17 and SQL Server 2022. The controller killed the seed process inside the successful child-start append, with the cancellation notice still claimed and a continuation persisted. A replacement reclaimed the same notice on attempt 2. Continuation-first recorded one entry in the marker file and returned output 8 from input 7. Cancellation-first recorded zero entries even after the original continuation was dispatched. In every case the committed parent history contained one A admission, the cancellation barrier, one authoritative A join, and the terminal record. B's deterministic workflow stream stayed empty. Redelivery of the three child notices preserved both journals and the marker count. [SQL restart scenario](../../../tests/OrcaCore.Hosting.Tests/DagChildRecoveryTests.ChildStartCancellation.cs) / [Process controller](../../../tests/OrcaCore.Hosting.Tests/DagChildRecoveryTests.ProcessRestart.cs)

## Cancellation during an admitted attempt

The overlap tests keep the continuation driver alive while a separate process delivers the owning DAG cancellation. The cancellation worker reads A's committed attempt-admission event and checkpoint from SQL. It verifies that the first attempt is in flight and that the driver holds a continuation claim for A. A segment yield can replace the initial continuation, so the test tracks the original wake and its successors. The test pauses the driver at one of two points.

- **After attempt admission.** Pause in the named step's service factory, before the driver receives the step object. The authored body has yet to enter.
- **After body entry.** Pause inside the authored body immediately after it records entry. The body has yet to change the proposed state or return a result.

The cancellation worker reads the committed cancellation request before releasing the driver. PostgreSQL and SQL Server now make the same distinction. A pause in the service factory precedes physical dispatch, so the cancellation command records both the request and terminal cancellation. Once the body has entered, the child stays `CancellationRequested` while the driver is paused. The driver records one physical `Completed` return, discards the proposed result and settles cancellation. Both providers must leave the parent waiting for the authoritative join. [Overlap schedules](../../../tests/OrcaCore.Hosting.Tests/DagChildRecoveryTests.ChildStartOverlap.cs)

| Pause point | Body entries when cancellation was requested | Body entries after release | Durable result |
|---|---:|---:|---|
| In the service factory before the final version check | 0 | 0 | A cancelled |
| Inside the body | 1 | 1 | A cancelled |

The final stream-version check rejects the stale dispatch after service resolution. A body already running can still return `Completed` and propose state 8. Both paths must preserve state 7, no output and zero durable step completions. The tests check the exact journal prefix, the single terminal event, identical checkpoint payload bytes and a single parent join. Replaying the original notices must preserve both journals. [Step invocation](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Helpers.cs) / [Version check](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs)

## Model bounds and checks

The model holds the original start notice until recovery, so the *cancellation handler* creates A. It forces one crash at that commit boundary. It abstracts lease expiry and reclaim as an enabled recovery action and collapses provider retries, internal driver yields and delivery acknowledgements where they do not change the race. The model separates durable attempt admission, physical entry into the first-step body, and successful completion. A child cancellation that wins the durable race closes new attempt admission. A worker holding an earlier admission may still enter the body, but its stale success cannot replace the cancelled outcome. The drive notice represents continuation work for A and can stand for several wake records. [Attempt admission](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs) · [Body invocation](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Helpers.cs)

| TLC profiles | Evidence |
|---|---|
| `Source` | Full bounded safety search and eventual settlement under weakly fair progress. Checks one A start, B's exclusion, A's admission until join, an authoritative join before parent termination, and no new attempt admission after child cancellation, and preservation of the winning cancellation against stale success. |
| `BodyAfterBarrier`, `ContinuationFirst`, `CancellationFirst` | Reachability traces for entry after the parent barrier and both fully acknowledged recovery orders. |
| `CancellationInBody` | The witness reaches settlement with A cancelled after the body entered. The SQL case also observes the late `Completed` return. |
| `LateBodyEntry` | The model permits entry after cancellation for an admitted attempt. It abstracts the final dispatch check and provider tracking of physical activity. This witness does not predict late entry at the service factory gate. |
| `EarlyParent`, `StaleAdmission`, `DuplicateChild`, `DriveCancelled`, `StaleSuccess` | Injected faults must violate the named invariant for premature parent terminality, admission of B after closure, a second child start, a new attempt after child cancellation, or a stale success overwriting cancellation. |

The source search exhausted 174 distinct states. Five reachability probes and five injected faults produced their designated counterexamples. All advancing actions are bounded. Progress assumes a replacement with the definition installed can eventually reclaim notices, an eligible action can run, and the test body can settle. The model has no repeated crashes, external side-effect ledger, or unbounded business step. [TLA+ module](DagChildStartCancellation.tla) / [TLC profiles](profiles.json)

## Reproduction

From the repository root, run the model with the pinned private JRE. The explicit SQL restart suites require Docker.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/dag-child-start-cancellation -ModuleName DagChildStartCancellation -CheckLivenessAtEnd
dotnet run -c Release --project tests/OrcaCore.Hosting.Tests -- -explicit only -method OrcaCore.Hosting.Tests.DagChildRecoveryTests.PostgreSqlChildStartCancellationProcessRestart -showLiveOutput -xml postgres.xml
dotnet run -c Release --project tests/OrcaCore.Hosting.Tests -- -explicit only -method OrcaCore.Hosting.Tests.DagChildRecoveryTests.SqlServerChildStartCancellationProcessRestart -showLiveOutput -xml sqlserver.xml
dotnet run -c Release --project tests/OrcaCore.Hosting.Tests -- -explicit only -method OrcaCore.Hosting.Tests.DagChildRecoveryTests.PostgreSqlChildStartCancellationOverlap -showLiveOutput -xml postgres-overlap.xml
dotnet run -c Release --project tests/OrcaCore.Hosting.Tests -- -explicit only -method OrcaCore.Hosting.Tests.DagChildRecoveryTests.SqlServerChildStartCancellationOverlap -showLiveOutput -xml sqlserver-overlap.xml
```
