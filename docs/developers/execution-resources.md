# Limit access to a shared service

Suppose 10,000 workflows must save orders and invoices. Your database
can handle four concurrent writes, and the customer contract allows ten
transaction attempts in a rolling minute. Give the database a shared
name, configure both limits once, and bind only the steps that save data.

These examples target the current source packages. Follow the
[packaged examples](../../eng/qualification/ExecutionResources/README.md)
to build them from a clean local feed. Check release support before
deploying. SQL Server is experimental.

## Configure the host

```csharp
using OrcaCore;
using OrcaCore.Hosting;

const string ordersKey = "orders-db";
var orders = ExecutionResourceName.Create(ordersKey);
var limits = ExecutionResourceCatalog.Create(resources =>
    resources.For(orders).Distributed()
        .MaxConcurrent(4)
        .MaxStarts(10, TimeSpan.FromMinutes(1)));
```

Assign `limits` to `DurableEngineHostOptions.ExecutionResources` on
every worker sharing the same store and governance partition. Use
`OnThisHost()` for an independent limit on each host. Ephemeral supports
only that scope. The [complete worker registration](durable-worker.md#share-an-orders-database-across-workers)
includes the provider, host options and a keyed database client.

| Requirement | Configure after selecting scope | What to expect |
| --- | --- | --- |
| Four simultaneous invocations | `MaxConcurrent(4)` | A returning body frees one slot. |
| Ten starts across the resource | `MaxStarts(10, minute)` | Start 11 waits until the first start ages out. This alone sets no concurrency ceiling. |
| Ten starts on each of four logical lanes | `MaxConcurrent(4).MaxStartsPerLane(10, minute)` | Up to 40 starts in a rolling minute. A lane has no SQL session affinity. |
| Two slow jobs inside four slots | `MaxConcurrent(4).ForClass("slow").MaxConcurrent(2)` | Two slow plus two regular jobs can run. Four regular jobs can run when no slow jobs are active. |
| Two exports independent of four saves | Separate keys with limits two and four | Six concurrent bodies are possible. |
| Priority or changing demand | `WithPolicy` plus a built-in limit, host-local only | A custom rule can delay otherwise eligible work. |
| Remote work that can outlive the caller | A protected resource pool and `AcquireResources` | Keep the ticket until settlement has been proven. |

Here `minute` means `TimeSpan.FromMinutes(1)`. Decide whether the ten starts
apply globally or per lane. A physical database session quota needs a client
that can identify and control the session. Connections borrowed from a
pool can change between calls.

## Bind work and inject the service

Use A for a specific invocation. For a slow operation use
`.UsingResource(orders, "slow")` after declaring that workload class.

```csharp
workflow.Then<Calculate>()
        .Then<SaveOrder>().UsingResource(orders)
        .Then<Notify>();
```

Use B for a step that always needs the same service. The
[Orders consumer](../../eng/qualification/ExecutionResources/Orders/Program.cs)
uses both forms with a single repository.

```csharp
[UsesResource("orders-db")]
sealed class SaveInvoice([FromKeyedServices("orders-db")] Ledger ledger) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        ledger.PostAsync(context.State, "invoice", token);
}
```

Register the repository with `services.AddKeyedSingleton(ordersKey, ledger)`
and the named steps in .NET DI. Prefer a shared constant in real applications.
When your code supplies the singleton, your code disposes it. A repository
can own a connection pool or factory. Open a connection inside the save and
dispose it at the end of that invocation. Never share a live transaction
across workflows.

Orca checks admission before calling the step. The catalog tracks starts
and capacity. DI supplies the actual service. No step list, manual permit
request or release is needed. Identical A and B bindings debit once.
Conflicting bindings fail registration. A direct call outside the workflow
receives no automatic admission. The runtime cannot infer whether a DI
client points to the intended service.

A start is a physical dispatch. One step making five SQL calls still
consumes one start. To limit transaction attempts, perform one attempt
per dispatch and account for any retries inside the database client.
A fresh dispatch consumes a fresh start, even on the same workflow attempt.
Use a stable operation ID and make the receipt and balance change atomic.
The [bank example](../../eng/qualification/ExecutionResources/Bank/Program.cs)
demonstrates this after losing a worker in a database transaction.

## Keep long operations outside the limit

If calculation takes 20 seconds, saving takes 100 ms and notification
takes five seconds, a single bound step occupies a slot for about 25.1
seconds. With three steps the slot covers the save and its dispatch
overhead. Persist a serializable calculation result, reuse the same
business ID on retry and send the notification after the save. A
transactional outbox can couple the write and the intent to notify.

A waiting occurrence gives up its worker visit and execution path. Other
eligible paths can progress. The waiting item still belongs to its
`ForEach` window and a started child still occupies its DAG slot. Reducing
the per-instance path limit can also reduce the number of admitted items.

## Migrate a throttle or lease

1. Inventory every step type and workflow that touches the service. Include
   independently deployed workers and application-level retries.
2. Use one exact key for the shared budget. Remove the legacy throttle on
   each bound step. An exact-type throttle cannot express a shared ceiling
   for orders and invoices. Avoid acquiring the same capacity again inside
   the step.
3. Preflight the full workflow set on each worker before routing traffic.
   Preserve scope, partition, rate mode, window, class declarations and
   policy identity. Distributed workers must agree on all limits. Local
   hosts may differ in numerical capacity.
4. Use a new definition version for changed workflow behavior. Let the
   old version drain under compatible workers. During migration, account
   for the combined load from old and new budgets.
5. Keep existing protected obligations on their original protocol. Verify
   each outstanding effect before retiring its pool. An ordinary permit
   can never settle a protected ticket.

## Extend admission only when necessary

[ClaimsPriority](../../eng/qualification/ExecutionResources/Claims/Program.cs)
uses free slots, configured class demand and elapsed wait age. When an
urgent claim is waiting it defers a standard claim for at most five seconds
of age. Copy the pure rule. The separate exercise wrapper exists only to
force test schedules and failures.

Register a stable policy name, positive version and configuration digest.
The callback must be fast, pure, thread-safe and independent of the store.
Avoid locks, I/O, mutable counters, wall-clock reads and side effects.
Return a finite positive eligibility duration, delay or change mask with
a bounded review time. The host may evaluate again if the queue changes.
Exceptions defer admission and emit a diagnostic. Built-in ceilings always
apply. A Durable local decision can expire during confirmation. The host
charges a committed start once, skips late entry and rechecks eligibility
and limits for a fresh dispatch without extending the attempt deadline.

## When a licence must stay reserved

A remote renderer may continue using a GPU after a submitter dies. Give
that workflow a protected pool. Register an issuer and an
`IProtectedEffectReader` only on hosts trusted to verify the external
outcome. Match the exact dispatch correlation and occurrence. A verified
rejection or rollback must cover every effect. For accepted work, preserve
the remote incarnation and submission identity until completion is proven.

The [Render example](../../eng/qualification/ExecutionResources/Render/Program.cs)
records a durable farm decision. An unknown reply leaves the ticket
quarantined. A trusted operator can confirm stopped work after verifying
the exact terminal job. Never release based solely on a timeout, a missing
row or an unreachable worker. Follow the [operator runbook](execution-resource-operations.md)
when capacity does not return.
