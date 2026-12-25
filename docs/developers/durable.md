# Develop durable workflows

## Run the approval sample

Run the sample from the repository root with the .NET 10 SDK installed.

```powershell
dotnet run --project samples/OrcaCore.SampleHost -- --approval-example --environment Development
```

The sample prints `Approved and dispatched order-42 while order-41 was still waiting, then approved order-41.`
Each order releases its preparation ticket before waiting for approval. With
one ticket available, the second order can prepare and finish while the first
is still parked. The development provider and example dispatcher keep their
data in this process. [Approval workflow source](../../samples/OrcaCore.SampleHost/ApprovalExample.cs)

## Build the worker and callback roles

In a .NET Generic Host, register the provider first and call
`AddOrcaCoreDurableEngine(DurableEngineHostOptions)`. Set structured execution
limits and configure the resource-governance partition and any pools the
definitions use. Register typed `IStep<TState>` implementations with DI and
stage definitions with `AddWorkflow` before building the host. For each
authored `Publish`, register an `IWorkflowEventDispatcher` and declare the
exact writer contract. The approval sample calls
`services.AddOrcaCoreEventWriter(ApprovalCompleted)`. Start the
host before serving application requests so the continuation, timer,
reconciliation and outbox services can run. Stop the host to drain active
work within its shutdown budget.
[Host registration](../../samples/OrcaCore.SampleHost/Program.cs)

A separate callback process registers the same durable store and declares
the event contracts it can read. The [Kubernetes companion](../../samples/OrcaCore.KubernetesCompanion/Program.cs)
calls `ingressServices.AddOrcaCoreEventReader(JobEvents.Terminal)` before
`AddOrcaCoreDurableEventIngress()`, then resolves `IWorkflowEventIngress`. That
role persists inbound events and hands off continuations to a worker. When
a step creates a typed wait dynamically, declare its reader on replacement
workers too. Those workers can resume the wait without running the step that
created it. For payloadless signals, register
`services.AddOrcaCoreEventReader(signalContract)` on the worker as well.
A signal-only wait does not declare a reader automatically.
Engine hosts also expose the ingress port. Add `AddOrcaCoreDag(DagHostOptions)` to a
durable engine host when it should coordinate DAG runs.
[Role registration source](../../src/OrcaCore.Durable.Hosting/OrcaCoreDurableEngineServiceCollectionExtensions.cs) ·
[DAG example](../../samples/OrcaCore.Examples/DagExample.cs)

## Start, observe, and recover

Resolve the exact typed definition reference through
`IWorkflowDefinitionRegistry` and call `StartOrGetAsync` with a stable request
key and the same input on retry. Keep the instance ID for correlation and
operations. Inspect registration and start conflicts before retrying with
different inputs or versions. Use `GetSnapshotAsync` to inspect status,
active waits, and recorded failure information. `WaitForOutputAsync` observes
typed output, including completion by another worker. If an instance reaches
a terminal status without successful output, catch
`WorkflowOutputUnavailableException` and use its `Status` and `Failure`
for application decisions. The wait token controls only local observation.
To request workflow cancellation, call `RequestCancellationAsync` on the
instance handle.
[Workflow facade](../../src/OrcaCore.Abstractions/Facades/WorkflowFacadeContracts.cs)

### Wait for a final status

Use `WaitForTerminalAsync` on a Durable instance handle when the decision depends on how the workflow ended. It works with or without a typed output. The [invoice example](../../samples/OrcaCore.Examples/TerminalExample.cs) runs both a completed registration and a cancelled collection.

```sh
dotnet run --project samples/OrcaCore.Examples -- --terminal
```

Given an accepted start and a request token, limit the caller's wait independently of the workflow deadline.

```csharp
var instance = start.GetHandleOrThrow();
using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
deadline.CancelAfter(TimeSpan.FromSeconds(30));
var final = await instance.WaitForTerminalAsync(deadline.Token);
Console.WriteLine($"{final.InstanceId} ended with {final.Status}");
if (final.Failure is { } failure)
    Console.WriteLine(failure.Code);
```

- Completed, Failed, TimedOut, Cancelled and Terminated all return snapshots. Use the status, outcome and failure to decide what to do next. Use `WaitForOutputAsync` separately for a typed result.
- Cancelling the observation token raises `OperationCanceledException` and leaves the workflow running. To cancel the workflow, call `RequestCancellationAsync`. Acknowledgement can precede finalization. Observe with a live token until the actual outcome is known. A parked workflow can wait indefinitely.
- A start can return before any wait registers. A creating visit may reject a duplicate inline, while a later worker records the failure on the instance. For a readiness check, inspect `(await instance.GetSnapshotAsync(token)).ActiveWaits` and match the expected contract, correlation ID and wait identity. A snapshot can miss a short-lived registration. A terminal wait does not observe intermediate transitions.
- Local commits can wake the caller. For another host's commits, each pending observation schedules a new read within one second after its previous read finishes. Allow for scheduler and database latency. Reuse the returned snapshot to avoid another read. Large numbers of independent callers generate independent reads.
- Stopping or disposing the observer cancels its waits. After restart, reopen through `await definition.GetInstanceAsync(instanceId, token)` with the compatible definition and wait again. Observation does not extend retention. A missing projection raises `WorkflowInstanceNotFoundException`. Other query failures propagate.
- Terminal status describes committed workflow state. Physical cleanup and downstream delivery may still be pending. Ephemeral handles reject this method and retain `WaitForSettlementAsync`. DAG runs have their own terminal wait.

### Replace a worker

When replacing a worker on the same engine build, use the same store and
schema. Install the compatible definition version and fingerprint with its
step types before starting the replacement. The replacement resumes from
committed state, execution position and pending continuations. A worker
without the requested version leaves the continuation
available for a compatible peer. Keep old definitions registered while they
still have live work. For a different engine build, follow the
[coordinated cutover](durable-worker.md#switch-worker-builds).

PostgreSQL binds each workflow ID and version to the compiler's structural
fingerprint in the shared schema. Starting a worker, requesting a staged handle,
resolving a child for DAG admission or recovery, and registering a new definition
require database access, even before the first start.
A conflicting batch fails as a unit with
`WorkflowDefinitionRegistrationConflictException`. A direct registration
returns a typed conflict. Deploy the original definition to resume existing
work and give the replacement a new version. Never edit the binding table
to force a match. The structural check cannot identify changes inside
step or projector code, or every swap in the roles of existing data types.
Version those changes too.
[Durable driver requirements](../specs/16-requirements-durable-driver.md) ·
[PostgreSQL load and restore pilot](../../eng/qualification/PostgreSqlV1/README.md)

## Size a worker and plan shutdown

Set the four continuation limits on `DurableEngineHostOptions`. Use its
`OperatingPolicy` property to customize polling, batches, claim leases,
recovery, retries, segment limits, diagnostics and shutdown. The
[worker settings guide](durable-worker.md) covers typed registration,
defaults, valid ranges and [rollout and rollback](durable-worker.md#upgrade-and-roll-back).

A Durable owner executes an instance locally. A compatible worker on another host
can recover it from shared storage. A timer commit can wake the local pump sooner.
When one visit settles, another eligible instance can use its slot immediately.

| Decision | Default behavior |
| --- | --- |
| How many instances can advance together? | Up to eight per continuation pump across ordinary and recovery work, independent of per-instance path limits and inline execution. |
| How many reminders can one visit handle? | Up to three for one workflow instance, with four extra records shared across the pump. Each ordinary read returns at most eight. |
| When can a replacement retry? | Each new continuation claim has a five-minute lease. Provider time governs lease expiry and recorded retry dates. Recovery scans run every five seconds. |
| How long can shutdown take? | Admission closes immediately. The worker signals cancellation after 25 seconds and allows up to four more for conditional cleanup. An earlier host deadline wins. |

Keep the database and dispatcher available through shutdown. Allow additional
time if external calls take longer to acknowledge cancellation. Forced process
termination can leave claims unavailable until their leases expire.

[Host policy tests](../../tests/OrcaCore.Integration.Tests/CurrentSurface/HostedPolicyTests.cs) ·
[Scheduling and replacement](../durable-driver-lane-host.md) ·
[Worker diagnostics](durable-worker.md#diagnose-delays)

## Choose a wait route

Only one active wait may own a definition, event contract and correlation
tuple, even across versions. Give each outstanding invoice its own correlation.
If a start reports `AmbiguousWaitRegistrationException`, replay its exact key
and input to retrieve the failed instance. The rejected subscription stays
closed when the other owner finishes.

`DefinitionFanout` takes a snapshot of current nonterminal instances. Each
target receives an independently buffered copy that requires a matching event
contract **and** correlation. Acceptance alone says nothing about consumption.
Two jobs can each consume their copy when they later reach a matching wait,
even if a newer job now owns the live subscription. That newer job is excluded
from the original snapshot and receives no copy on redelivery.

For a recall that must wake several already parked jobs, use a unique
correlation per job and send one direct event per job with a distinct stable
event ID. At most one job can park on the shared recall key.
[Wait ownership examples](../../tests/OrcaCore.Integration.Tests/CurrentSurface/WaitOwnershipTests.cs)

## Cut over to the new PostgreSQL schema

Use a fresh schema for this candidate. The initial schema keeps full text
identifiers, indexes them by hash with equality rechecks, and links each
fanout target to its root acceptance sequence. A worker opening the earlier
`001_initial` journal will reject its digest before processing work.
Never rewrite that journal to bypass the check.

Follow the [cutover checklist](../v1-acceptance-checklist.md). Drain and
fence the previous deployment with its original binaries, preserve its backup
and verify the new schema before switching traffic. Keep a single worker
version per store. Restore backups with the exact build that wrote them.
Allow one additional non-pooled PostgreSQL session per worker for step
ownership. Session locks require a stable backend connection.

## Handle delivery and failures

- For inbound delivery, preserve the event ID and the complete original
  envelope on retry, including route, payload and occurrence time. Acknowledge
  the source only after `AcceptAsync` returns `Accepted` or `Duplicate`.
  Handle `Rejected` according to its reason, such as dead-lettering a semantic
  rejection. Let transport and storage failures reach the source retry policy.
- Authored `Publish` records an outbox event for delivery. Return success
  from the dispatcher only after the transport confirms delivery. Map
  retryable and permanent failures to the corresponding dispatch results.
  Dispatch may redeliver an event, so deduplicate consumer effects by event ID.
  Awaiting workflow output observes workflow completion. Observe delivery
  separately when the caller needs confirmation.
- A step may run again after failure or takeover. Use
  `context.Execution.OperationId` as the stable idempotency key for an
  external effect. State changes from a failed or fenced attempt are discarded.
  External work can continue after a logical timeout. Protected capacity can
  remain held until trusted stop or completion evidence arrives.

[Broker adapter examples](../../samples/OrcaCore.SampleHost/BrokerAdapters/README.md) ·
[Step execution context](../../src/OrcaCore.Abstractions/Steps/StepContext.cs) ·
[Protected execution, repair and protocol migration](protected-execution.md) ·
[Resource governance guidance](../observability/resource-governance-dashboard.md)

## Select the storage and deployment boundary

PostgreSQL is the v1 production storage target. Register it with
`AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connectionString, schema))`.
SQL Server is experimental. Before deploying the new source build against an
existing store, check the [offline conversion requirements](../../openspec/changes/isolate-workflow-storage-contention/artifacts/cutover.md).
Use the in-memory provider for development and
tests in a single process. OrcaCore is prerelease. Check qualification for
the package version and environment you deploy. The application owns network
endpoints, credentials, broker integration, and operator authorization.
[Storage and readiness notes](../production-readiness.md) ·
[Package installation](../packages.md)
