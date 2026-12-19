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
durable engine and Core. The `--schedule` mode races two actual store appends
after both competitors observe the same unbound key. Every path must produce
one start, one matching durable binding, an unchanged losing stream and the
specific binding conflict. Omitting the binding must admit two starts in a
separate negative control. Each of the 100 fair paths also races a retained
timer callback with the production notification hub and a model subscriber.
The run requires both binding winners, 100 completed hub races and zero
uncontrolled invocations.

The native FsCheck histories still exercise the complete start path. Current
ownership can serialize wait selection before a second selector runs. The
historical overlapping-selector probe is available as `--schedule-runtime`.
Coyote 1.7.11 rejects `ExecutionContext.Capture` in the durable instance
lane and cannot intercept the full facade's `Task.WaitAsync(CancellationToken)`
on .NET 10. The focused controlled schedule covers binding and notification
only. No partially controlled execution counts as a pass.

[StartWait](../../tla/StartWait/StartWait.tla) abstracts registration to
one routing slot, two callers for one instance and a third for another.
Calls can cancel after a load. It checks at most one publication and no
rejection of the winning owner's replay. NoFence and RejectReplay must
violate the respective properties. Use Invoke-TlaModelCheck.ps1 with
-ModelDirectory verification/tla/StartWait and -ModuleName StartWait.
