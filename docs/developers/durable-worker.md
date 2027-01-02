# Configure a Durable worker

Start with the defaults. A worker can advance **eight instances** at a time through
the continuation pump. It can hold **twelve continuation records** across those
visits, with up to **three for one instance**. Grouping lets one visit handle
several reminders for the same workflow. Each delivery still has its own attempt
number, lease and settlement.

[Register a worker](#register-a-worker) · [Choose grouping limits](#choose-grouping-limits) ·
[Operating policy](#operating-policy) · [Diagnose delays](#diagnose-delays) ·
[Upgrade and roll back](#upgrade-and-roll-back)

## Register a worker

Use the `OrcaCore.Hosting` namespace in `OrcaCore.Durable.Hosting` from this
checkout. Keep the engine, hosting and provider packages on matching versions.
Register InMemory, PostgreSQL or SQL Server first, then choose **one** helper
below. Keep your application's pool definitions, throttles, steps, workflows and
event registrations. The helpers use an empty pool catalog. See
[worker and callback registration](durable.md#build-the-worker-and-callback-roles)
for the complete host lifecycle.

### Keep the default operating policy

This helper spells out the four grouping defaults. You can omit those four
initializers and `OperatingPolicy` to get the same limits.

```csharp
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using OrcaCore;

static class DurableRegistration
{
    public static void Register(IServiceCollection services)
    {
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 4,
                StepThrottles = []
            },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("orders"),
                Pools = []
            },
            ContinuationWorkerConcurrency = 8,
            ContinuationMaxRecordsPerInstance = 3,
            ContinuationExtraRecordLimit = 4,
            ContinuationMaxRecordsPerClaim = 8
        });
    }
}
```

### Share an orders database across workers

For running examples, migration and custom allocation, see
[execution resource limits](execution-resources.md). For an existing incident
use the [operator runbook](execution-resource-operations.md).

Use the same resource name and partition on every worker connected to the same
workflow store. After registering PostgreSQL or the experimental SQL Server
provider, configure the budget once. This example allows four active step
invocations across workers and ten starts in any rolling minute across all four.

```csharp
using OrcaCore;
using OrcaCore.Hosting;

var db = ExecutionResourceName.Create("orders-db");
services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
{
    StructuredExecution = new()
    {
        MaxConcurrentExecutionPathsPerInstance = 4,
        StepThrottles = []
    },
    ResourcePools = new()
    {
        PartitionId = ResourceGovernancePartitionId.Create("orders"),
        Pools = []
    },
    ExecutionResources = ExecutionResourceCatalog.Create(c =>
        c.For(db).Distributed().MaxConcurrent(4).MaxStarts(10, TimeSpan.FromMinutes(1)))
});
```

On a workflow path, use `.Then<SaveOrder>().UsingResource(db)`. For a step that
always uses this database, put `[UsesResource("orders-db")]` on the step class
instead. Other steps can share the same budget without a list of step types in
the host. Keep calculation and notification in separate steps if only the save
needs a slot. Avoid a legacy throttle on the same step.

#### How the step gets a connection

Orca checks capacity before calling `ExecuteAsync`. The provider records
the permit against that physical dispatch. The workflow keeps just the resource
binding. No connection goes into workflow state, and ordinary admission leaves
`context.ResourceLease` empty. That property belongs to protected execution.

Use .NET dependency injection to supply the actual database client. For example,
these registrations use Npgsql and the attribute form of the binding. Use
`OrdersDb.Key` for the resource name in the host configuration above too.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore;

services.AddKeyedSingleton<NpgsqlDataSource>(OrdersDb.Key,
    (_, _) => NpgsqlDataSource.Create(ordersConnectionString));
services.AddTransient<SaveOrder>();

public static class OrdersDb
{
    public const string Key = "orders-db";
}

[UsesResource(OrdersDb.Key)]
public sealed class SaveOrder(
    [FromKeyedServices(OrdersDb.Key)] NpgsqlDataSource source) : IStep<Guid>
{
    public async ValueTask<StepResult> ExecuteAsync(
        StepContext<Guid> context, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand(
            "insert into posted_orders(order_id) values ($1) on conflict (order_id) do nothing",
            connection);
        command.Parameters.AddWithValue(context.State);
        await command.ExecuteNonQueryAsync(token);
        return new StepResult.Completed();
    }
}
```

Here the workflow passes a stable order ID as its state. The table has a
unique constraint on `order_id` so replay cannot insert a second row for that
order. The host owns the shared data source. Each invocation disposes its own
connection. Open it inside the method, never in the constructor. For SQL Server
the same pattern works with an injected factory that opens a `SqlConnection`.

A step can run again even when the first database transaction committed.
For example, a worker can lose the acknowledgement or encounter a conflict
when saving the workflow result. The same attempt can then run twice. Use
a stable business key such as `order_id` for deduplication. For a balance
update, insert a unique receipt and change the balance in one transaction,
applying the change only when the receipt is new. Each admitted start
counts against the rate limit even if the receipt already exists.

The shared constant helps keep the two registrations aligned. Orca cannot
verify which database the injected service actually uses. DI resolves the
client independently of the admission policy. A manual call outside the
workflow does not acquire a permit.

For two services sharing a policy, the
[typed DI prototype](../../openspec/changes/add-shared-execution-resource-limits/artifacts/typed-resource-di.md)
binds both a data source and a repository to the same name. It includes a
runnable PostgreSQL example and checks for registration mistakes. The helper
belongs to the example and adds no new runtime API.

The application still opens and closes its own connections. One start counts
one admitted invocation, including a fresh retry. A single invocation can issue
several database transactions. Use one transaction per invocation if you want
the start limit to bound transaction attempts. A waiting invocation parks
without occupying a worker. On restart the scheduler can rediscover it even
when the original wake-up was lost.

#### Choosing the scope

For a four-connection pool on **each** host, replace `.Distributed()` with
`.OnThisHost()`. Two such hosts can start eight saves in parallel and up to
twenty in a rolling minute. To protect one database with a total limit of
four saves and ten starts per minute across both hosts, keep `.Distributed()`.

A host keeps its own counters and starts fresh after restart. A timed-out
call that ignores cancellation keeps its slot until it returns. Waiting jobs
leave the worker free. The store retains the exact pending step, so a
compatible replacement can pick it up with its own local capacity.

A lost database reply leaves a local start reserved until the host resolves
that dispatch. If it committed, the full rate window runs from confirmation.
A custom `WithPolicy` rule can further restrict local admission. If its
eligibility expires before the step can start, the committed start still
counts. The step must qualify again and keeps its original attempt deadline.

Workers sharing a key and partition must agree on scope, classes, enabled
constraints, rate mode, window and custom policy identity. Numerical limits
can differ for local profiles. Distributed profiles require identical limits
and built-in policies. Registration rejects incompatible workers before they
can take work. Restore the original configuration to resume parked work.
Drain before migrating to a new key, since two keys create independent budgets.

A distributed permit can expire while an unreachable worker is still running.
Keep protected execution for effects that must retain capacity until verified
stop or settlement.

If `owner_renewal_uncertain` appears, check store reachability, lock waits
and ownership transitions. During owner shutdown a database interruption
can be resolved by a confirmed release of the same grant revision. A lost
renewal reply can leave a newer revision in place. Let the store arbitrate
recovery. Never resubmit a business effect solely because this counter rose.

### Customize batches, leases and segment length

This alternative sets the continuation caller limit to 20, the continuation
lease to 90 seconds, the timer lease to two minutes and the command limit to 24.
The ordinary read still returns at most eight rows. Choose a lease that covers
queueing and the slowest expected claim-to-settlement time, including pauses
and database latency.

```csharp
using System;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Hosting;

static class WorkerConfiguration
{
    public static void Register(IServiceCollection services)
    {
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 4,
                StepThrottles = []
            },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("orders"),
                Pools = []
            },
            WorkflowEventFailureLimit = 5,
            ContinuationWorkerConcurrency = 8,
            ContinuationMaxRecordsPerInstance = 3,
            ContinuationExtraRecordLimit = 4,
            ContinuationMaxRecordsPerClaim = 8,
            OperatingPolicy = new()
            {
                ContinuationPumpBatchSize = 20,
                ContinuationClaimLeaseDuration = TimeSpan.FromSeconds(90),
                TimerClaimLeaseDuration = TimeSpan.FromMinutes(2),
                MaxCommandsPerSegment = 24
            }
        });
    }
}
```

### Validate once per host

`AddOrcaCoreDurableEngine` validates and copies the settings and collections
before changing the service collection. An equivalent repeat, including explicit
defaults, reuses the registration. A different value throws
`InvalidOperationException` even if a tighter limit masks it. Passing a null
`OperatingPolicy` throws `ArgumentNullException`. An invalid grouping or
operating policy limit throws `ArgumentOutOfRangeException` naming the property.
Overflow of W + E names
`ContinuationExtraRecordLimit`.

Read application configuration into the typed options at startup. The worker
has no automatic binder or live reload. **Restart the worker to change its
policy.** Each host has its own limits. An ingress-only registration runs no
worker loops.

## Choose grouping limits

Set these values on [`DurableEngineHostOptions`](../../src/OrcaCore.Durable.Hosting/DurableEngineHostOptions.cs).
All ranges are inclusive.

| Setting | Default | Range | Scope |
| --- | ---: | --- | --- |
| `ContinuationWorkerConcurrency` (W) | 8 | 1 through `Int32.MaxValue` − E | Worker slots shared by ordinary continuation visits and expired-owner recovery on one pump |
| `ContinuationMaxRecordsPerInstance` (K) | 3 | 1 through `Int32.MaxValue` | Records for one workflow instance in a visit |
| `ContinuationExtraRecordLimit` (E) | 4 | 0 through `Int32.MaxValue` − W | Additional leased records across all grouped visits on one pump |
| `ContinuationMaxRecordsPerClaim` (B) | 8 | 1 through `Int32.MaxValue` | Rows returned by one ordinary continuation read |

A read can return at most the smaller of B and the caller's current allowance.
The hosted caller starts at `ContinuationPumpBatchSize` and may reserve a share
for recovery. With `r` worker slots and `e` extra records reserved for the read,
the result is also bounded by `r + e` and `r × K`. Without a worker slot the
pump skips the claim. B leaves recovery, timers, promotions, inbox and external
delivery limits unchanged.

The store gives eligible instances a first record before adding extras in
rounds. With two free workers, two eligible instances and room for three
records, the pump can take A, B, A. With only one free worker it can take three
for A if two extra permits are available. All three reminders lead to a single
visit under fresh execution authority. The worker checks each record separately.
A stale acknowledgement cannot settle a replacement attempt.

W + E counts local reservations and work through cleanup. After a crash or a
lost claim reply the store may still hold leases outside this count. A free slot
can refill while other visits are busy. Inline advancement has separate limits.
Adding hosts increases available slots while each instance keeps one execution
owner. InMemory workers must share one store and cannot recover after losing
that process.

The built-in stores support grouping for worker-scoped continuation claims.
If a decorator hides support, the pump reserves one slot per possible row,
keeps one valid record per instance and conditionally releases duplicates.
A verified legacy record without a worker target travels alone for its instance.
Use K = 1 or E = 0 to disable extra records, or B = 1 to restrict reads to
one row. These choices preserve compatibility and fencing checks.

## Operating policy

Set these properties on [`DurableHostPolicyOptions`](../../src/OrcaCore.Durable.Hosting/DurableHostPolicyOptions.cs)
through `DurableEngineHostOptions.OperatingPolicy`. **Count** means an integer
from 1 through `Int32.MaxValue`. **Duration** means a finite `TimeSpan` from
1 through 4,294,967,294 whole milliseconds. Narrower limits take precedence.
All endpoints are inclusive. Fractional milliseconds and infinite delays are
invalid.

### Continuations and execution

| Setting | Default | Range | Effect |
| --- | ---: | --- | --- |
| `ContinuationPumpInterval` | 1 s | Duration | Periodic ordinary discovery, promotion, inbox and backlog sweep. Wakeups and refill can run sooner. |
| `ContinuationPumpBatchSize` | 100 | Count | Each ordinary, recovery, promotion and inbox read has this base ceiling. Smaller batches can increase reads. |
| `ContinuationClaimLeaseDuration` | 5 min | Duration | New ordinary continuation leases, grouped or ungrouped. Short leases increase exposure to repeated attempts. |
| `ExpiredOwnerScanInterval` | 5 s | 1–5,000 ms | Independent owner discovery tick. Faster scans cost more reads and cannot override a live owner. |
| `ContinuationDrainTimeout` | 25 s | 1–4,294,963,294 ms | Delay from the first stop signal to cancellation of remaining entered work. Reserve four more seconds for cleanup. |
| `ContinuationMaxDriveAttemptsBeforePark` | 5 | Count | Consecutive failures at one unresolved workflow position before quarantine. One parks on the first attributable failure. |
| `ContinuationInitialFailureBackoff` | 1 s | 1–60,000 ms | Initial durable retry delay. It doubles to a maximum of 60 seconds. |
| `MaxCommandsPerSegment` | 64 | 1–64 | Maximum commands admitted per ordinary segment. A lower cap can increase yields and checkpoint traffic. |
| `MaxSegmentDuration` | 30 s | Duration | Time available to admit commands or steps. Running code may take longer. Include mandatory provider reads in this budget. |

A segment advances the stored position until a boundary such as a wait, a
budget limit or completion. Required shared work uses at most 32 commands and
one second per segment, retaining smaller configured bounds. Each follow-up
uses that same time cap and at most one command. A visit permits up to three
follow-ups, including at most two dispatch opportunities and one immediate
retry admission. Hard exhaustion ends the visit. Settlement of entered work
still applies. These limits leave workflow and step timeouts unchanged.

A failed grouped visit counts once. With defaults the first four attributable
failures at the same position schedule delays of 1, 2, 4 and 8 seconds. The
fifth parks the instance. Provider time governs the recorded date and the due
check. A replacement honors that date and the existing streak. A changed
threshold applies on the next attributable failure. Use consistent policy
across hosts for predictable retries. Authored step retries, inbox handoff
failures and external delivery attempts have separate counters.

### Outbox, timers and maintenance

| Setting | Default | Range | Effect |
| --- | ---: | --- | --- |
| `OutboxPumpInterval` | 1 s | Duration | Polling for lifecycle, workflow-event and hosted DAG child and ready loops. Lowering this trades more queries for less idle delay. |
| `OutboxPumpBatchSize` | 100 | Count | Rows per outbox request in each loop. Larger batches leave later rows waiting under lease. |
| `OutboxClaimLeaseDuration` | 5 min | Duration | Lease for each new claim on those outbox lanes. Allow time for earlier deliveries in the batch. |
| `TimerSweepInterval` | 1 s | Duration | Polling for due timers. A shorter interval can reduce detection delay without changing due dates. |
| `TimerSweepBatchSize` | 100 | Count | Rows per fenced timer read. Small batches can increase lag during bursts. |
| `TimerClaimLeaseDuration` | 5 min | Duration | Lease for each new timer attempt. Account for the full batch. |
| `OperationalSweepInterval` | 1 min | Duration | Operational statistics and scoped reservation recovery. A longer interval delays maintenance. |
| `StuckDetectionThreshold` | 5 min | Duration | Inactivity threshold for hosted observations and diagnostics. Short thresholds can flag healthy long-running work. |
| `TransientFailureBackoff` | 1 s | Duration | Cancellable delay after a failed guarded service cycle, including hosted DAG loops. Stored retry dates remain in force. |

#### Renewals submitted in a batch

Each renewal has its own due time. If submitting 10,000 renewals takes
longer than the first delay, a worker can charge the first account while
the producer is still submitting the rest. If the whole batch must be
ready first, persist a batch-ready decision and require it before charging.
A longer delay cannot guarantee that ordering.

When all workers are offline, pending timers can become due together.
Limit concurrency and starts on the payment step to control the catch-up
burst. A worker can also die after the provider accepts a charge and
before Orca records the result. Reuse a stable payment key such as
`(subscription_id, billing_period)` across retries and replacements.
If the provider cannot deduplicate requests, reconcile an uncertain
outcome before resubmitting. For a local ledger, insert a unique receipt
and apply the charge in the same transaction only for a new receipt.

### Keep the other controls separate

| Control | Required value or default | Scope |
| --- | --- | --- |
| `StructuredExecution.MaxConcurrentExecutionPathsPerInstance` | Required positive integer | Runnable paths inside one workflow, including branches and items. A lower authored `ForEach` limit still applies. |
| `StructuredExecution.StepThrottles` | Required list, possibly empty | One positive host-wide limit per exact named step type with `StepExecutionThrottle.For<TStep>`. |
| `ResourcePools.PartitionId` and `ResourcePools.Pools` | Required partition and list, possibly empty | Each distinct pool needs positive capacity and a positive `ReviewAfter`. Review does not free a protected ticket. |
| `WorkflowEventFailureLimit` | 5, Count | Retryable failures per external workflow publication generation. New publications store this value. Existing ones keep their original limit. |
| `DagHostOptions.MaxConcurrentNodes` | Required positive integer when enabling the DAG role | Started nonterminal child nodes per DAG run. |

## Diagnose delays

Compare workers on the same workload. Enable `orca.worker.pending` and
`orca.worker.oldest_age` and inspect their `lane` and `reason` tags. The
[backlog observer](../../src/OrcaCore.Durable.Hosting/Services/WorkerBacklogDiagnostics.cs)
samples at most once every 15 seconds. `local-capability` describes what this
worker cannot serve. Check a compatible peer before inferring a fleet-wide
problem.

| Observation | Check first | Change to test |
| --- | --- | --- |
| Many claims per completion for repeated keys | Confirm the resolved store supports grouping. Compare distinct IDs, keys, releases and claims. | Raise K only with headroom in E and B. Track database time and entry delay for less frequent keys. |
| Eligible backlog grows with idle workers | Check locked rows, B, the caller allowance and competing recovery work. | Increase the limiting batch first. Compare distinct instances per read and p95 entry delay. |
| Repeated budget exhaustion without progress | Measure provider time through first admission. A retryable wake survives a no-progress yield. | Increase the segment budget or use another eligible worker. Reduce provider latency if the shared cap binds. |
| Late acknowledgements or repeated deliveries | Compare claim-to-settlement time against each lane's lease. | Reduce E or the relevant batch, or increase the lease. Check recovery time after worker loss. |
| A stuck warning appears on one host | Check warning 1501 for the threshold in milliseconds and compare activity times. | Adjust the threshold to the workload. Verify heartbeat, deadlines and outstanding protected work independently. |

Built-in stores calculate hosted statistics against each host's threshold.
Explicit observations keep their own threshold. An operational-store decorator
that exposes only `IWorkflowOperationalStore` can hide scoped observation support.
Its fallback reads retained flags, so a shorter threshold on another host can
affect the count. A stuck observation alone grants no authority to stop work
or release resources.

Compare CPU and allocations separately from SQL calls, lock waits and throughput.
The [grouping measurements](../../openspec/changes/bound-durable-continuation-grouping/artifacts/performance.md)
show why fewer claims on one workload cannot predict every workload.

## Upgrade and roll back

1. **Use one OrcaCore build per store.** Multiple hosts can run that build.
   Each host may serve different workflow definitions and contract versions.
   Keep the versions and bindings needed by open instances, waits and deliveries
   available to a compatible worker. Use matching engine, hosting and
   provider packages on every host.
2. **Change one setting at a time.** For a conservative single-record trial
   use W = 8, K = 1, E = 0, B = 8. Compare age, timer lag, claim rate, retry
   counts, shutdown duration and database costs against the same load. Keep
   external handlers idempotent. Existing claims keep their original expiry.
3. **Roll back settings** by restoring the prior typed values and restarting
   the same build. Existing leases, retry dates, quarantines and delivery
   attempts keep their recorded values. A policy change needs no schema
   migration, manual acknowledgement or replay of business events.

### Switch worker builds

Stop ingress and drain the old deployment. Application shutdown or pump stop
closes admission. The first signal starts one clock. The default drain allows
25 seconds before cancellation and up to four more for conditional cleanup.
An earlier host cutoff can leave claims awaiting expiry. **Fence every old
writer**, including callbacks, repair tools and background services. Confirm
they cannot reconnect before enabling the replacement. Protocol checks alone
cannot distinguish all builds.

Preserve the original store and a verified backup. Reconcile pending effects,
claims, resource tickets and recovery work. Check the provider and format
requirements, including the [PostgreSQL schema cutover](durable.md#cut-over-to-the-new-postgresql-schema)
and [protected work requirements](protected-execution.md). Never point the
new deployment at unsupported storage. If the format must change, finish work
on the original deployment or use a separately verified migration that retains
all obligations. Starting with empty storage does not recover live workflows.

**Before any rollback**, fence the replacement. Verify the predecessor's
readers, writers and wrappers against the [store compatibility rules](../specs/10-provider-model-and-extensibility.md#pr-080-catalog-and-capability-transactions).
Prove that a live continuation lease excludes competing claims for the same
workflow across **both retained records and future writes**. If that proof
is missing, keep the predecessor fenced.

Only before new admissions may you reactivate that verified predecessor
with its own isolated store. After admission, recover forward or restore a
compatible backup in isolation and reconcile later effects before resuming
work. Never run older binaries against the updated store.

An older SQL Server reader claimed a sibling during another worker's live
lease when either record lacked a target. The same overlap occurred with two
old readers. The two tested PostgreSQL builds excluded those claims in six
cases. Neither result qualifies a rolling upgrade. Turning off grouping or
checking targets alone cannot establish writer safety.

[Worker contract](../specs/17-selected-mode-capability-matrix.md#174-concurrency-and-resource-lifetimes) ·
[Claim compatibility](../specs/10-provider-model-and-extensibility.md#pr-084-bounded-continuation-claims) ·
[Process-loss and older-worker evidence](../../openspec/changes/bound-durable-continuation-grouping/artifacts/scheduler-results.md)
