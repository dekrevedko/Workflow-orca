# Business workflow integration tests

To learn the API, start with the [runnable examples](../../../samples/OrcaCore.Examples/README.md). This directory contains xUnit assertions, injected faults, clocks, competing hosts and disposable PostgreSQL databases.

## Run from the repository root

Use .NET 10 and Docker with Linux containers. The tests create their own PostgreSQL 17 databases. They do not read `ORCACORE_SAMPLE_POSTGRES`.

```powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~RealWorld"
```

| Select a narrower group | What it checks |
| --- | --- |
| [WorkflowExamplesTests](WorkflowExamplesTests.cs) | Every console output, changed carts, observer cancellation, duplicate signatures, late approvals, payout and outbox retries. This group needs only the SDK. |
| [EnterpriseJobsTests](EnterpriseJobsTests.cs) and [SmallBusinessJobsTests](SmallBusinessJobsTests.cs) | The same SQL and workflow definitions as the console, with independent assertions over each business table. |
| [WorkerReplacementTests](WorkerReplacementTests.cs) | A parked shipment receives a signature during worker replacement. The new host reopens the original instance. |
| [Event, load and DAG tests](../../../docs/testing/real-world-journeys.md) | Multi-worker routing, deadlines, joins and shutdown. |
| [Transaction and clearing tests](../../../docs/testing/real-world-recovery.md) | Real deadlocks, rollback, lost acknowledgements and repeated process crashes. |
| [Lease and protection tests](../../../docs/testing/real-world-resource-leases.md) | Reservations, review, settlement and verified stop confirmations. |
| [Recovery follow-up](../../../docs/testing/real-world-recovery-followup.md) | Queued deadlines, typed payment resumes, DAG recovery and ephemeral SQL settlement. |

## Where the database failures come from

[JobExecution](JobExecution.cs) submits the same batch under two different start keys. It disconnects before one commit and loses the next acknowledgement. The test sums results across both starts, checks the receipt count and verifies business rows. A third run must write nothing. The [sample store](../../../samples/OrcaCore.Examples/PostgreSql/JobStore.cs) supplies the real transaction in every case.

## Protected recovery

The default suite runs the [unattended bank sample](../../../samples/OrcaCore.Examples/PostgreSql/README.md#run-protected-bank-postings), trusted rollback and verified-stop controls for [#77](https://github.com/dekrevedko/Workflow-orca/issues/77). The two-host negative control checks both retained tickets and the blocked successor before confirming settlement. See [the test guide](../../../docs/testing/real-world-resource-leases.md#protected-bank-recovery).

## Separate runs

- [Worker loss](../../../docs/testing/real-world-journeys.md) has a separate explicit test because a claim can remain live for five minutes.
- `ClearingWorker` is an explicit child process entry point. Launch it through the [parent tests](ClearingCrashTests.cs) so its database and crash boundaries are set.
