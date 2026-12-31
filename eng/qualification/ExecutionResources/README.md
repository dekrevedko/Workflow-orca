# Execution resource examples

These are standalone .NET 10 consumers of a local package feed. See the
[application guide](../../../docs/developers/execution-resources.md) for
scope, dependency injection, migration and recovery. Use a checkout with the
SDK in [global.json](../../../global.json), Python 3.10 or later, PowerShell
7 and Docker running Linux containers. Orders, Bank and Render start and
dispose PostgreSQL 17 containers. Rates and Claims run in process.

## Build once from the repository root

Use a fresh output directory outside the repository. The commands below
create one per example. The package script writes a development feed under
`artifacts`. It replaces existing phase-zero packages there. The examples
do not require a public package release.

```powershell
$ErrorActionPreference = 'Stop'
$q = 'eng/qualification/ExecutionResources'
$feed = 'artifacts/resource-sample-packages'
$work = Join-Path ([IO.Path]::GetTempPath()) ("orca-samples-" + [guid]::NewGuid())
dotnet restore OrcaCore.slnx
if ($LASTEXITCODE) { throw 'Restore failed' }
& ./tests/OrcaCore.DeveloperSurface.Guards/pack-exact-package-feed.ps1 -OutputDirectory $feed
foreach ($name in 'Orders', 'Rates', 'Claims', 'Bank', 'Render') {
    python -B "$q/build_consumer.py" $name $feed "$work/$name"
    if ($LASTEXITCODE) { throw "Failed to build $name" }
}
```

[The builder](build_consumer.py) copies the project outside the checkout,
uses an isolated NuGet cache, checks every restored OrcaCore archive against
the supplied feed and writes `packages.json`. For another aligned feed pass
`--version <version>`. Each program checks its own result and fails on an
unexpected observation.

## [Orders](Orders/Program.cs) shares four database slots

```powershell
$orders = "$work/Orders/bin/Release/net10.0/Orders.dll"
dotnet $orders 10000 split 1 --retry
dotnet $orders 10000 whole 1 --retry
dotnet $orders 10000 split 2 --retry
dotnet $orders 32 split 2 --durable --retry
dotnet $orders 10000 split 1 --durable --retry
```

Order and invoice steps share one keyed repository. The first group waits
for four bodies per host to make saturation observable. The calculation
and notification take 20 ms and 5 ms to keep the exercise short. The
write hits a real PostgreSQL table. The optional lost reply after the
first commit must add one save attempt and no additional row. Splitting
the steps also avoids a second calculation. Two independent hosts must
reach eight concurrent bodies. Durable uses distinct workflow definitions
to select the host and limits the load generator to 24 outstanding jobs.
A sample lifecycle dispatcher deduplicates delivery IDs in memory. Once all
business outputs have returned, the Durable sample checks every delivered
notification and waits for the outbox, timers, waits and recoverable owners
to drain. The elapsed business time excludes this final drain. The SQL checks
are for this isolated, fresh test database. Use a persistent sink when
notification delivery must survive a crash.
Allow extra time for the full Durable run.

## [Rates](Rates/Program.cs) covers rolling starts and class limits

```powershell
$rates = "$work/Rates/bin/Release/net10.0/Rates.dll"
dotnet $rates
dotnet $rates --real
dotnet $rates --break-rate
```

The last command is the negative control. It must fail because eleven
starts would fit in the first minute. The other runs test the same four
profiles. The virtual clock checks 59,999 ms and 60,000 ms. The real
clock runs all profiles concurrently for just over one minute.

| Profile | First minute | Concurrent peak |
| --- | ---: | ---: |
| Total starts only | 10 | 10 |
| Ten per lane, four lanes | 40 | 4 |
| Shared total and slow class | 10 | 4 including at most 2 slow |
| Independent orders and export keys | 6 submitted | 4 plus 2 |

## [Claims](Claims/Program.cs) reserves the last slot for urgent demand

```powershell
$claims = "$work/Claims/bin/Release/net10.0/Claims.dll"
dotnet $claims
dotnet $claims --fault
```

Use `ClaimsPriority` as the application rule. The separate exercise wrapper
holds an urgent claimant at the decision boundary so the two schedules are
observable. With three bodies held, cancelling the urgent start lets an
ordinary claim enter immediately. Under continuing urgent demand an older
ordinary claim recovers priority at five seconds. The fault switch injects
a single exception and waits for the policy diagnostic before advancing the
clock. The exact start allowance leaves no room for a leaked charge.

## [Bank](Bank/Program.cs) replaces a worker during a transfer

```powershell
& "$q/run-bank.ps1" -Consumer "$work/Bank"
```

The script runs three Durable hosts, then repeats with `--replace`. The
second run starts the third host as a dedicated child process, kills just
that child inside a transaction and verifies rollback before starting its
replacement. The same business key reopens the transfer. Each run checks
64 receipts, eight intentional rollbacks, every account balance, four
simultaneous posting transactions, unrelated progress during saturation
and zero active transactions after drain. The per-transfer advisory locks
serve as independent transaction markers. No transaction from the killed
worker can survive the verified disconnect in this scenario. A worker
isolated only from the workflow store can still reach a separate ledger.
Use the [live partition tests](../../../openspec/changes/add-shared-execution-resource-limits/artifacts/stage-27-live.md)
to exercise that case.

## [Render](Render/Program.cs) protects an external GPU licence

```powershell
$render = "$work/Render/bin/Release/net10.0/Render.dll"
dotnet $render
dotnet $render --reject
```

The farm records a unique render and the submitter loses its response.
In the first run, the ticket stays quarantined until a trusted reader
observes the exact job and ticket in the finished state. Confirmation
replay must report `AlreadyConfirmed`. In the second run the farm records
an explicit rejection. The registered reader attests rejection for that
dispatch and the pool releases automatically. Both paths finish with zero
reserved units and no queued requests. The farm table is an isolated
simulation. Use separate authenticated credentials for evidence in a real
deployment and never use an exception or missing record as proof.

For the historical invoice regression use the
[replay instructions](../../../openspec/changes/add-shared-execution-resource-limits/artifacts/stage-71-controls.md).

## [Comparison](Comparison/Program.cs) measures package overhead

[compare_packages.py](compare_packages.py) builds the same one-write workflow from
two external feeds. Use the reviewed control at `b158355e` and the exact
candidate under review. Record both source revisions alongside the package
maps. Use an idle machine for the measurements.

```powershell
$runner = "eng/qualification/ExecutionResources/compare_packages.py"
python -B $runner $control $candidate "$work/check-pg" --provider pg --profile unbound --smoke
python -B $runner $control $candidate "$work/check-sql" --provider sql --profile distributed-3 --smoke
```

The smoke flag runs eight workflows on each side with no timing verdict.
Without it, each invocation creates twelve clean databases in sequence,
a warm-up pair followed by five alternating pairs of 10,000 jobs. Run each
provider with `unbound`, `local`, `distributed` and `distributed-3` in separate
fresh output directories. The last profile uses three hosts. Unbound submits
eight jobs at once. Each bound comparison externally paces both arms to
four jobs. Timing starts at the committed start command's activity stop
and ends when the caller observes the correct output. Total throughput
includes submission. A duplicate body or a missing start observation fails
the run. The shuffled seed, fixed workflow ID and job names match in each pair.

Inspect the raw timestamps, host settings, database versions, package hashes,
logs and statement data before interpreting the paired ratios. PostgreSQL
uses pg_stat_statements. SQL Server counts ad hoc and stored procedure
statements with Extended Events. Each database must count exactly one receipt
insert per job. The resource-table counter includes background discovery.
It cannot by itself attribute an extra command to a particular step or prove
the absence of periodic renewal writes. Compare timings within one provider.
A timing pass alone does not qualify a provider for release.
