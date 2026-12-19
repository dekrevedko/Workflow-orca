# Superseded RC2 timer evidence

**Do not promote either build from `9d3909c4`.** The
[original hosted run](https://github.com/dekrevedko/Workflow-orca/actions/runs/49723190142)
passed all six [native cells](native.json). Its [archive](build.json) and
[checksums](SHA256SUMS) differ from the [local build](../README.md).
Both feeds reproduced a stranded one-second delay with a controlled clock.

A one-shot callback at 999 ms found no due work. The engine left the
workflow waiting with no timer armed, even after the clock advanced to
5,999 ms. The [failure record](timer-failure.json) identifies the probe and
raw logs for each feed. A separate real-clock smoke test timed out on the
local packages. The local six-hour attempt then stopped after 20 complete
windows and 960 measured workflows. In window 21, wave index 1, all six
timer tasks were cancelled by the watchdog. The six joins and the event
cancellation probe had finished. Those observations alone cannot identify
the exact callback timing in the real-clock run.

The [repair](https://github.com/dekrevedko/Workflow-orca/commit/4230913289738b97e0ac62497df549825fd5cb88)
rearms an early callback for the remaining time before coalescing due work.
See the [rebuilt archive](../hosted/build.json) for the replacement identity.
