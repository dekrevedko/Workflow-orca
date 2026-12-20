# Real-world recovery follow-up

This pass investigates intermittent resource cleanup under competing workers, typed payment resumes, DAG recovery, and the separation between logical failure and physical PostgreSQL transaction settlement in ephemeral execution. Each new case uses synthetic data in a disposable PostgreSQL database. The tests retain their public expected-behavior assertions, and known failures have `KnownIssue` traits.

## Scenarios

| Area | Scenario | Acceptance condition |
|---|---|---|
| Resource leases | Deadline during blocked queue cancellation | A never-granted two-pool demand is cancelled before terminal status becomes observable. |
| DAG | Null resultful child after replacement | A completed null output is distinguishable from an unavailable output. |
| DAG | Mapper exception and independent posting | A mapper cancellation fails its node while the independent posting commits. |
| DAG | Two simultaneous DAG runs | The configured node cap applies per run, with four active payment waits across two runs. |
| DAG | Role-free worker joins completed child | A replacement coordinator resumes dependent business work using the committed child outcome. |
| DAG | Independent child cancellation | Only descendants of the cancelled child are blocked. Independent SQL work settles. |
| DAG | Blocked mapper | Mapping in one run cannot delay other runs, and a cancelled run cannot admit its child after the mapper returns. |
| DAG | Concurrent start | Sixteen compatible requests identify one run with exactly two committed receipts. |
| DAG | Cancel child queued for resources | Demand disappears without entering the protected step or admitting its dependent. |
| Payments | Four pending dynamic typed invoice-line waits | Each payment amount returns to its matching item following replacement and out-of-order callbacks. |
| Payments | Empty conditional after wait | The first business step still sees the matched typed payment. |
| Payments | Pure parallel projection after wait | Projection returns two results without consuming the pending payment before the first posting step. |
| Ephemeral | Synchronous transaction and step deadline | Logical failure precedes physical rollback of a timed-out attempt. |
| Ephemeral | Same synchronous transaction after initial yield | Logical failure and physical rollback are independently observable. |
| Ephemeral | Application query deadline | A local query cancellation with an active engine token follows the retry policy and preserves operation identity. |
| Ephemeral | Translated timeout | Wrapping the application cancellation in a timeout exception uses the configured second attempt. |
| Ephemeral | Parallel branch query deadline | The same local query cancellation follows the retry policy in a branch. |
| Ephemeral | Transient slot during timeout | Physical settlement and the capacity release are withheld until the old transaction rolls back. |
| Ephemeral | Retry after timeout | A second attempt cannot enter its protected slot until the earlier body returns. |
| Ephemeral | Host shutdown during transaction | Shutdown returns Incomplete while the transaction remains open, then Completed after rollback. |

## Intermittent resource lease findings

Reran two previously intermittent cases together six times. Sequential lease scopes stalled in four runs with the first scope quarantined and later demand still queued. This reproduces existing [#77](https://github.com/dekrevedko/Workflow-orca/issues/77). The never-granted demand deadline failed in two runs: one reported TimedOut before pool demand disappeared, and the other retained a Queued workflow obligation after both pool demands disappeared. A separate deterministic test holds a SHARE-mode lock on the resource governance records table, allowing reads while delaying queue cancellation. The two pools still count the never-granted demand after TimedOut becomes visible. This reproduced independently and is tracked in [#133](https://github.com/dekrevedko/Workflow-orca/issues/133).

## New confirmed discrepancies

| Issue | Regression | Observed result |
|---|---|---|
| [#133](https://github.com/dekrevedko/Workflow-orca/issues/133) | `QueuedLeaseDeadlineCannotPublishTimedOutWhileQueueCancellationAppendIsBlocked` | TimedOut became observable while the queued demand remained counted in both pools. |
| [#134](https://github.com/dekrevedko/Workflow-orca/issues/134) | `SynchronousSqlBodyCannotDelayPerAttemptTimeoutUntilPhysicalReturn` | A one-second step deadline produced its logical failure only after the synchronous SQL body physically rolled back and returned. |
| [#135](https://github.com/dekrevedko/Workflow-orca/issues/135) | `QueryCancellationFromSeparateDatabaseTimeoutRetriesWithStableOperation` | The application query token cancelled, the attempt token remained active, but the workflow failed with only attempt 1 and zero committed receipts. |

## Historical validation

On baseline `f67ec100`, .NET SDK 10.0.403, and local PostgreSQL 17, the focused Debug run completed **17 passed, 3 failed, 0 skipped** in 74 seconds. The Release integration build with warnings treated as errors passed, and the Release repeat produced the same **17 passed, 3 failed, 0 skipped** in 88 seconds. All eight DAG cases, all three structured payment cases, and six ephemeral SQL cases passed. The three failures match the issue table. The synchronous transaction after an initial yield, translated SQL timeout, and branch query-cancellation controls passed. The complete solution and earlier full real-world suite were not rerun in this pass.

## Running

```powershell
dotnet test tests/OrcaCore.Integration.Tests/OrcaCore.Integration.Tests.csproj --filter 'FullyQualifiedName~EphemeralSqlSettlementTests|FullyQualifiedName~DagRecoveryTests|FullyQualifiedName~QueuedLeaseDeadlineCannot|FullyQualifiedName~DynamicTypedInvoiceLine|FullyQualifiedName~PaymentEnvelopeSurvives'
```

The lease repeat used `FullyQualifiedName~SequentialLeaseScopesUseDistinctTokens|FullyQualifiedName~WholeWorkflowDeadlineCancelsImpossibleQueuedDemand`. Older classifications and workload details are in the [resource lease catalogue](real-world-resource-leases.md).
