# One admission policy with keyed .NET services

The [typed binding design review](typed-resource-binding-review.md) explores
host validation and its limits when the same step is used with different keys.

This is an application prototype for the [worker guide](../../../../docs/developers/durable-worker.md).
It uses the existing packaged API. Only the name `orders-db` crosses the workflow boundary.
The host maps that name to a distributed policy. In the same host, keyed DI maps
`(NpgsqlDataSource, "orders-db")` and `(IOrders, "orders-db")` to different services.

| Owner | Responsibility |
|---|---|
| Workflow definition | Declare `.UsingResource(key)` on each step that spends capacity. An invariant step can use `[UsesResource]` instead. |
| Orca | Park before dispatch, authorize one start per physical dispatch and release concurrency on return under the configured recovery rules. |
| Host DI | Construct the shared data source and the repository. Dispose the data source with the host. |
| Step | Receive an ordinary constructor argument. Open and dispose an individual connection inside the admitted call. |

`SaveOrder` and `CheckOrder` consume the **same** four slots and ten starts per minute
across compatible workers. Each workflow normally consumes two starts, one for each step.
Resolving the repository and its underlying data source consumes zero starts. Multiple SQL
commands within a step still share its admission. Retries need fresh authorizations.
An authorization can be charged even if execution stops before user code enters.

To approximate a transaction quota, split work into one transaction per step and account for
retries and unentered authorizations. Exact observation at command execution would need a
separate integration policy. Never acquire the same slot again in a repository. Calling
the repository directly outside Orca does not participate in this policy. Repeated
partitions can leave old bodies running, so keep the unique business key.

## ResourceService.cs

This small helper lives in the app. It checks the exact service type and key when
constructed. Finish registering each binding first. The check does not inspect later
registrations, transitive dependencies or which database a factory opens.
`ValidateScopes` helps detect indirect scoped dependencies at resolution. This host
resolves steps from its root provider. For a scoped repository, inject a scope factory
and create and dispose the scope within the step. Use a data source or connection factory
for disposable connections. Do not share a live connection across steps.

```csharp
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;

public sealed class ResourceService<T> where T : class
{
    public ExecutionResourceName Name { get; }

    public ResourceService(IServiceCollection services, ExecutionResourceName name)
    {
        // Check registration metadata only. Never build a second service provider.
        var matches = services.Where(d => d.ServiceType == typeof(T) && d.IsKeyedService &&
            Equals(d.ServiceKey, name.Value)).ToArray();
        if (matches.Length != 1 || matches[0].Lifetime == ServiceLifetime.Scoped)
            throw new InvalidOperationException(
                $"Expected one root-resolvable {typeof(T).Name} for {name}.");
        Name = name;
    }

    public T Resolve(IServiceProvider provider) =>
        provider.GetRequiredKeyedService<T>(Name.Value);
}
```

## Run the example

Use .NET 10, Docker with Linux containers and the matching local OrcaCore phase-0
package feed from this checkout. Save the three code blocks under their heading names in
an empty directory. Restore with that feed and your usual dependency source, using a
fresh package cache if reusing the same phase-0 versions. Run `dotnet run -c Release`.
The program checks missing, duplicate and directly scoped registrations, starts a
temporary PostgreSQL database and runs two workflows with different start keys for the
same order. Both must read back the order. The primary key and conflict handling produce
one receipt even when both saves run.

## Probe.csproj

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="OrcaCore.Durable.Hosting" Version="0.0.0-phase0" />
    <PackageReference Include="OrcaCore.Providers.PostgreSql" Version="0.0.0-phase0" />
    <PackageReference Include="Testcontainers.PostgreSql" Version="4.12.0" />
    <PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.9" />
    <PackageReference Include="Npgsql" Version="10.0.3" />
  </ItemGroup>
</Project>
```

## Program.cs

```csharp
using Microsoft.Extensions.Hosting;
using OrcaCore.Providers.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore;
using OrcaCore.Hosting;
using Testcontainers.PostgreSql;

await using var pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
await pg.StartAsync();
var ordersConnectionString = pg.GetConnectionString();
await using var admin = NpgsqlDataSource.Create(ordersConnectionString);
await using (var setup = admin.CreateCommand("create schema workflows; create table posted_orders(order_id uuid primary key)"))
    await setup.ExecuteNonQueryAsync();

var key = ExecutionResourceName.Create("orders-db");
VerifyInvalidRegistrations(key);

var definition = Workflow.Durable<Guid>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<Guid>(id => id)
    .Then<SaveOrder>().UsingResource(key)
    .Then<CheckOrder>().UsingResource(key)
    .End().Build();

using var host = new HostBuilder()
    .UseDefaultServiceProvider(opts => opts.ValidateScopes = true)
    .ConfigureServices((_, services) =>
    {
        services.AddOrcaCorePostgreSqlDurableProvider(new(ordersConnectionString, "workflows"));

        services.AddKeyedSingleton<NpgsqlDataSource>(key.Value, (_, _) => NpgsqlDataSource.Create(ordersConnectionString));
        var database = new ResourceService<NpgsqlDataSource>(services, key);
        services.AddKeyedTransient<IOrders>(key.Value, (sp, _) => new Orders(database.Resolve(sp)));
        var orders = new ResourceService<IOrders>(services, key);

        services.AddTransient(sp => new SaveOrder(database.Resolve(sp)));
        services.AddTransient(sp => new CheckOrder(orders.Resolve(sp)));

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
                c.For(orders.Name).Distributed().MaxConcurrent(4).MaxStarts(10, TimeSpan.FromMinutes(1)))
        }).AddWorkflow(definition);
    }).Build();

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
await host.StartAsync(limit.Token);
var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
    .GetRequiredHandle(definition.Reference);
var order = Guid.NewGuid();
foreach (var startKey in new[] { "submit", "replay" })
{
    var run = (await handle.StartOrGetAsync(order, StartIdempotencyKey.Create(startKey), limit.Token))
        .GetHandleOrThrow();
    while ((await run.GetSnapshotAsync(limit.Token)).Status != WorkflowInstanceStatus.Completed)
        await Task.Delay(100, limit.Token);
}
await using var check = admin.CreateCommand("select count(*) from posted_orders");
var count = await check.ExecuteScalarAsync();
if (!Equals(1L, count)) throw new Exception("Expected one posted order");
Console.WriteLine("Typed DI + repository, missing, scoped and duplicate bindings rejected. Two completed workflows, one PostgreSQL receipt.");
await host.StopAsync(limit.Token);

static void VerifyInvalidRegistrations(ExecutionResourceName key)
{
    var services = new ServiceCollection();
    services.AddKeyedSingleton<object>(key.Value, new object());
    services.AddKeyedSingleton<NpgsqlDataSource>("other", (_, _) => throw new Exception("Eager resolution"));
    Reject(services);
    services.AddKeyedScoped<NpgsqlDataSource>(key.Value, (_, _) => throw new Exception("Eager resolution"));
    Reject(services);
    services.Clear();
    services.AddKeyedSingleton<NpgsqlDataSource>(key.Value, (_, _) => throw new Exception("Eager resolution"));
    services.AddKeyedSingleton<NpgsqlDataSource>(key.Value, (_, _) => throw new Exception("Eager resolution"));
    Reject(services);

    void Reject(IServiceCollection registrations)
    {
        try { _ = new ResourceService<NpgsqlDataSource>(registrations, key); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Expected invalid binding to be rejected");
    }
}

public interface IOrders { Task<bool> ContainsAsync(Guid id, CancellationToken token); }

public sealed class Orders(NpgsqlDataSource source) : IOrders
{
    public async Task<bool> ContainsAsync(Guid id, CancellationToken token)
    {
        await using var command = source.CreateCommand("select exists(select 1 from posted_orders where order_id=$1)");
        command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync(token) is true;
    }
}

public sealed class CheckOrder(IOrders repository) : IStep<Guid>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<Guid> context, CancellationToken token)
    {
        if (!await repository.ContainsAsync(context.State, token)) throw new Exception("Missing order");
        return new StepResult.Completed();
    }
}

public sealed class SaveOrder(NpgsqlDataSource source) : IStep<Guid>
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
