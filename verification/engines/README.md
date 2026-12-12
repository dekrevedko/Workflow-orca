# Engine verification pilots

These local experiments complement the existing [protocol checks](../tla/README.md) and [provider certification](../../tests/OrcaCore.ProviderCertification/EventStoreCertificationTests.ContinuationLease.cs). They are outside the solution, release workflows and DAG verification. Use PowerShell 7.3+ from the repository root with the .NET 10 SDK selected by global.json.

| Question | First evidence | Compiled check | Limits |
|---|---|---|---|
| Who can register, consume and reuse a key? | [Wait ownership](../tla/wait-ownership/README.md), EV-011, EV-023/051 | [WaitProperties](WaitProperties/README.md) checks two instances, one key and three event IDs | Sequential, successful continuations only |
| Can an expired owner change its replacement? | [ContinuationLease](../tla/durable-continuation-lease/README.md), D03.mark.attempt | LeaseProperties checks claim identity, attempt, result and stored state | In-memory outbox, one retained record. Excludes the pump, workflow append after dispatch and database transactions |
| Can two bodies execute together on one instance? | [Existing lane examples](../../tests/OrcaCore.Engine.Ephemeral.Tests/Execution/ExecutionLaneTests.cs) | CoyoteProbe schedules two callers across a yield and checks both completions | One lane, no shutdown, cancellation or time control |
| Does a failed continuation retain its event and reservation? | WOP-006 and Witness-rollback | [WaitProperties --rollback](WaitProperties/README.md) exercises repeated failures and retry without resubmission | Buffered delivery, pre-commit faults only |
| Which continuation commits at a deadline? | WOP-004, Witness-event-first and Witness-timer-first | [Coyote arbitration](CoyoteProbe/README.md) requires both winners across the search and exactly one per path | Already-dispatched timeout, fixed logical time |
| Can a repeated workflow append change committed history? | [Event store certification](../../tests/OrcaCore.ProviderCertification/EventStoreCertificationTests.cs) | [AppendProperties](AppendProperties/README.md) compares version, conflicts and ordered tails across three stores | Sequential nonempty batches without side effects |

## Run the bounded checks

Use a fresh scratch directory for each TLC run. The existing runners verify their pinned TLC and Java downloads.

~~~powershell
$base = Join-Path 'C:\codex_scratch\Workflow-orca\engine-verification' ([guid]::NewGuid().ToString('N'))
./scripts/verification/Invoke-WaitOwnershipModelCheck.ps1 -Profile HandoverSafety,Mutant-MissingActiveGuard -OutputDirectory "$base/wait"
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory "$PWD/verification/tla/durable-continuation-lease" -ModuleName ContinuationLease -Profile Current,Settlement,MissingAttemptCheck -OutputDirectory "$base/lease"
./scripts/verification/Invoke-WaitOwnershipModelCheck.ps1 -Profile Witness-event-first,Witness-timer-first,Witness-rollback,Mutant-ConsumeOnFailure,Mutant-DualWinner -OutputDirectory "$base/arbitration"
dotnet run -c Release --project verification/engines/WaitProperties
dotnet run -c Release --project verification/engines/WaitProperties -- --rollback
dotnet run -c Release --project verification/engines/AppendProperties
dotnet run -c Release --project verification/engines/LeaseProperties
./verification/engines/Invoke-CoyoteProbe.ps1 -ScratchRoot $base
~~~

For full wait qualification use the [two observer configurations](../tla/wait-ownership/full-bound-results.md#reproduce). The joint SafetySmall search is expensive and inconclusive at 300 seconds.

## Interpret and reproduce failures

By default the FsCheck pilots run 500 histories with seed 12345 and odd gamma 67891. Substitute the project name to use the same switches for either pilot. The last two commands intentionally exit 1. Confirm the mismatch and reduced trace, since a build failure would also return a nonzero status.

~~~powershell
dotnet run -c Release --project verification/engines/LeaseProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/LeaseProperties -- --negative-control
dotnet run -c Release --project verification/engines/LeaseProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
~~~

Lease histories start with a claim, an early reclaim attempt, a reclaim at expiry and a stale disposition. The generated suffix mixes time advancement, further claims, release, retry and dispatch. Old commands address the previous attempt. A command without the required attempt is skipped. Expiry allows takeover. Only a successful replacement makes an earlier attempt stale. The control deliberately submits the current attempt for an old request. The oracle still expects rejection.

The ephemeral projects reuse an existing test friend name. Keep their output directories distinct. The Coyote script installs CLI 1.7.11 privately, rewrites copies of the probe and engine, and saves control.trace in the reported directory. If Coyote supplies a failing lane trace the probe saves lane.trace there. A seeded lost update must reproduce before the lane test runs. The .NET 10 two-argument Task.WhenAll call produced an uncontrolled task in the pilot. Both tasks now start before either is awaited separately. Strict control stays enabled. Successful execution does not establish that Coyote controls all internal channel operations.

## Initial results and next decisions

On Windows with SDK 10.0.403 against master 3e86f3ea, the original wait and lease properties passed both seeds above. Both injected input faults reduced to four commands and reproduced with the last-step seed and size. The lease control reduced to Claim → Expire → Claim → ReleaseOld. TLC exhausted HandoverSafety (5,025 distinct states), Current and Settlement (21 each). The mutations violated UniqueActiveWait and LiveClaimPreserved as expected. Coyote replayed the synthetic fault and completed 25 fair lane paths without a reported violation.

## Rollback, deadline and storage results

Against the same engine revision, rollback and ordinary append each passed 500 in-memory cases per seed. Their controls reproduced an early commit and a stale write submitted with the current version. Two optional database runs passed 12 shared histories each across in-memory, PostgreSQL and SQL Server. See the [database commands](AppendProperties/README.md).

TLC reached all three requested witnesses by violating their deliberately negated predicates. ConsumeOnFailure violated RollbackConsistency and DualWinner violated SingleResolution. Two strict Coyote runs each observed 65 event wins and 35 timeout wins in 100 fair paths. These counts describe explored schedules and carry no probability estimate.

Further coverage should focus on shutdown during continuation handoff and competing durable writers. Keep DAG semantics with the Lean and TLA+ workstream. Require replayable failures, a measured time budget and separate release review before adding any CI gate.
