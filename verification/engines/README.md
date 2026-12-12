# Engine verification pilots

These local experiments complement the existing [protocol checks](../tla/README.md) and [provider certification](../../tests/OrcaCore.ProviderCertification/EventStoreCertificationTests.ContinuationLease.cs). They are outside the solution, release workflows and DAG verification. Use PowerShell 7.3+ from the repository root with the .NET 10 SDK selected by global.json.

| Question | First evidence | Compiled check | Limits |
|---|---|---|---|
| Who can register, consume and reuse a key? | [Wait ownership](../tla/wait-ownership/README.md), EV-011, EV-023/051 | [WaitProperties](WaitProperties/README.md) checks two instances, one key and three event IDs | Sequential, successful continuations only |
| Can an expired owner change its replacement? | [ContinuationLease](../tla/durable-continuation-lease/README.md), D03.mark.attempt | LeaseProperties checks claim identity, attempt, result and stored state | In-memory outbox, one retained record. Excludes the pump, workflow append after dispatch and database transactions |
| Can two bodies execute together on one instance? | [Existing lane examples](../../tests/OrcaCore.Engine.Ephemeral.Tests/Execution/ExecutionLaneTests.cs) | CoyoteProbe schedules two callers across a yield and checks both completions | One lane, no shutdown, cancellation or time control |

## Run the bounded checks

Use a fresh scratch directory for each TLC run. The existing runners verify their pinned TLC and Java downloads.

~~~powershell
$base = Join-Path 'C:\codex_scratch\Workflow-orca\engine-verification' ([guid]::NewGuid().ToString('N'))
./scripts/verification/Invoke-WaitOwnershipModelCheck.ps1 -Profile HandoverSafety,Mutant-MissingActiveGuard -OutputDirectory "$base/wait"
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory "$PWD/verification/tla/durable-continuation-lease" -ModuleName ContinuationLease -Profile Current,Settlement,MissingAttemptCheck -OutputDirectory "$base/lease"
dotnet run -c Release --project verification/engines/WaitProperties
dotnet run -c Release --project verification/engines/LeaseProperties
./verification/engines/Invoke-CoyoteProbe.ps1 -ScratchRoot $base
~~~

For full wait qualification use the [two observer configurations](../tla/wait-ownership/full-bound-results.md#reproduce). The joint SafetySmall search is expensive and inconclusive at 300 seconds.

## Interpret and reproduce failures

Both FsCheck pilots run 500 histories with seed 12345 and odd gamma 67891. Substitute the project name to use the same switches for either pilot. The last two commands intentionally exit 1. Confirm the mismatch and reduced trace, since a build failure would also return a nonzero status.

~~~powershell
dotnet run -c Release --project verification/engines/LeaseProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/LeaseProperties -- --negative-control
dotnet run -c Release --project verification/engines/LeaseProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
~~~

Lease histories start with a claim, an early reclaim attempt, a reclaim at expiry and a stale disposition. The generated suffix mixes time advancement, further claims, release, retry and dispatch. Old commands address the previous attempt. A command without the required attempt is skipped. Expiry allows takeover. Only a successful replacement makes an earlier attempt stale. The control deliberately submits the current attempt for an old request. The oracle still expects rejection.

The ephemeral projects reuse an existing test friend name. Keep their output directories distinct. The Coyote script installs CLI 1.7.11 privately, rewrites copies of the probe and engine, and saves control.trace in the reported directory. If Coyote supplies a failing lane trace the probe saves lane.trace there. A seeded lost update must reproduce before the lane test runs. The .NET 10 two-argument Task.WhenAll call produced an uncontrolled task in the pilot. Both tasks now start before either is awaited separately. Strict control stays enabled. Successful execution does not establish that Coyote controls all internal channel operations.

## Initial results and next decisions

On Windows with SDK 10.0.403 against master 3e86f3ea, each property passed both seeds above. Both injected input faults reduced to four commands and reproduced with the last-step seed and size. The lease control reduced to Claim → Expire → Claim → ReleaseOld. TLC exhausted HandoverSafety (5,025 distinct states), Current and Settlement (21 each). The mutations violated UniqueActiveWait and LiveClaimPreserved as expected. Coyote replayed the synthetic fault and completed 25 fair lane paths without a reported violation.

1. Extend wait generation to failed continuation rollback. Check an event versus timeout schedule under strict control before expanding to shutdown.
2. Extend the durable histories to append/replay and compare against provider certification fixtures. Coordinate database runs with the provider fault workstream.
3. Keep DAG semantics with the existing Lean and TLA+ owners. Add a model only for an uncovered protocol question. Require replayable failures, a measured time budget and separate release review before adding any CI gate.
