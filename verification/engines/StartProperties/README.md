# Durable start and observation checks

Use Invoke-EngineChecks.ps1 with Properties -Extended and Schedules as
described in the [engine guide](../README.md). Generated histories run
two competing starts and compatible replays with optional foreign registration
and interruption. Cancellation before start must be observed. During wait
selection cancellation may race a commit. Subsequent replay must recover a
single owner, one start fact and one registration. The control counts an
extra registration and must shrink. A manual clock drives the production
output waiter through repeated stale callbacks before genuine ingress.

Strict Coyote rewrites private copies of the probe, in-memory provider,
durable engine and Core. The selector introduces a scheduling point before
the projection query. Every run must explore 100 fair paths with zero
uncontrolled invocations and observe overlapping selection. A second
schedule in each iteration races a retained timer callback with a real hub
notification and a model subscriber. Coyote 1.7.11 could not intercept
Task.WaitAsync(CancellationToken) in the full facade on .NET 10.
The full facade is tested by FsCheck and the deterministic fixture outside
Coyote. No partially controlled execution counts as a pass.

[StartWait](../../tla/StartWait/StartWait.tla) abstracts registration to
one routing slot, two callers for one instance and a third for another.
Calls can cancel after a load. It checks at most one publication and no
rejection of the winning owner's replay. NoFence and RejectReplay must
violate the respective properties. Use Invoke-TlaModelCheck.ps1 with
-ModelDirectory verification/tla/StartWait and -ModuleName StartWait.
