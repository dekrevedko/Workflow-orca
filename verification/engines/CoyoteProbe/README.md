# Coyote engine probe

Run from the repository root with PowerShell 7.3+ and the .NET SDK selected by `global.json`.

~~~powershell
$scratch = 'C:\codex_scratch\Workflow-orca\engine-verification\arbitration'
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
./verification/engines/Invoke-CoyoteProbe.ps1 -ScratchRoot $scratch
~~~

Before rewriting, the runner executes 100 ordinary CLR iterations with lane eviction allowed and a ten-second bound per iteration. It counts observed lane turnovers and both ordering outcomes. It also runs a separate witness that starts shutdown after the prior lane has evicted while the continuation producer still owns work. The witness must settle both lane lifetimes. Reproduce with `dotnet run -c Release --project verification/engines/CoyoteProbe -- native-shutdown`.

The runner installs Coyote CLI 1.7.11 privately and rewrites the probe and ephemeral engine copies in a per-run scratch directory. The synthetic lost increment must be detected and replayed before any controlled engine checks. The lane probe checks that two same-instance callers execute serially and both finish.

The arbitration probe first registers one real wait and checks that it holds the routing reservation. Coyote schedules two independent submissions to the same production `InstanceExecutionLane`. One calls `WorkflowInstance.RaiseEventAsync` and the other calls `WorkflowInstance.FireWaitTimeoutAsync`, representing an already-dispatched timeout callback. Both callbacks use the same logical deadline and yield inside the respective continuation. Each explored path must invoke exactly one continuation and commit only that path. The reservation must survive the yield, then be released. After both submissions finish, the instance must have no active wait or buffered loser. An event win must signal timeout cancellation once.

The shutdown probe uses the real engine stop worker, host ledger, instance lifetime and continuation scheduler. The default strict mode requires 100 paths with both submissions queued behind a blocking turn. The control queue must give shutdown priority every time. The native probe verifies the complementary outcome with the continuation suspended inside its callback and on 100 post-commit runs. For the post-commit cut a second blocking turn holds the same lane until shutdown queues. Each native run waits for instance settlement and host drain under a ten-second guard. Both callbacks require a nonterminal instance. The scheduler must return a running snapshot when the continuation commits and a cancelled snapshot when the terminal fence causes it to skip. The producer holds its lifetime lease after the handoff and after terminal commit. A zero-duration observation must still report pending work at that point. Releasing the producer must allow a bounded series of zero-duration observations to see stable zero, with the instance settled, its lane removed, and callback admission closed.

The cancellation probe races the real cancellation command against a scheduled call to the instance's completion method. A winning cancellation must return `Requested` and publish `Cancelled`. Winning completion must publish `Completed` and make the request return `AlreadyTerminal`. Either order must leave exactly one terminal lifecycle event and a settled instance. The harness submits completion directly through the lane and supplies the accepted instance.

The capacity probe uses the real governance coordinator and a one-slot transient pool. It races logical lease disposal against completion of the task that retains the lease. A pending physical attempt must still hold the slot. After settlement a successor can acquire the slot, repeated predecessor disposal leaves the successor's grant intact, and successor disposal restores capacity. The harness supplies the physical task and does not run the compiled resource-grant executor or contend for admission through the availability channel.

## Historical run before control priority

On Windows with SDK 10.0.403 and seed 17 the synthetic race was detected and replayed. The lane check completed 25 fair paths. Each of the following checks completed 100 fair paths, with no reported bugs, internal errors or uncontrolled invocations.

| Check | Outcomes | Unique paths |
|---|---|---:|
| Wait arbitration | 65 event wins, 35 timeout wins | 99 |
| Shutdown handoff | 88 continuation commits before the fence, 12 fences first | 100 |
| Cancellation race | 71 cancellation wins, 29 completion wins | 100 |
| Capacity release | 63 logical disposals first, 37 physical completions first | 55 |

The runner emits the scratch path and native command output to stdout and stops on a nonzero exit. The scratch directory holds the positive control's `control.trace` and any failing per-mode `.trace` and readable `.log` that Coyote can emit.

The check bounds leave untested schedules. Strict control rejects invocations Coyote reports as uncontrolled. Its degree of control inside the channel implementation remains unverified. The wait probe covers a single occurrence with fixed logical times, stand-in continuations and a pre-dispatched timeout. The shutdown probe holds one lane resident during submission and uses zero-duration observations. The probes exclude timed observation, automatic timer dispatch, application host signals, and end-to-end workflow execution.

## Current ownership checks

The [start probe](../StartProperties/README.md) controls the actual binding race and the notification hub. It retains the unsupported full-runtime path as a diagnostic. For shutdown the strict queued case and complementary native cases remain separate. Three additional strict diagnostics repeat the post-commit cut. Run each from the rewritten `probe` directory using `dotnet OrcaCore.Engine.Ephemeral.Tests.dll` with the indicated mode.

| Mode | Observation under strict Coyote 1.7.11 on .NET 10 |
|---|---|
| `shutdown-polling` | The original 100 zero-time observations ended with four pending obligations, a cancelled instance and zero lanes. |
| `shutdown-committed` | After the instance settlement signal, 100 zero-time host observations ended with two pending obligations. |
| `shutdown-drain` | After the instance settlement signal, waiting for host drain produced a Coyote deadlock report. |

A separate strict experiment stopping inside a suspended callback encountered an uncontrolled `CancellationTokenSource.CancelAsync`. These diagnostics do not establish a common cause or an ordinary CLR deadlock. Native evidence cannot certify the affected strict paths.

## Direct shutdown diagnostic

The `shutdown-free` diagnostic uses the same shutdown probe and assertions. It releases the blocker after continuation submission and shutdown initiation, allowing the stop worker to enqueue cancellation as the prior lane drains or is evicted. It waits for the actual terminal commit before checking producer ownership, then observes shutdown without a time limit after releasing the producer.

From the rewritten `probe` subdirectory of the scratch run, invoke the diagnostic directly. Strict scheduling and trace reproduction remain enabled.

~~~powershell
dotnet OrcaCore.Engine.Ephemeral.Tests.dll shutdown-free
~~~

Coyote 1.7.11 has rejected the task returned by `CancellationTokenSource.CancelAsync` in `EphemeralInstanceLifetime.DispatchCancellation` during the real stop worker. The diagnostic exits nonzero and preserves the Coyote trace and readable report when supplied. Other runs have reported a deadlock rather than an unsupported invocation. In a separate ordered experiment, the prior lane was known to have evicted before shutdown. Bounded observation saw a cancelled and settled instance with no active lane and one host obligation still pending. These observations do not establish a common cause or a CLR deadlock. The ordinary CLR runs completed with observed lane turnovers and both ordering outcomes. Concurrent lane eviction remains unqualified under strict Coyote control.
