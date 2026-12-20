# Combined workflow journeys

These tests combine workflow features the way an application would: events that arrive early or in bursts, retries inside loops and batches, shared capacity, deadlines, worker replacement and DAG failures. They add 25 scenarios to the [real-world jobs](../developers/real-world.md) and the [recovery suite](real-world-recovery.md). All data is synthetic.

## Run them

The in-process group needs only the SDK. The others start disposable PostgreSQL 17 databases and need Docker with Linux containers. Run these from the repository root.

```powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~InProcessTests"
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~EventConversationTests"
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~LoadRecoveryTests"
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~DagJourneyTests"
```

Workers are separate hosts in one test process that share a database. [ScenarioWorkers.cs](../../tests/OrcaCore.Integration.Tests/RealWorld/ScenarioWorkers.cs) starts, drains and abandons them.

## Events and conversations

Three durable workers share the work. [Source](../../tests/OrcaCore.Integration.Tests/RealWorld/EventConversationTests.cs)

| Scenario | What it shows |
| --- | --- |
| `ParcelScansArrivingInOneBurstAreAppliedInOrder` | Ten scans per parcel arrive at once through different workers. A loop applies them in acceptance order |
| `UtilityMeterKeepsEveryReadingAcrossGenerations` | Readings sent during `ContinueAsNew` reach the next generation. None is lost |
| `BuyersAndSuppliersNegotiateThroughPublishedEvents` | Twelve buyers hold three rounds each with suppliers that `StartOrDeliver` creates |
| `AppointmentConfirmationsRacingTheirDeadlineHaveOneWinner` | Sixty replies land within 300 ms of the wait limit. Each visit is confirmed or expired, never both |
| `RestaurantTicketCollectsEveryDishInMenuOrder` | Forty events arrive in reverse, most before their `ForEach` item is admitted. The join keeps input order |
| `ProductRecallReachesEveryJobThatHasNotParkedYet` | One fanout event reaches every job that is still in its delay |
| `SupplierRoundsPairEachDynamicRequestWithItsOwnReply` | A step returns `WaitForEvent` in a loop, and each round reads its own reply |
| `CancelledCaseReleasesItsReferenceForAReplacement` | Cancelling any of seven parked shapes frees the correlation for a new case |

## Load, retries and deadlines

[Source](../../tests/OrcaCore.Integration.Tests/RealWorld/LoadRecoveryTests.cs)

| Scenario | What it shows |
| --- | --- |
| `LoanApplicationsCombineMostBlocksWhileAWorkerIsReplaced` | Twenty applications use a deadline, retry, step timeout, branch, event, delay, batch and publish while a worker is replaced |
| `EveryVisitToAStepHasItsOwnOperationAndRetryBudget` | One step class used in a loop and two batches gets 18 operation IDs, each with its own attempts |
| `MonitoringStopsAtTheShiftDeadline` | `CompleteWithin` stops an endless loop at its limit |
| `CraneCapacityHoldsForAQueueOfLifts` | Twenty-four jobs on one worker share two leased units |
| `InvoiceBatchesFinishAfterAWorkerVanishesMidRun` | Six batches of 24 invoices survive a worker that disappears. Runs only on request |

The last test is marked explicit because work claimed by a lost worker stays reserved for up to five minutes. To run it, pass `-explicit only` to the test executable:

```powershell
dotnet tests/OrcaCore.Integration.Tests/bin/Release/net10.0/OrcaCore.Integration.Tests.dll -explicit only -method "*InvoiceBatchesFinishAfterAWorkerVanishesMidRun"
```

## In-process work

One ephemeral host, no database. [Source](../../tests/OrcaCore.Integration.Tests/RealWorld/InProcessTests.cs)

| Scenario | What it shows |
| --- | --- |
| `JammedPrinterJobGivesUpItsSlotWhileItWaitsToRetry` | A retry delay does not hold a transient pool slot |
| `TimedOutPrintKeepsItsSlotUntilThePrinterReallyStops` | A step that ignores cancellation keeps its slot after the timeout, so capacity is never exceeded |
| `CancellingTheQueueLetsTheRemainingLabelsPrint` | Cancelling the active and queued jobs frees the pool |
| `ShippingOptionsSettleTogetherWhenOneCarrierNeverAnswers` | A retried branch, a timed-out wait and a delayed branch join through `WhenAllOutcomes` |
| `InterruptedImportDoesNotKeepLinesFromFailedAttempts` | Changes to mutable state from a failed attempt are discarded |
| `HolidayBacklogKeepsEveryOrderSeparate` | One hundred workflows with five retried items each share eight slots without mixing results |

## DAG runs

Two workers share each run. [Source](../../tests/OrcaCore.Integration.Tests/RealWorld/DagJourneyTests.cs)

| Scenario | What it shows |
| --- | --- |
| `ReleaseShipsAfterAFlakySuiteRecovers` | A diamond succeeds after one node retries twice |
| `BrokenSuiteBlocksOnlyTheTasksThatNeedIt` | Dependents of a failed node are blocked. Unrelated nodes finish |
| `InvalidMappingFailsItsNodeWithoutStartingIt` | A throwing `MapInput` fails the node before any child starts |
| `ReleaseStopsWhenNobodyApprovesInTime` | A wait timeout in a child fails its node and blocks the next one |
| `CancelledReleaseAlsoCancelsItsPendingApproval` | Cancelling a run also cancels the child that is waiting |
| `ApprovalReceivedByAnotherWorkerReleasesTheNextNode` | An event accepted by one worker releases a child for the whole run |

A node can show `Running` and a `ChildInstanceId` up to about a second before that child exists. Until then, a direct event is rejected with `DirectInstanceNotFound` and `GetInstanceAsync` throws `WorkflowInstanceNotFoundException`. Retry both.

## Issue regressions

[ContractRegressionTests.cs](../../tests/OrcaCore.Integration.Tests/RealWorld/ContractRegressionTests.cs) runs by default. Select the group with the command below. The table records the originally reported behavior. The issue labels identify regression coverage and do not indicate current failure status.

~~~powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~ContractRegressionTests"
~~~

Two cases exercise explicit contract boundaries. For #114 the codec rejects a tuple with omitted fields before registration, while a record with named properties preserves all 13 items. For #120 [EV-011](../specs/05-requirements-events-waits-timers.md) permits a single parked owner of a shared key. One recall reaches that owner and three recipients that consume buffered copies later.

| Original report | Issue |
| --- | --- |
| Durable resource leases can stop all progress when two or more workers are running | [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) |
| A durable step that runs for seconds can run again on a healthy host, even after it failed with no retries left. Make its effects idempotent by operation ID | [#103](https://github.com/dekrevedko/Workflow-orca/issues/103) |
| A worker without the new definition version can park workflows of that version | [#104](https://github.com/dekrevedko/Workflow-orca/issues/104) |
| A condition, selector or `End` that throws parks a durable workflow instead of failing it | [#109](https://github.com/dekrevedko/Workflow-orca/issues/109) |
| The same error after a delay leaves an ephemeral workflow waiting | [#110](https://github.com/dekrevedko/Workflow-orca/issues/110) |
| PostgreSQL cannot store failure text that contains a NUL character | [#111](https://github.com/dekrevedko/Workflow-orca/issues/111) |
| Durations over 49.7 days build but fail at run time | [#112](https://github.com/dekrevedko/Workflow-orca/issues/112) |
| Tuples and public fields lose their values. Use records with properties | [#114](https://github.com/dekrevedko/Workflow-orca/issues/114) |
| A graceful stop can leave due timers claimed for five minutes | [#115](https://github.com/dekrevedko/Workflow-orca/issues/115) |
| Ephemeral `CompleteWithin` does not stop a workflow while steps are running | [#118](https://github.com/dekrevedko/Workflow-orca/issues/118) |
| One slow ephemeral workflow delays the timers of all others on its host | [#119](https://github.com/dekrevedko/Workflow-orca/issues/119) |
| `DefinitionFanout` can wake at most one workflow that is already waiting | [#120](https://github.com/dekrevedko/Workflow-orca/issues/120) |
| One database error while a timer fires delays the other timers of its batch by five minutes | [#122](https://github.com/dekrevedko/Workflow-orca/issues/122) |
| One rejected continuation update can cancel running steps of other workflows. A step that reports this as an error uses up an attempt | [#123](https://github.com/dekrevedko/Workflow-orca/issues/123) |
| Changing a workflow without raising its version is not refused, and parks the workflows already running | [#124](https://github.com/dekrevedko/Workflow-orca/issues/124) |
| Step metrics are missing for ephemeral workflows, and duplicate events are not counted | [#125](https://github.com/dekrevedko/Workflow-orca/issues/125) |
| Claim leases, worker concurrency and similar host settings cannot be changed (no test) | [#126](https://github.com/dekrevedko/Workflow-orca/issues/126) |
| An ephemeral timer can be lost, which leaves its workflow waiting until another timer runs on the host | [#132](https://github.com/dekrevedko/Workflow-orca/issues/132) |
| A busy durable workflow can start steps for up to three seconds after its `CompleteWithin` deadline | [#136](https://github.com/dekrevedko/Workflow-orca/issues/136) |

Branches and `ForEach` items of one workflow take turns: their step bodies do not overlap, as [CR-044](../specs/04-requirements-core-runtime.md#cr-044-parallelism-composes-with-serialization) requires. For work that must overlap, use separate workflows or DAG nodes.
