# Coyote engine probe

Run from the repository root with PowerShell 7.3+ and the .NET SDK selected by `global.json`.

~~~powershell
$scratch = 'C:\codex_scratch\Workflow-orca\engine-verification\arbitration'
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
./verification/engines/Invoke-CoyoteProbe.ps1 -ScratchRoot $scratch
~~~

The runner installs Coyote CLI 1.7.11 privately and rewrites the probe and ephemeral engine copies in a per-run scratch directory. The synthetic lost increment must be detected and replayed before the two engine checks. The lane probe checks that two same-instance callers execute serially and both finish.

The arbitration probe first registers one real wait and checks that it holds the routing reservation. Coyote schedules two independent submissions to the same production `InstanceExecutionLane`. One calls `WorkflowInstance.RaiseEventAsync` and the other calls `WorkflowInstance.FireWaitTimeoutAsync`, representing an already-dispatched timeout callback. Both callbacks use the same logical deadline and yield inside the respective continuation. Each explored path must invoke exactly one continuation and commit only that path. The reservation must survive the yield, then be released. After both submissions finish, the instance must have no active wait or buffered loser. An event win must signal timeout cancellation once.

Seed 17 must complete 100 fair arbitration paths with both winners represented and zero reported bugs, internal errors or uncontrolled invocations. On Windows with SDK 10.0.403, the probe explored 100 fair paths (99 unique), with 65 event wins and 35 timeout wins. The synthetic race matched on replay and the existing lane check completed 25 fair paths. The scratch directory holds `control.trace` and any failing `lane.trace` or `arbitration.trace` that Coyote can emit.

This check covers one instance, one wait occurrence, one event and one pre-dispatched timeout. The harness supplies the timestamps and stand-in continuations, including the timeout commit marker. Timer registration and dispatch, clock advancement, the structured workflow executor, fault recovery and host lifecycle are outside the run. Strict control rejects invocations Coyote reports as uncontrolled. The bounded search leaves untested schedules, and successful execution leaves the degree of control inside the channel implementation unverified.
