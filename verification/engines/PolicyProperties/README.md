# Structured deadline policy

Build Lean and run verification/lean/Invoke-DurableChecks.ps1 from PowerShell.
It runs two FsCheck seeds and expects a reduced failure when a late result
is classified as timely. Each normal invocation first checks all 72
combinations of root, two parallel branches or two ForEach items, offsets
of −1, 0 and +1 tick from the deadline, business success or failure, one
or two allowed attempts and operator cancellation present or absent.

FsCheck resamples that space. ForEach admits one concurrent item.
Only lane one is challenged. The clock suppresses timer notifications.
The first physical call advances logical time, optionally pauses for a
cancellation command, then returns. A retry must see clean state and the
original operation identity. The second lane succeeds. The harness checks
terminal status, attempt ordinals and merged state against
[Policy.lean](../../lean/Orca/Policy.lean), then drives again to check
terminal stability. The cancellation rule applies when cancellation is
observed before a timeout winner is selected. An elected timeout is final.

The Schedules suite in Invoke-EngineChecks.ps1 rewrites the production
DurablePolicyWinnerSelector. It separately races timer notification against
business return and against preserved cancellation at expiry. Each election
must select both outcomes over 100 fair paths with no uncontrolled calls.
This isolates the selector from storage and uses a supplied cancellation
classification function. The full workflow tests use the ordinary CLR.

[PolicyJoin](../../tla/PolicyJoin/PolicyJoin.tla) models a challenged
child, its late return, one retry, sibling completion, cancellation and
parent publication. Fair progress assumes eventual enabled service and
finite retry opportunities. Use Invoke-TlaModelCheck.ps1 with -ModelDirectory
verification/tla/PolicyJoin and -ModuleName PolicyJoin.
