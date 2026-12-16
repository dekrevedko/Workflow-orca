# DAG production verification

## Phase 11 · Independent review

SOL and Terra reviewed commit `eb80892e` independently. They examined the Lean and
TLA+ assumptions, production cancellation order, comparison coverage and recovery
boundary. The following decisions reflect the findings after checking the code.

| Finding | Disposition |
| --- | --- |
| SOL reproduced a fresh token after releasing and reusing a request number in the integrated model. | Require increasing logical grant numbers and prove `old_request_is_inadmissible`. The production bridge issues one new number per commit. Live retries still use the lease adapter and provider tests. |
| Both reviewers observed that recovery retains the journal of joined facts. | The proof assumes that journal survives. Test persistence and conflicting observations separately. Compare the restored successful join with the actual output and a conflicting output. Verify storage across database restart in phase 14. |
| SOL found that generated histories serialize admissions and joins and collapse a rejection into a single code. | Check every observed prefix on a parallel run. On an acceptance disagreement the generated comparison locates the first rejecting record. Two rejected generated histories can still have different rejection reasons. |
| Terra showed that shrinking could change which of two identical actions failed. | Match the original step ID and result field. A control exercises two identical releases. |
| SOL noted that the evidence validator checked a minimum number of rows. | Require 29 DAG rows followed by the exact durable inventory in Test-Traceability.ps1. It checks file stems, method names, requirement headings and audited theorem names. Signature changes and semantic equivalence require review. |

The shared provider resolves the operation receipt before checking a new turn.
Review found no reason to change the existing V1 historical reader. A mixed
deployment still needs to account for older writers. TLC has one abstract
unacknowledged receipt and assumes weak fairness for progress. It cannot establish
the database's transaction semantics, timeouts or the exact reply to an old owner.

## Phase 12 · Committed histories

After the [local build](README.md#run-locally), run these commands from
`verification/lean`. Use a new output directory to retain earlier observations.

```powershell
$traces = Join-Path $env:TEMP 'dag-traces'
dotnet run --no-build --project Compare -c Release -- .lake/build/bin/dagcheck.exe --host $traces
dotnet run --no-build --project Compare -c Release -- .lake/build/bin/dagcheck.exe --replay-trace "$traces/parallel.json"
```

[HostTrace.cs](Compare/HostTrace.cs) starts the shipped host with the in-memory
provider. One root waits until a second root has actually joined, forcing two
occupied slots and reverse completion order. The other runs exercise mapper
failure with dependency blocking and cancellation with a child in flight.
Cancellation may race with successful child completion. The expected parent
result is Cancelled in either case.

The runner reads committed records from the event store. It checks run identity,
authored integer values, exact changed ordinals, terminal operation grouping and
the stored checkpoint bytes against C# replay. For successful children it checks
the coordinator's duplicate and conflicting output decisions on the decoded node.
The JSON retains relative ticks, stream versions, graph rows, normalized operation
IDs, kinds, outcomes and projected node states. It omits payloads and raw IDs.
Offline replay checks this projection. It does not start the host.

Each prefix goes to both Lean functions. [Recovery](Orca/Recovery.lean) computes
the per-record state, including the record just before terminal closure.
[Production](Orca/Production.lean) issues a logical turn, writes through
[Execution](Orca/Execution.lean), releases and recovers after each business command.
This predicts the version and state including any terminal companion. Physical
lease timing and issuer identity cannot be reconstructed from this stream.
A projected mismatch reports the first record and saves a failing prefix.
Controls alter the join result, version, delta and capacity independently.

## Phase 13 · Stateful provider testing

See the [FsCheck runner](Stateful/README.md) for command generation, seeds,
the independent lease model and the four-command negative control. Both FsCheck
and the mutation test adapter are scoped to the verification directory.

## Phases 14 and 15 · Restart and linearizability

Run from the repository root with Docker available for the relational tests.

```powershell
foreach ($project in 'OrcaCore.ProviderCertification','OrcaCore.Providers.PostgreSql.Tests','OrcaCore.Providers.SqlServer.Tests') {
    dotnet test "tests/$project/$project.csproj" -c Release --filter 'FullyQualifiedName~DagConcurrentCancellation_LinearizesRealCalls|FullyQualifiedName~CommittedDagDataSurvivesDatabaseKill'
    if ($LASTEXITCODE) { throw "Failed $project" }
}
```

The [crash scenario](../../tests/OrcaCore.ProviderCertification/DagRunCertification.DatabaseCrash.cs)
commits creation, admission and a successful join. Each test kills only its own
database container and starts that same container again with its data intact.
The PostgreSQL fixture sets and verifies `fsync` and `synchronous_commit` because
the default test configuration disabled both. After reconnecting, the tests compare
the journal and checkpoint with the independently authored expected prefix,
including child output bytes. A later admission advances the head. The original
receipt must return the earlier version. Conflicting intent and a stale fence must
fail. This covers a crash after acknowledgement, excluding torn storage, power
loss, and arbitrary mid-transaction interruption.

The [linearizability checker](../../tests/OrcaCore.ProviderCertification/DagRunCertification.Linearizability.cs)
records invocation and completion counters around actual provider operations.
A gated clock holds the first call while contenders enter. The search considers
serial orders compatible with the observed replies and all non-overlap constraints.
It tests two schedules per provider on a two-node run with a frozen clock.
Competing fresh writes, reads, turnover, fault, exact and conflicting retries and
stale writes share one history. Controls inject two winners, a receipt returning
the latest head and a stale final read. The ordinary [provider CI job](../../.github/workflows/ci.yml)
runs both relational projects. The Lean workflow runs the in-memory cases too.

## Phase 16 · Targeted mutation gate

Run from this directory with PowerShell 7.

```powershell
./Invoke-Mutations.ps1 -OutputDirectory (Join-Path $env:TEMP "dag-mutations-$([guid]::NewGuid())")
```

[Invoke-Mutations.ps1](Invoke-Mutations.ps1) installs Stryker.NET 5.2.0 locally
and derives the text span from the production graph validator. It covers
dependency uniqueness, bounds, self-edges, indegree processing and cycle rejection.
[The fixture](MutationTests/GraphMutationTests.cs) uses xUnit 2 in this isolated
project because the VSTest mutation collector failed to observe coverage with the
out-of-process xUnit 3 fixture here. Other tests keep their existing framework.

The gate requires at least 20 non-ignored mutants in the span and a recorded test
kill for each. Surviving, uncovered, timed-out or noncompiling targets fail the
gate. The JSON report also lists unrelated excluded mutants and compiler errors
outside the span. The local run killed 27 of 27 targeted mutants. This score
applies only to the graph span. The [earlier semantic review](REVIEW.md) and
the runtime negative controls exercise separate code paths.
