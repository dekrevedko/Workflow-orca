# Release preparation controls

[Task 7.1](../tasks.md) was exercised on the host-local runtime in
`0058c5e2` with the parking and isolation tests in `ac0a1af6` and
`99c5391b`. These results cover correctness. They carry no endurance or
deployment claim.

## Original regressions

| Control | What was observed |
| --- | --- |
| [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) | All 13 named protected controls in [ProtectedTransactionTests](../../../../tests/OrcaCore.Integration.Tests/RealWorld/ProtectedTransactionTests.cs) passed. Verified stop and attested rollback each drained four waves. Missing rollback proof retained both tickets until verified stop. The ten transaction-disposition variants included lost acknowledgements, SQL aborts, delayed replies, worker replacement and escaped sends. |
| [#126](https://github.com/dekrevedko/Workflow-orca/issues/126) | The two original [hosted policy tests](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/HostedPolicyTests.cs) passed. On each of the three stores both manual and hosted pumping passed with two active jobs, six parked requests and unrelated work. The local and distributed cases and the DAG membership checks are [recorded separately](stage-32-local.md#item-workflow-and-worker-limits). |
| [#76](https://github.com/dekrevedko/Workflow-orca/issues/76) | The original six-batch business replay completed twice against rebuilt feeds. Each batch ran four concurrent DAGs and one independent workflow. Each run reached 24 unique invoice IDs, 24 distinct event IDs, six retries, 12 disputes, six holds and six matches. Total debits and credits each reached 74,892. Invoice 21 completed. |
| Cancellation | [The original oversized-envelope test](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlEnvelopeLimitTests.cs) passed on PostgreSQL. Exact waiter cancellation and lost confirmation were separately exercised on all three stores. |
| Stale execution | [AtomicOrdinaryDispatch](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.cs) exercised ambiguous acknowledgement, three successive lost workers, old activity after replacement, fresh grants, replay and absolute deadlines. Both databases passed the additional [blocked-write scenario](stage-46-isolation.md). |

The selected integration run included 64 passes, among them the explicit
worker-loss invoice case. Count the protected and worker controls above
as subsets. Reproduce the core controls using the following filters with
Docker running.

```powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter 'FullyQualifiedName~ProtectedTransactionTests|FullyQualifiedName~HostedPolicyTests|FullyQualifiedName~InvoiceBatchesFinishAfterAWorkerVanishesMidRun' -- xUnit.Explicit=on
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter FullyQualifiedName~PostgreSqlEnvelopeLimitTests
```

## Replay the historical consumer

Run [replay_invoices.py](../../../../eng/qualification/ExecutionResources/replay_invoices.py)
from a clone containing [the original workload](https://github.com/dekrevedko/Workflow-orca/tree/76fa666dd80801afac6cfce0fce7ffb1ebf63988/samples/OrcaCore.BusinessWorkflows).
The two arguments are a local package feed and a **new** directory outside
the checkout. Supply `--version` when using a version other than
`0.0.0-phase0`. The script builds using an isolated cache and records the
actual package hashes and raw output alongside the consumer.

```powershell
python -B eng/qualification/ExecutionResources/replay_invoices.py $feed $newDirectory
```

[The compatibility patch](../../../../eng/qualification/ExecutionResources/invoice76.patch)
binds the event destination, registers its writer and initializes storage.
It adds unrelated work and checks the provider after completion. The
original concurrency, batching, per-batch watchdog, business deadlines,
retry conditions and result assertions remain unchanged. The historical
source emits two nullable warnings. An initial one-batch trial with a
one-minute post-run observation allowance ended while valid three-minute
deadline timers remained. The observation allowance is now four minutes.
Each full replay ended with 78 terminal workflow instances, zero timers,
zero unsettled outbox messages, zero waiting occurrences, zero due recoveries
and no reserved units or queued pool requests.
