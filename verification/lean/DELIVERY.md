# Durable execution checks for phases 25–29

Use [the evidence table](TRACEABILITY.md) for requirement, theorem, production and
test symbols. These checks add no runtime dependencies.

| Phase | Evidence | Scope |
| --- | --- | --- |
| 25 · G47–48 | [Delivery](Orca/Delivery.lean), [AtomicDelivery](../tla/AtomicDelivery), [retained-store recovery](../engines/CommitRecovery/README.md) | One received input, one applied batch, one committed outgoing record. The controller simulates a lost reply after success. |
| 26 · G49–50 | [Takeover](Orca/Takeover.lean), [Takeover profiles](../tla/Takeover), [owner loss](../engines/CommitRecovery/Takeover.cs) | Kill the first claimant on each database, race two replacements, retry and fence two older generations. |
| 27 · G51–52 | [Policy](Orca/Policy.lean), [PolicyJoin](../tla/PolicyJoin), [driver cases](../engines/PolicyProperties/PolicyChecks.cs) | Root, parallel pair and sequential ForEach pair. Strict Coyote schedules target the winner selector. Cancellation precedence depends on which observation reaches it first. |
| 28 · G53 | [Projection](Orca/Projection.lean), [generated histories](../engines/AppendProperties/README.md) | Lean compares two abstract representations. Serial provider calls check specific visible prefixes, queued effects, timer boundaries and dispositions. |

The phase 25 and 28 probes require a concurrency conflict when the stream
version is current but the inbox state is stale. Phase 25 also checks that a
fingerprinted conditional write cannot insert a missing identity.
Fanout targets outside the committed snapshot remain invalid. These checks
exclude exactly-once external effects, arbitrary host crashes, clock skew,
network partitions and general database serializability.

## Reproduce locally

Run from the repository root in PowerShell 7.3 or later with the pinned Lean
toolchain, .NET SDK, Java and Docker. Supply a writable scratch directory.
Database tests start disposable containers. The policy grid runs once per seed.

~~~powershell
$scratch = 'C:\codex_scratch\workflow-orca\delivery'
./verification/lean/Test-Traceability.ps1
Push-Location verification/lean
try { lake build; if ($LASTEXITCODE) { throw 'Lean build failed' } } finally { Pop-Location }
./verification/lean/Invoke-RecoveryMutations.ps1 -ScratchRoot "$scratch/mutants"
./verification/lean/Invoke-DurableChecks.ps1
$lean = 'verification/lean/.lake/build/bin/dagcheck'
if ($IsWindows) { $lean += '.exe' }
foreach ($store in 'memory','postgres','sqlserver') {
    dotnet run -c Release --project verification/engines/CommitRecovery -- $lean $store
    if ($LASTEXITCODE) { throw "Recovery failed for $store" }
}
foreach ($model in 'AtomicDelivery','Takeover','PolicyJoin') {
    ./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory "verification/tla/$model" -ModuleName $model -OutputDirectory "$scratch/$model-$([guid]::NewGuid())"
}
foreach ($suite in 'Properties','Schedules','Providers') {
    ./verification/engines/Invoke-EngineChecks.ps1 -ScratchRoot $scratch -Suite $suite -Extended
}
~~~

## Phase 29 controls and budgets

[The mutation runner](Invoke-RecoveryMutations.ps1) builds two unchanged baselines
and six independent source substitutions in fresh artifact directories. It checks
for a unique site, a successful build and the expected semantic failure.

| Changed rule | Required detection |
| --- | --- |
| Accept stale versions | Rejected batch unexpectedly succeeds |
| Omit outbox writes | Applied prefix lacks its pending record |
| Allow release by an older attempt | Stale release succeeds |
| Exclude the lease boundary | Attempt two missing |
| Exclude the timer boundary | Due timer missing |
| Allow success at the deadline | Zero-tick outcome disagrees with Lean |

A surviving change, compile failure, timeout, source drift or unexpected failure
fails the gate. Each probe has 60 seconds after build. Inspect results.json and
each build.log and check.log. The sample has no automatic mutant discovery,
ignored sites or coverage classification. The graph Stryker campaign is separate.

[Lean CI](../../.github/workflows/lean-dag.yml) allows 20 minutes for verification
including a six-minute mutation step, ten minutes for TLC and 25 minutes per
database recovery job. TLC retains profile results, manifests and logs. Its
normal profiles require complete exploration. Negative profiles require their
specified witness or violation. Progress depends on modeled fairness.

[Engine CI](../../.github/workflows/engine-verification.yml) allows 15 minutes
for properties and schedules and 20 minutes for database histories. Pull requests
sample 12 shared histories. Scheduled and opted-in manual provider jobs run
both seeds plus ordinary and competing histories. Each database process has a
four-minute cancellation budget. The workflow limits are ceilings. Local timings
do not predict hosted performance.
