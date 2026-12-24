using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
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
        await CancelAndCheckReleaseAsync(recovered);
        var two = (await handle.StartOrGetAsync(2, StartIdempotencyKey.Create("two"), ct)).GetHandleOrThrow();
        while ((await two.GetSnapshotAsync(ct)).ActiveWaits.Count != 1)
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        Assert.Equal(0, (await pools.GetAsync(pool, ct)).QueuedRequestCount);
        await CancelAndCheckReleaseAsync(two);
        await next.StopAsync(ct);

        async Task CancelAndCheckReleaseAsync(WorkflowInstanceHandle<int> invoice)
        {
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await invoice.RequestCancellationAsync(ct));
            // Another owner can finish the committed close intent. Check capacity
            // as soon as we observe cancellation, with no separate grace period.
            var terminal = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(
                async () => await invoice.WaitForOutputAsync(ct));
            Assert.Equal(WorkflowInstanceStatus.Cancelled, terminal.Status);
            Assert.Equal(0, (await pools.GetAsync(pool, ct)).ReservedUnits);
            var snapshot = await invoice.GetSnapshotAsync(ct);
            Assert.Equal(WorkflowInstanceStatus.Cancelled, snapshot.Status);
            Assert.Empty(snapshot.ActiveWaits);
        }
    }

    [Fact]
    public async Task Issue133_DeadlineCannotPublishUntilTheEntireQueuedDemandIsCancelled()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var press = ResourcePoolName.Create("press");
        var crane = ResourcePoolName.Create("crane");
        var request = ResourceLeaseRequest.Create(
            ResourceLeaseRequirement.Require(press, 2), ResourceLeaseRequirement.Require(crane));
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .CompleteWithin(TimeSpan.FromSeconds(5))
            .AcquireResources(request, b => b.Delay(TimeSpan.FromMinutes(1)))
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
                    Pools = [DurableResourcePoolDefinition.Create(press, 1, TimeSpan.FromMinutes(5)),
                        DurableResourcePoolDefinition.Create(crane, 1, TimeSpan.FromMinutes(5))]
                }
            }).AddWorkflow(flow);
            return builder.Build();
        }

        using var first = Worker();
        using var peer = Worker();
        await first.StartAsync(ct);
        await peer.StartAsync(ct);
        var started = await first.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).StartOrGetAsync(42, StartIdempotencyKey.Create("queued"), ct);
        var observer = await peer.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).GetInstanceAsync(started.GetHandleOrThrow().InstanceId, ct);
        var pools = peer.Services.GetRequiredService<IDurableResourcePoolManagement>();
        var leases = peer.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        var rows = new List<DurableResourceLeaseObligationSnapshot>();
        // Start can hand off before the obligation appears. Its checkpoint can
        // also become visible before both pools record the queued request.
        while (true)
        {
            rows.Clear();
            await foreach (var row in leases.EnumerateOutstandingAsync(ct)) rows.Add(row);
            if (rows.Any(row => row.Status == DurableResourceLeaseObligationStatus.Queued) &&
                (await pools.GetAsync(press, ct)).QueuedRequestCount > 0 &&
                (await pools.GetAsync(crane, ct)).QueuedRequestCount > 0)
                break;

            var snapshot = await observer.GetSnapshotAsync(ct);
            Assert.Null(snapshot.CompletedAt);
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
        }
        var queued = Assert.Single(rows);
        Assert.Equal(observer.InstanceId, queued.InstanceId);
        Assert.Equal(DurableResourceLeaseObligationStatus.Queued, queued.Status);
        Assert.Empty(queued.Tickets);
        async Task CheckPools(int count)
        {
            foreach (var pool in new[] { press, crane })
            {
                var summary = await pools.GetAsync(pool, ct);
                Assert.Equal(count, summary.QueuedRequestCount);
                Assert.Equal(0, summary.ReservedUnits);
            }
        }
        await CheckPools(1);
        await using var sql = new NpgsqlConnection(db.GetConnectionString());
        await sql.OpenAsync(ct);
        await using (var tx = await sql.BeginTransactionAsync(ct))
        {
            await using var hold = new NpgsqlCommand("lock table orcacore_resource_governance_records in share mode", sql, tx);
            await hold.ExecuteNonQueryAsync(ct);
            await using var blocked = new NpgsqlCommand("""
                select exists (select 1 from pg_locks where relation = 'orcacore_resource_governance_records'::regclass
                    and mode = 'RowExclusiveLock' and not granted)
                """, sql, tx);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
            await CheckPools(1);
            Assert.Null((await observer.GetSnapshotAsync(ct)).CompletedAt);
            await tx.RollbackAsync(ct);
        }
        while ((await observer.GetSnapshotAsync(ct)).CompletedAt is null)
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, (await observer.GetSnapshotAsync(ct)).Status);
        await CheckPools(0);
        // A never-granted token is absent from the public lease views. The
        // checkpoint retains the exact disposition for replay.
        Assert.Null(await leases.GetAsync(queued.ProtectionToken, ct));
        var store = peer.Services.GetRequiredService<IWorkflowEventStore>();
        var checkpoint = (await store.LoadCheckpointAsync(observer.InstanceId, ct)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var closed = Assert.Single(envelope.OwnedObligations, row => row.ProtectionToken == queued.ProtectionToken.Value);
        Assert.Equal("CancelledBeforeGrant", closed.LeasePhase);
        Assert.Empty(closed.LeaseTickets);
        await foreach (var row in leases.EnumerateOutstandingAsync(ct))
            Assert.NotEqual(queued.ProtectionToken, row.ProtectionToken);
        await peer.StopAsync(ct);
        await first.StopAsync(ct);
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
