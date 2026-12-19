using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class LeaseCancellationTests
{
    [Fact]
    public async Task Issue105_CancelWaitOnlyLeaseReleasesCapacityToNextInvoice()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var pool = ResourcePoolName.Create("approval");
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool));
        var approval = WorkflowEventContract.Create(EventName.Create("approve"), EventContractVersion.Initial);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(id => id)
            .AcquireResources(request, b => b.Wait(approval, s => CorrelationId.Create($"invoice-{s.Value}")))
            .End(s => s.Value).Build();
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = ResourceGovernancePartitionId.Create("approval"),
                    Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromMinutes(5))]
                }
            }).AddWorkflow(flow);
            return builder.Build();
        }

        using var first = Worker();
        await first.StartAsync(ct);
        var firstHandle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var one = (await firstHandle.StartOrGetAsync(1, StartIdempotencyKey.Create("one"), ct)).GetHandleOrThrow();
        while ((await one.GetSnapshotAsync(ct)).ActiveWaits.Count != 1)
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        await first.StopAsync(ct);
        using var next = Worker();
        await next.StartAsync(ct);
        var handle = next.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var pools = next.Services.GetRequiredService<IDurableResourcePoolManagement>();
        Assert.Equal(1, (await pools.GetAsync(pool, ct)).ReservedUnits);
        var recovered = await handle.GetInstanceAsync(one.InstanceId, ct);
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await recovered.RequestCancellationAsync(ct));
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await recovered.GetSnapshotAsync(ct)).Status);
        Assert.Equal(0, (await pools.GetAsync(pool, ct)).ReservedUnits);
        var two = (await handle.StartOrGetAsync(2, StartIdempotencyKey.Create("two"), ct)).GetHandleOrThrow();
        while ((await two.GetSnapshotAsync(ct)).ActiveWaits.Count != 1)
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        Assert.Equal(0, (await pools.GetAsync(pool, ct)).QueuedRequestCount);
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await two.RequestCancellationAsync(ct));
        Assert.Equal(0, (await pools.GetAsync(pool, ct)).ReservedUnits);
        await next.StopAsync(ct);
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
