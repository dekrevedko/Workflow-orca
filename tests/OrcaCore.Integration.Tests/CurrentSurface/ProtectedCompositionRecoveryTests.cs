using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Integration.Tests.RealWorld;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class ProtectedCompositionRecoveryTests : IAsyncLifetime
{
    private readonly JobDatabase database = new();
    private static readonly ResourcePoolName Press = ResourcePoolName.Create("press");
    private static readonly ResourceLeaseRequest Lease =
        ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Press));
    private static readonly WorkflowEventContract Gate =
        WorkflowEventContract.Create(EventName.Create("finish-second"), EventContractVersion.Initial);
    private static readonly CorrelationId Key = CorrelationId.Create("second");

    public ValueTask InitializeAsync() => database.InitializeAsync();
    public ValueTask DisposeAsync() => database.DisposeAsync();

    private sealed class Probe : IStep<int>
    {
        internal TaskCompletionSource<InstanceId> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Return { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<int> Entries { get; } = new();

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Entries.Enqueue(context.State);
            if (context.State == 1)
            {
                Assert.NotNull(context.ResourceLease);
                Entered.TrySetResult(context.Execution.WorkflowInstanceId);
                await Return.Task.WaitAsync(token);
            }
            return new StepResult.Completed();
        }
    }

    [Fact]
    [Trait("AC", "AC-674")]
    public async Task ReplacementCanReturnSecondItemAndAdmitThirdWhileFirstStillOwnsItsSlot()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .ForEach<int, int, int>(_ => new[] { 1, 2, 3 }, ForEachOptions.Create(3, 2), i => i.Item,
                b => b.If(s => s.Value == 1, a => a.AcquireResources(Lease, l => l.Then<Probe>()),
                        rest => rest.If(s => s.Value == 2, second => second.Wait(Gate, _ => Key)).Then<Probe>())
                    .Return(s => s.Value))
            .WhenAll((_, results) => results.Aggregate(0, (n, item) => n * 10 + item.Result))
            .End(s => s.Value).Build();
        var original = new Probe();
        var replacement = new Probe();
        using var first = Worker(flow, original);
        using var second = Worker(flow, replacement);
        await first.StartAsync(ct);
        var starter = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var launch = Task.Run(async () => await starter.StartOrGetAsync(0, StartIdempotencyKey.Create("batch"), ct), ct);
        var id = await original.Entered.Task.WaitAsync(ct);
        await second.StartAsync(ct);
        var observer = await second.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).GetInstanceAsync(id, ct);
        await HoldRelease(original, async () =>
        {
            await launch;
            await first.StopAsync(ct);
            var before = await AwaitItems(second, id, 0, ct);
            Assert.Equal(2, before.NextAdmissionOffset);
            Assert.Single((await observer.GetSnapshotAsync(ct)).ActiveWaits);
            var ingress = second.Services.GetRequiredService<IWorkflowEventIngress>();
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(
                WorkflowInboundEvent.Create(Gate, EventId.Create("finish-b"), Key, null, DateTimeOffset.UtcNow,
                    new WorkflowEventRoute.Direct(id)), ct));
            var after = await AwaitItems(second, id, 2, ct);
            Assert.Equal(3, after.NextAdmissionOffset);
            Assert.Equal(new[] { 1, 2 }, after.Outcomes.Select(o => o.Index));
            Assert.Null((await observer.GetSnapshotAsync(ct)).CompletedAt);
            Assert.Equal(new[] { 2, 3 }, replacement.Entries.ToArray());
        }, ct);
        Assert.Equal(123, await observer.WaitForOutputAsync(ct));
        Assert.Equal(new[] { 1 }, original.Entries.ToArray());
        Assert.Equal(new[] { 2, 3 }, replacement.Entries.ToArray());
        Assert.Equal(0, (await second.Services.GetRequiredService<IDurableResourcePoolManagement>().GetAsync(Press, ct)).ReservedUnits);
        await second.StopAsync(ct);
    }

    private static async Task<DurableForEachScopeState> AwaitItems(IHost host, InstanceId id, int count, CancellationToken ct)
    {
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        while (true)
        {
            var checkpoint = (await store.LoadCheckpointAsync(id, ct)).Value;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            var intent = Assert.Single(envelope.OwnedObligations, o => o.Settlement is not null);
            var blocked = Assert.Single(envelope.Fibers, f => f.FiberId == intent.FiberId);
            Assert.Equal(DurableFiberBlockedReason.Settlement, blocked.Blocked?.Reason);
            Assert.DoesNotContain(blocked.FiberId, envelope.Scheduler.RunnableFiberIds);
            var items = Assert.Single(envelope.Scopes, s => s.ForEach is not null).ForEach!;
            Assert.Equal(0, Assert.Single(items.ItemFibers, i => i.FiberId == blocked.FiberId).ItemIndex);
            if (items.Outcomes.Count == count &&
                (count > 0 || envelope.Fibers.Any(f => f.Blocked?.Reason == DurableFiberBlockedReason.Wait))) return items;
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        }
    }

    [Fact]
    public async Task DagKeepsItsOnlySlotUntilTheReleasedChildIsJoinedAndRedeliveryIsIdempotent()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var probe = new Probe();
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .If(s => s.Value == 1, a => a.AcquireResources(Lease, l => l.Then<Probe>()), b => b.Then<Probe>())
            .End(s => s.Value).Build();
        var graph = OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("one"), child.Reference).MapInput(_ => 1);
        graph.Node(DagNodeId.Create("two"), child.Reference).MapInput(_ => 2);
        using var host = Worker(child, probe, dag: true);
        await host.StartAsync(ct);
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        // Delay claims until we can compare insertion transactions. Lose the
        // first acknowledgement to force a second delivery of the same notice.
        await using var gate = await database.Data.OpenConnectionAsync(ct);
        await using var setup = new NpgsqlCommand("""
            create function delay_join() returns trigger language plpgsql as $$
            begin
                if new.state = 'Claimed' then perform pg_advisory_xact_lock(76142);
                elsif new.state = 'Dispatched' and old.dispatch_attempt = 1 then new.state := 'Pending';
                end if;
                return new;
            end $$;
            create trigger delay_join before update on orcacore_outbox for each row
                when (new.kind = 'dag-child-join-v1') execute function delay_join();
            """, gate);
        await setup.ExecuteNonQueryAsync(ct);
        await using var delay = await gate.BeginTransactionAsync(ct);
        await using var pause = new NpgsqlCommand("select pg_advisory_xact_lock(76142)", gate, delay);
        await pause.ExecuteNonQueryAsync(ct);
        var dag = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        var run = (await dag.StartOrGetAsync(0, StartIdempotencyKey.Create("dag"), ct)).GetHandleOrThrow();
        var id = await probe.Entered.Task.WaitAsync(ct);
        var instance = await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(child.Reference).GetInstanceAsync(id, ct);
        await HoldRelease(probe, async () =>
        {
            Assert.Null((await instance.GetSnapshotAsync(ct)).CompletedAt);
            await using var absent = database.Data.CreateCommand("""
                select not exists (select 1 from orcacore_events where event_type = 'WorkflowCompletedEvent')
                   and not exists (select 1 from orcacore_outbox where kind = 'dag-child-join-v1')
                """);
            Assert.True(await absent.ExecuteScalarAsync(ct) is true);
            await AssertOnlyFirstAdmitted();
        }, ct);
        Assert.Equal(1, await instance.WaitForOutputAsync(ct));
        await using var sameCommit = database.Data.CreateCommand("""
            select count(*) from orcacore_events e join orcacore_outbox o on e.stream_id = o.instance_id
            where e.event_type = 'WorkflowCompletedEvent' and o.kind = 'dag-child-join-v1'
              and e.stream_id = $1 and e.xmin = o.xmin
            """);
        sameCommit.Parameters.AddWithValue(id.Value);
        Assert.Equal(1L, (long)(await sameCommit.ExecuteScalarAsync(ct))!);
        await AssertOnlyFirstAdmitted();
        await delay.RollbackAsync(ct);
        Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(ct)).Status);
        await using var replayed = database.Data.CreateCommand("""
            select count(*) from orcacore_outbox
            where kind = 'dag-child-join-v1' and state = 'Dispatched' and dispatch_attempt >= 2
            """);
        while ((long)(await replayed.ExecuteScalarAsync(ct))! != 2)
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        var tail = await store.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), StreamVersion.Empty, ct);
        Assert.Equal(2, tail.Count(r => r.Kind == DagRunRecordKindV1.ChildJoined));
        Assert.Equal(new[] { 1, 2 }, probe.Entries.ToArray());
        await host.StopAsync(ct);

        async Task AssertOnlyFirstAdmitted()
        {
            var nodes = (await run.GetSnapshotAsync(ct)).Nodes;
            Assert.Equal(id, nodes[0].ChildInstanceId);
            Assert.Equal(DagNodeStatus.Running, nodes[0].Status);
            Assert.False(nodes[0].OutputAvailable);
            Assert.Null(nodes[1].ChildInstanceId);
            Assert.Equal(new[] { 1 }, probe.Entries.ToArray());
        }
    }

    private async Task HoldRelease(Probe probe, Func<Task> observe, CancellationToken ct)
    {
        await using var connection = await database.Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await using var hold = new NpgsqlCommand(
                "lock table orcacore_resource_governance_records in share mode", connection, transaction);
            await hold.ExecuteNonQueryAsync(ct);
            probe.Return.TrySetResult();
            await using var wait = new NpgsqlCommand("""
                select exists (select 1 from pg_locks where relation = 'orcacore_resource_governance_records'::regclass
                    and mode = 'RowExclusiveLock' and not granted)
                """, connection, transaction);
            while (await wait.ExecuteScalarAsync(ct) is not true)
                await Task.Delay(TimeSpan.FromMilliseconds(15), TimeProvider.System, ct);
            await observe();
        }
        finally
        {
            probe.Return.TrySetResult();
            await transaction.RollbackAsync(CancellationToken.None);
        }
    }

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        return budget;
    }

    private IHost Worker(DurableWorkflowDefinition<int, int> flow, Probe probe, bool dag = false)
    {
        var builder = database.Builder();
        builder.Services.AddSingleton(probe).AddOrcaCoreEventReader(Gate);
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("batch"),
                Pools = [DurableResourcePoolDefinition.Create(Press, 1, TimeSpan.FromMinutes(10))]
            }
        }).AddWorkflow(flow);
        if (dag) builder.Services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 1 });
        return builder.Build();
    }
}
