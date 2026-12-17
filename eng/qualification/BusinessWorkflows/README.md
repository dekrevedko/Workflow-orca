# Auditing the business workflow examples

The [examples](../../../samples/OrcaCore.BusinessWorkflows/README.md) explain
the business inputs, faults and expected decisions. The driver copies the
same C# sources into a fresh directory with a package-only project. It checks
the twelve-package archive and verifies the ten restored Orca packages against
the manifest. The independent checker compares the receipt, staged source
bytes and actual event ledger with the selected build and local example files.

See the [draft Azure and managed Kubernetes plan](azure-plan.md) for cloud sizing and costs.

## Run a campaign

Use PowerShell 7, Python 3.10+, the pinned .NET SDK and Docker with Linux
containers for all modes except `Ephemeral`. Unpack the original release
archive including its checksum file into `$feed`. Point `$record` at the
matching directory containing `build.json` and `SHA256SUMS`. Run from the
repository root. The example below runs each mode separately in sequence.

```powershell
$pilot = 'eng/qualification/BusinessWorkflows'
$record = 'docs/releases/1.0.0-rc.2/hosted'
$build = Get-Content "$record/build.json" -Raw | ConvertFrom-Json
$minutes = 1
foreach ($mode in 'Ephemeral', 'Durable', 'Dag', 'Document') {
    $work = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
    & "$pilot/Invoke-Pilot.ps1" -PackageDirectory $feed -Version $build.version -SourceCommit $build.source -EvidenceRoot $work -Scenario $mode -Batches 2 -SoakMinutes $minutes
    $run = (Get-Item "$work/business-*").FullName
    python -B "$pilot/audit.py" $run $record --scenario $mode --batches 2 --minutes $minutes
    if ($LASTEXITCODE) { throw "Audit failed for $mode" }
    python -B "$pilot/test_audit.py" $run
    if ($LASTEXITCODE) { throw "Negative controls failed for $mode" }
}
```

Use one mode per dedicated, awake host for a twelve-hour trial by setting
`$minutes = 720` and selecting that mode. Running the four modes sequentially
takes at least 48 hours. Each mode completes whole batches until both minimums
are met. Each batch has a three-minute watchdog. Retain the run directory,
including the staged files, receipt and raw log. A restart begins a new run.
The audit checks elapsed load time, complete identities, results, repeated
events, branch outcomes and cleanup. The negative controls corrupt copies of
the ledger in memory. A short rehearsal gives no sustained performance result.
These correctness checks are separate from the release latency and recovery
limits in [EphemeralV1](../EphemeralV1/README.md) and
[PostgreSqlV1](../PostgreSqlV1/README.md).

## Step and sequence coverage

The table maps authored examples to the [compiler's instruction kinds](../../../src/OrcaCore.Core/Compilation/CompiledPlanModels.cs).
The driver checks observable behavior through public APIs. It does not trace
individual opcodes or enumerate every overload, sequence or scheduling order.

| Instruction family | Exercised sequence | Observable check |
| --- | --- | --- |
| `Init`, `Step`, `End` | Typed input, step retry, 24 consecutive draft steps, named typed result | Correct invoice, attempt, total and balanced entries |
| `If`, `IfJoin` | Price or quantity discrepancy selects dispute, otherwise reconcile | Both branches reach the expected term loop |
| `LoopCheck`, `LoopBack`, `LoopExit` | Zero, one, two or three terms followed by a timer | Exact iteration count |
| `StartScope`, `BranchReturn`, `ScopeJoin`, `ScopeExit` | Parallel and bounded item scopes each use both `WhenAll` and `WhenAllOutcomes` | Ordered results, branch identity, step trace and expected failure codes |
| `Delay` | Delayed branch, delayed screening, variable worker time, deadline during delay | Both joins complete or the deadline wins |
| `Wait` | Typed and untyped waits, consecutive waits, concurrent signoffs, cancellation and expiry | Payload matches, duplicate rejection, buffered fan-out, no leaked ephemeral waits |
| `Publish` | Typed job before a wait, typed decision after a join, untyped review after a lease | Retry before acceptance and after commit, one decision per document |
| `AcquireResources`, `ReleaseResources` | Durable ledger scope followed by publication | Lease present in the step and no queued requests or reserved units at exit |
| `ContinueAsNew` | Approval, typed step suspension, parallel signoffs, rollover, wait again | Same handle reaches the next accounting period |

The examples exercise completed and failed step results and both forms of
`StepResult.WaitForEvent`. The ephemeral preview uses both delegate forms,
a transient pool, a workflow deadline and a step timeout. Successful external
event delivery and subscription tests use durable ingress. The DAG cases add
two- and three-way dependency joins and keyed start replay. All database cases
use disposable PostgreSQL. The scenarios make no claim about other storage
providers, an external broker, native execution, or process failover.
