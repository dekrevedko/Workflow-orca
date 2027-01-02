# Durable host-local admission and confirmation

This covers tasks 3.2, 3.3 and 4.4 of the [shared resource change](../tasks.md).
The [worker guide](../../../../docs/developers/durable-worker.md) explains how to choose a scope.

## What survives a restart

The host owns a [budget per resource](../../../../src/OrcaCore.Engine.Durable/Execution/DurableLocalBudget.cs).
Different workers can set different numerical limits. They must agree on
scope, enabled constraints, classes, windows, lane mode and custom policy
identity. A compatible replacement reads the exact parked occurrence and
makes a fresh decision against its own capacity. Distributed grants still
use the shared budget and its original numerical profile.

The provider checks the owner, occurrence, attempt, deadline and stream
version in the same append as the dispatch receipt or wait. Local intent
uses the existing authority recovery index. No shared queue entry, new
table or persisted local counter is required. The host checks for a return
again when publishing a waiter. The wake path confirms that the occurrence
still exists before marking it due. A missed hint is recoverable through
the due index. Cancellation removes the corresponding waiter. A timeout
cannot return capacity while the step is still running.

## Replies and expiry

| Event | Start accounting | Author entry |
| --- | --- | --- |
| Provider rejects the write | Roll back the temporary reservation | None |
| Reply lost or caller cancelled during the write | Hold capacity until an authority read proves the outcome, even past a full window | Never from reconciliation |
| Committed and acknowledged | Charge once for a full interval from observation | Check ownership, control, deadlines and policy again |
| Policy expires by the last check | Keep the original charge and retire the dispatch | None |
| Fresh dispatch on the same attempt | Require a new decision and an available slot and start | Preserve the absolute deadline and retry ordinal |

[Provider certification](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.Local.cs)
uses a 100 ms decision. It checks confirmations at 99, 100, 101 and
61,000 ms and expiry during the separate database entry check. It advances
to one tick before the rate boundary, checks denial, then advances one
tick and requires a fresh dispatch. Rejection, cancellation, lost replies,
restart, a non-cooperative timeout and both orders of publication and
physical return have independent assertions.

## Shared turns and ordering

An overloaded SQL Server run reached the fairness assertion with one fewer
body call than expected. The original run lacked dispatch evidence. A
controlled reproduction forced two consecutive pre-grant visit expirations.
The previous test permitted only one. On a subsequent live run the diagnostic
recorded a different schedule with one committed dispatch, no wait and
no body entry after the shared turn expired.

The [ordering fixture](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.Resources.cs)
forces two pre-grant expirations under a shared turn and checks the original
wait ID, sequence, immediate eligibility, zero dispatches and rediscovery
before each retry. It uses a dedicated turn for the ensuing grant and
requires all nine calls in order. A separate shared-turn test delays the
reply until the actual visit budget expires after commit. It requires a
withdrawal, zero body calls for that grant, no refund, and exactly one
fresh entry after the window. Both local and distributed profiles exercise
this schedule.

## Reproduction

Run the following filter in each provider test project with Docker available.

```powershell
$filter = 'FullyQualifiedName~LocalDispatchConfirmation|FullyQualifiedName~LocalTimeoutRetainsCapacityUntilReturn|FullyQualifiedName~LocalQueueRetires|FullyQualifiedName~LocalReplayedConfirmation|FullyQualifiedName~ResourceWorkerReadinessAndShutdown|FullyQualifiedName~CommittedStartOutlivesSharedTurn|FullyQualifiedName~AtomicOrdinaryDispatch|FullyQualifiedName~Issue126_ParkedVisits'
foreach ($project in 'ProviderCertification', 'Providers.PostgreSql.Tests', 'Providers.SqlServer.Tests') {
    dotnet test "tests/OrcaCore.$project" -c Release --filter $filter
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
```

The Release build from the combined master at `1f3014f2` with this change
passed the focused filter across InMemory (17), PostgreSQL (18) and SQL
Server (18). The Ephemeral (757), Core (458), infrastructure (330) and
selected integration (64, including 13 protected recovery cases) runs passed.
The infrastructure run preceded the final shared-turn cases. The inventory,
provenance and recovery checks were repeated after adding them.

These are focused correctness checks. Provider performance, endurance,
rollback and the independent release review have separate acceptance criteria.

## Item, workflow and worker limits

Run `FullyQualifiedName~ParkedItemsRetainDagWindowAndFreePaths|FullyQualifiedName~ParkedVisitsLeaveWorkersForUnrelatedWork`
in the same three projects. All six cases per store passed. The
[shared fixture](../../../../tests/OrcaCore.ProviderCertification/ParkedWorkerTests.cs)
keeps one resource busy. Two DAG children each run a free sibling and
then retain two separate waiting items. The path ceiling binds in the
local case and the authored item limit binds in the distributed case.
Neither the fourth member nor the third child starts early. An unrelated
workflow returns 42 before the holder releases. All three child sums,
every member and every constrained step are checked after drain.

The paired worker tests run with manual and hosted continuation selection.
Six waiters yield their workers while two bodies remain active, so an
unrelated ninth workflow can enter. The original fully occupied control
remains in HostedPolicyTests. AtomicOrdinaryDispatch checks rejection of a
legacy throttle on an already resource-bound step.
