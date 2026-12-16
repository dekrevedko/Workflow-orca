# Engine verification

Use PowerShell 7.3 or later and the .NET 10 SDK selected by the repository's global.json. Run from the repository root. The four suites share one [runner](Invoke-EngineChecks.ps1). Each invocation creates a fresh evidence directory. The pilots are outside the shipping solution and do not modify runtime assemblies.

~~~powershell
$scratch = 'C:\codex_scratch\Workflow-orca\engine-verification'
./verification/engines/Invoke-EngineChecks.ps1 -ScratchRoot $scratch -Suite Properties
./verification/engines/Invoke-EngineChecks.ps1 -ScratchRoot $scratch -Suite Schedules
./verification/engines/Invoke-EngineChecks.ps1 -ScratchRoot $scratch -Suite Protocols
./verification/engines/Invoke-EngineChecks.ps1 -ScratchRoot $scratch -Suite Providers
~~~

Use **-Suite All -Extended** to run all four suites with both FsCheck seeds. Only Providers and All need Docker. The CLI, Java and TLC downloads use the existing package infrastructure and [pinned TLC toolchain](../tla/toolchain.json). The runner reports the revision, changed paths, SDK, elapsed interval and outcome in run.json. Preserve the failing run directory before rebuilding.

## What each check establishes

| Area | Executable evidence | Scope |
|---|---|---|
| Ephemeral wait ownership | [WaitProperties](WaitProperties/README.md) and wait-ownership | WOP-002/004/006/009 cover contention, pre-commit rollback, redelivery and reuse of a single key |
| Ephemeral settlement | [CoyoteProbe](CoyoteProbe/README.md) and ephemeral-shutdown-quiescence | Serial execution, event versus timeout, continuation handoff on a resident lane and cancellation versus completion |
| Ephemeral capacity and retention | [RetentionProperties](RetentionProperties/README.md), ephemeral-retention and ephemeral-resource-grant | Age and count ties, pinned and physically active instances, logical disposal versus physical release |
| Durable claims | [LeaseProperties](LeaseProperties/Program.cs) and durable-continuation-lease | Reclaim, retry, release and terminal disposition of one retained continuation |
| Durable restart | [RecoveryProperties](RecoveryProperties/README.md) and durable-stop-handoff | Reopen from persisted ports at three committed boundaries. Compare timer, duplicate input, retry, cancellation and completion with uninterrupted execution |
| Durable writes | [AppendProperties](AppendProperties/README.md), [DurableProbe](DurableProbe/Program.cs) and durable-continuation-overlap | Expected-version conflict, replay and two competing writers. Only the winning timer and outbox effect should be claimable |
| Durable starts | [StartProperties](StartProperties/README.md) and StartWait | Competing compatible starts, interruption, conflicting waits and stale observation callbacks |
| Lease confirmations | [ConfirmationProperties](ConfirmationProperties/README.md) and LeaseRepair | Ticket identity, winner binding, capacity conservation and recovery after publication gaps |

The [Lean workflow](../../.github/workflows/lean-dag.yml) also runs
[commit recovery](CommitRecovery/README.md), [shared storage](StorageProperties/README.md)
and [checkpoint discovery](PageProperties/README.md). The independent driver,
provider and protocol checks have different bounds. See each guide for the
assumptions and replay commands.

[Coverage and limits](Coverage.md) maps the wider roadmap to existing qualification and identifies the separately owned DAG and deferred saga work. The [protocol runner](Invoke-ProtocolChecks.ps1) selects 26 profiles across seven existing models. Normal searches must complete. Witnesses and mutations must violate the designated predicate. Use the [two-observer wait checks](../tla/wait-ownership/full-bound-results.md#reproduce) for wider wait qualification. The original joint SafetySmall experiment timed out at 300 seconds.

## Reproduce a failure

Properties uses FsCheck 3.6.0 with seed 12345 and odd gamma 67891. Extended adds 971 and 31729. Each of the ten properties includes a deliberate fault. The runner requires exit 1, the intended mismatch and a reduced example for each control. A build error cannot satisfy a control. Use the last-step seed, gamma and size for single-case replay. For example, these intentional failures should reduce to a stale release against a second claim.

~~~powershell
dotnet run -c Release --project verification/engines/LeaseProperties -- --negative-control
dotnet run -c Release --project verification/engines/LeaseProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
~~~

Schedules runs the free-lane shutdown case on the ordinary CLR before rewriting scratch copies. Strict Coyote must reproduce a known lost update before exploring production paths. The .NET 10 Task.WhenAll overload previously returned an uncontrolled task, so the probes submit both operations before awaiting each separately. The direct shutdown-free diagnostic remains outside the passing strict set because Coyote could not control CancelAsync. See [diagnostic details](CoyoteProbe/README.md#direct-shutdown-diagnostic). Neither CLR repetitions nor controlled paths establish exhaustive coverage.

## Automation and cost

The [standalone workflow](../../.github/workflows/engine-verification.yml) runs the first seed, controlled schedules and a three-store differential sample for relevant pull requests. The nightly configuration adds both seeds, focused TLC and database runs. Manual runs include databases only when selected. Jobs use read-only repository permissions, cancel superseded runs and retain failure evidence for seven days. Existing release and DAG workflows remain independent.

Local Windows qualification with SDK 10.0.403 on engine sources from 3e86f3ea exercised 6,200 positive in-memory FsCheck cases across two seeds, seven injected faults, 525 fair Coyote paths and 100 ordinary shutdown iterations. TLC completed nine normal profiles and found all 17 expected witnesses or mutation failures. The ephemeral, durable and in-memory provider certification projects passed 691, 319 and 325 tests respectively. The infrastructure guard filter passed 164 tests. The two database seeds exercised 24 ordinary histories and 24 competing-owner races on each of the in-memory, PostgreSQL and SQL Server providers. Both contenders prepared distinct outbox and timer effects. Only the winning effects were claimable. These are bounded local observations. Hosted execution and release qualification require separate evidence.

| Local suite | Measured wall time | Default use |
|---|---:|---|
| Properties, two seeds and seven controls | 34 s | One seed for pull requests |
| Schedules, native shutdown and synthetic replay | 12 s | Pull requests |
| Protocols, 26 selected profiles | 79 s | Nightly and manual |
| Providers, two seeds with disposable containers | 204 s | Historical pre-differential run, nightly and optional manual |

The times are from a Windows workstation with cached images. The suites ran separately and some overlapped. They are indicative costs, not hosted performance guarantees.

## Production mutation check

From the repository root run `python verification/engines/check_mutations.py C:\codex_scratch\Workflow-orca\engine-verification` with Python 3.12+, Git and the same .NET prerequisites. The runner takes committed HEAD, builds a disposable archive under the scratch directory and checks a clean baseline before each single mutation. Inspect the run's `results.json` and logs. A build failure or an unrelated exception does not count as detection.

At `28a1fe49` the checks detected all 13 selected mutations. They covered duplicate waits, deduplication, rollback, wait identity, retention pinning, stream version, stale mark and release, lost and premature timers, lane ownership, capacity and terminal state. Baseline and mutation pairs took about 5 to 10 seconds each locally. Run this separately when changing the oracles or production mutation sites. It is outside the routine PR budget and measures sensitivity only to these faults.
