# Typed keyed services for A+B

**Design for review.** The [runnable application prototype](typed-resource-di.md)
uses the current packages. The host option below is a proposed extension.
Adopting it requires a separate public contract decision. It has no effect on
the current API or the [deferred operation boundary](../../add-managed-resource-integration/proposal.md).

## Decision to make

Should an execution resource optionally check that its worker also has the
keyed services the application expects? I recommend an opt-in host check.
Keep ordinary policies useful for logical limits such as CPU work. Use the
existing ordinal resource name as the string key for .NET DI. The host can
associate several service types with one policy.

| Choice | What it buys | What the developer must maintain |
|---|---|---|
| Shared constant with ordinary keyed DI | Works today with constructor injection | A missing dependency may surface only at activation |
| Application helper from the prototype | Checks the service descriptors it sees, with typed resolution | The app registers factories and orders registration carefully |
| Proposed `RequireKeyedService<T>()` | Checks dependencies during host setup without constructing them | The host lists required service types once per policy |
| Resource factory inside the catalog | Central lookup | Orca would have to define scope, disposal, error handling and provider selection |

The public extension earns its place only if early diagnostics justify the
additional declaration. Test that against the shared-constant approach before
freezing the surface.

## Proposed use

The host registers a pooled data source and a repository. Two step types share
four valid grants and ten authorized starts per rolling minute across compatible
workers. Resolving the repository can resolve the data source without spending
a second start. The same service type at another key can have its own limits.

```csharp
public static class OrdersDb
{
    public const string Key = "orders-db";
    public static readonly ExecutionResourceName Name = ExecutionResourceName.Create(Key);
}
```

```csharp
services.AddKeyedSingleton<NpgsqlDataSource>(OrdersDb.Key,
    (_, _) => NpgsqlDataSource.Create(connectionString));
services.AddKeyedTransient<IOrders>(OrdersDb.Key, (sp, _) =>
    new Orders(sp.GetRequiredKeyedService<NpgsqlDataSource>(OrdersDb.Key)));
services.AddTransient<SaveOrder>();
services.AddTransient<CheckOrder>();

// Proposed additions are the two RequireKeyedService calls.
var resources = ExecutionResourceCatalog.Create(c =>
    c.For(OrdersDb.Name)
        .RequireKeyedService<NpgsqlDataSource>()
        .RequireKeyedService<IOrders>()
        .Distributed()
        .MaxConcurrent(4)
        .MaxStarts(10, TimeSpan.FromMinutes(1)));
```

A repository-only application would require just `IOrders`. The repository
can use any private dependencies. Neither the host nor the catalog needs a
list of steps. An invariant repository step can use both existing attributes.

```csharp
[UsesResource(OrdersDb.Key)]
public sealed class CheckOrder(
    [FromKeyedServices(OrdersDb.Key)] IOrders orders) : IStep<Guid>
{
    public async ValueTask<StepResult> ExecuteAsync(
        StepContext<Guid> context, CancellationToken token)
    {
        if (!await orders.ContainsAsync(context.State, token))
            throw new InvalidOperationException("Missing order");
        return new StepResult.Completed();
    }
}
```

Alternatively a definition can use `.Then<CheckOrder>().UsingResource(OrdersDb.Name)`
and omit the step attribute. The declaration determines admission. The DI
attribute on the constructor determines the service.

## Where this link ends

* The [Durable resolver](../../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Helpers.cs)
  and [Ephemeral resolver](../../../../src/OrcaCore.Engine.Ephemeral/Execution/InMemoryExecutionStateAdapter.cs)
  request the step by its CLR type. For a named Durable step the constructor
  can run before the final physical entry check. Keep constructors free of I/O.
  Open, use and dispose each connection or transaction inside the admitted call.
* Changing `.UsingResource(ReportingDb.Name)` on a second occurrence cannot
  redirect a constructor wired to `OrdersDb.Key`. Both keys can exist, so
  checking registrations alone cannot catch this mistake. For distinct targets,
  use separate thin step types with fixed keys and share the business code.
  For different quotas on one database, use a workload class on the same key.
  Do not infer policy from constructor parameters or scan dependency graphs.
* A scoped repository requires a scope owned by the invocation. For v1 use
  an injected scope factory and dispose the scope inside the step, or bind a
  root-safe factory. Do not cache a disposable transient or a live connection
  in a catalog or step singleton. The host owns DI-managed singletons.
* A key check cannot prove the factory reaches the intended database. A
  direct repository call outside Orca bypasses admission. Within one admitted
  step the application can run multiple commands. With four grants each opening
  three parallel connections the application could open twelve connections.
  For a closer match, design one transaction and one connection per admitted step.
  Retain idempotency under replay. Use protected execution for obligations that
  require durable settlement evidence.

## Host validation contract to prototype

1. Each requirement names a closed service type and implicitly uses the resource's
   exact string value. A repeated type on the same policy is a configuration
   error. Keep the catalog immutable. Never store service instances or factories.
2. Check the completed service registrations before any worker can start.
   For the default .NET container, require one exact keyed descriptor. Reject
   missing, duplicate, wildcard-only, unkeyed-only and directly scoped bindings.
   A check at the instant the fluent call runs misses later changes.
   Test ordering both before and after engine registration. Do not build
   another service provider or invoke a factory to validate.
3. The default provider's keyed availability probe alone cannot establish lifetime
   or uniqueness. A host adapter must have reliable descriptor information to
   promise these checks. A custom container without that information should
   report unsupported validation when opted in. Keep plain policies available.
   Enable scope validation for indirect dependencies. A factory can still fail
   at first use, so readiness must describe exactly what was checked.
4. Validate only participating execution hosts before activating definitions,
   including dynamic registrations. Diagnose failures with the policy name,
   service type and reason. Keep connection strings, resolved services, type
   names and DI keys out of durable payloads and metrics. Different hosts can
   implement the same service differently. Keep the durable policy identity,
   physical dispatch, wake and recovery rules unchanged.
5. Test the combination on Durable and Ephemeral with two keys, two services
   sharing one key, a missing binding, root lifetime mistakes, registration
   order, canceled waits, constructor failure, factory failure, and replay on
   another worker. Assert zero eager factory calls, one authorization per
   admitted dispatch, zero additional charges for nested DI resolution, correct
   disposal and unchanged fingerprints. Verify a parked invocation opens no
   business connection. Include a deliberately miswired but registered target
   to document the diagnostic boundary.

A global `ExecutionResourceCatalog.Get<T>()` would need to select a host and
scope and define who disposes the returned object. Constructor injection keeps
those decisions with the application's DI provider. Actual call accounting,
dynamic resource selection and operation-level protection remain separate
design decisions.
