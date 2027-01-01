using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class LeaseFailureBoundaryTests
{
    private static readonly ResourcePoolName Press = ResourcePoolName.Create("press");
    private static readonly ResourcePoolName Crane = ResourcePoolName.Create("crane");
    private static readonly ResourceLeaseRequest Pair = ResourceLeaseRequest.Create(
        ResourceLeaseRequirement.Require(Press), ResourceLeaseRequirement.Require(Crane));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue127_ReviewOnOnePoolUpdatesBothDiagnosticViewsWithoutReclaimingEitherTicket(bool competingOwner)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var signal = WorkflowEventContract.Create(EventName.Create("approve"), EventContractVersion.Initial);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .AcquireResources(Pair, scope => scope.Wait(signal, _ => CorrelationId.Create("approve")))
            .End(s => s.Value).Build();
        using var first = Worker(db, flow, new Reject(), reviewPress: true);
        await first.StartAsync(ct);
        var owner = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await owner.StartOrGetAsync(1, StartIdempotencyKey.Create("owner"), ct)).GetHandleOrThrow();
        // A bounded start can hand off before the protected wait is committed.
        // Restart only once the workflow is holding the pair at the approval step.
        var snapshot = await instance.GetSnapshotAsync(ct);
        while (snapshot.ActiveWaits.Count == 0)
        {
            Assert.Null(snapshot.CompletedAt);
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
            snapshot = await instance.GetSnapshotAsync(ct);
        }
        var wait = Assert.Single(snapshot.ActiveWaits);
        Assert.Equal(signal, wait.EventContract);
        Assert.Equal(CorrelationId.Create("approve"), wait.CorrelationId);
        var prior = await SingleAsync(first, ct);
        Assert.Equal(instance.InstanceId, prior.InstanceId);
        await first.StopAsync(ct);
        await Task.Delay(TimeSpan.FromMilliseconds(400), TimeProvider.System, ct);
        var peer = competingOwner ? new StorageReservationProbe.CancellationHandoff(instance.InstanceId) : null;
        using var next = Worker(db, flow, new Reject(), reviewPress: true, handoff: peer);
        await next.StartAsync(ct);
        var diagnostics = next.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        var listed = await SingleAsync(next, ct);
        while (!listed.Tickets.Any(t => t.ReviewMarked))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
            listed = await SingleAsync(next, ct);
        }
        var targeted = await diagnostics.GetAsync(prior.ProtectionToken, ct);
        Assert.NotNull(targeted);
        foreach (var lease in new[] { listed, targeted })
        {
            Assert.Equal(prior.ProtectionToken, lease.ProtectionToken);
            Assert.Equal(prior.Tickets.Select(t => t.TicketId), lease.Tickets.Select(t => t.TicketId));
            Assert.True(Assert.Single(lease.Tickets, t => t.Pool.Equals(Press)).ReviewMarked);
            Assert.False(Assert.Single(lease.Tickets, t => t.Pool.Equals(Crane)).ReviewMarked);
            Assert.Equal(DurableResourceLeaseObligationStatus.ReviewMarked, lease.Status);
        }
        await AssertReservedAsync(next, 1, ct);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.NotConfirmable,
            await next.Services.GetRequiredService<IDurableResourceLeaseRecovery>()
                .ConfirmProtectedWorkStoppedAsync(prior.ProtectionToken, StopConfirmationId.Create("live"), ct));
        var handle = next.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var recovered = await handle.GetInstanceAsync(instance.InstanceId, ct);
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await recovered.RequestCancellationAsync(ct));
        // Requested acknowledges the command. A peer can still own the instance before cleanup.
        var terminal = recovered.WaitForTerminalAsync(ct);
        if (peer is not null)
        {
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await recovered.GetSnapshotAsync(ct)).Status);
            Assert.False(terminal.IsCompleted);
            await AssertReservedAsync(next, 1, ct);
            await peer.ReleaseAsync(next.Services, ct);
        }
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await terminal).Status);
        await AssertReservedAsync(next, 0, ct);
        await next.StopAsync(ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue128_UnverifiedRejectionRetainsBothTicketsEvenOnTheOriginalWorker(bool submitted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(db.GetConnectionString());
        var store = new ProtectedEvidenceStore(data);
        await store.InitializeAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .AcquireResources(Pair, scope => scope.Then<Reject>()).End(s => s.Value).Build();
        var reject = new Reject { IndependentSend = submitted ? store : null };
        using var first = Worker(db, flow, reject);
        await first.StartAsync(ct);
        var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var start = Task.Run(async () => await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("reject"), ct), ct);
        var id = await reject.Entered.Task.WaitAsync(ct);
        var held = await SingleAsync(first, ct);
        reject.Return.TrySetResult();
        await start;
        var instance = await handle.GetInstanceAsync(id, ct);
        WorkflowInstanceSnapshot result;
        while ((result = await instance.GetSnapshotAsync(ct)).CompletedAt is null)
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, result.Status);
        Assert.Equal("INVALID", result.Failure?.Code);
        Assert.Equal(1, reject.Entries);
        Assert.Equal((0, submitted ? 1 : 0), await store.CountsAsync(ct));
        var retained = await first.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(held.ProtectionToken, ct);
        Assert.NotNull(retained);
        Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, retained.Status);
        Assert.Equal(held.Tickets, retained.Tickets);
        await AssertReservedAsync(first, 1, ct);
        await first.StopAsync(ct);
    }

    [Fact]
    public async Task Issue128_TerminalFailureWaitsForExactPairRelease()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .AcquireResources(Pair, scope => scope.Then<Reject>()).End(s => s.Value).Build();
        await using var data = NpgsqlDataSource.Create(db.GetConnectionString());
        var source = new ProtectedEvidenceStore(data);
        await source.InitializeAsync(ct);
        var reject = new Reject { RejectionSource = source };
        using var first = Worker(db, flow, reject);
        using var peer = Worker(db, flow, reject);
        await first.StartAsync(ct);
        await peer.StartAsync(ct);
        var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var key = StartIdempotencyKey.Create("reject");
        var start = Task.Run(async () => await handle.StartOrGetAsync(1, key, ct), ct);
        var id = await reject.Entered.Task.WaitAsync(ct);
        var other = peer.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var observer = await other.GetInstanceAsync(id, ct);
        var held = await SingleAsync(peer, ct);
        await using var connection = new NpgsqlConnection(db.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            await using var hold = new NpgsqlCommand("lock table orcacore_resource_governance_records in share mode", connection, tx);
            await hold.ExecuteNonQueryAsync(ct);
            reject.Return.TrySetResult();
            await using var blocked = new NpgsqlCommand("""
                select exists (select 1 from pg_locks where relation = 'orcacore_resource_governance_records'::regclass
                    and mode = 'RowExclusiveLock' and not granted)
                """, connection, tx);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
            await AssertReservedAsync(peer, 1, ct);
            Assert.Null((await observer.GetSnapshotAsync(ct)).CompletedAt);
        }
        finally
        {
            reject.Return.TrySetResult();
            await tx.RollbackAsync(CancellationToken.None);
        }
        await start;
        var result = await observer.GetSnapshotAsync(ct);
        while (result.CompletedAt is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
            result = await observer.GetSnapshotAsync(ct);
        }
        Assert.Equal(WorkflowInstanceStatus.Failed, result.Status);
        Assert.Equal("INVALID", result.Failure?.Code);
        await AssertReservedAsync(peer, 0, ct);
        var released = await peer.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(held.ProtectionToken, ct);
        Assert.Equal(DurableResourceLeaseObligationStatus.Released, released?.Status);
        Assert.Equal((1, 0), await source.CountsAsync(ct));
        Assert.Equal(1, reject.Entries);
        await first.StopAsync(ct);
        await peer.StopAsync(ct);
    }

    [Fact]
    public async Task Issue128_ReplacementFinishesReleasedFailureWithoutReenteringStep()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .AcquireResources(Pair, scope => scope.Then<Reject>()).End(s => s.Value).Build();
        await using var data = NpgsqlDataSource.Create(db.GetConnectionString());
        var source = new ProtectedEvidenceStore(data);
        await source.InitializeAsync(ct);
        var reject = new Reject { RejectionSource = source };
        using var first = Worker(db, flow, reject);
        await first.StartAsync(ct);
        foreach (var pump in first.Services.GetServices<IHostedService>().OfType<BackgroundService>())
            await pump.StopAsync(ct);
        var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var key = StartIdempotencyKey.Create("reject");
        await using var sql = new NpgsqlConnection(db.GetConnectionString());
        await sql.OpenAsync(ct);
        await using var inject = new NpgsqlCommand("""
            create function fail_terminal() returns trigger language plpgsql as $$
            begin
                raise exception 'terminal unavailable' using errcode = '40001';
            end $$;
            create trigger fail_terminal before insert on orcacore_events for each row
                when (new.event_type = 'WorkflowStepFailedEvent') execute function fail_terminal();
            """, sql);
        await inject.ExecuteNonQueryAsync(ct);
        reject.Return.TrySetResult();
        var error = await Assert.ThrowsAsync<PostgresException>(async () => await handle.StartOrGetAsync(1, key, ct));
        Assert.Equal("40001", error.SqlState);
        var id = await reject.Entered.Task.WaitAsync(ct);
        var pending = await handle.GetInstanceAsync(id, ct);
        Assert.Null((await pending.GetSnapshotAsync(ct)).CompletedAt);
        await AssertReservedAsync(first, 0, ct);
        await first.StopAsync(ct);
        await using var restore = new NpgsqlCommand("drop trigger fail_terminal on orcacore_events", sql);
        await restore.ExecuteNonQueryAsync(ct);

        using var next = Worker(db, flow, reject);
        await next.StartAsync(ct);
        var other = next.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = await other.GetInstanceAsync(id, ct);
        while ((await instance.GetSnapshotAsync(ct)).CompletedAt is null)
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
        var result = await instance.GetSnapshotAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, result.Status);
        Assert.Equal("INVALID", result.Failure?.Code);
        Assert.Equal(1, reject.Entries);
        await AssertReservedAsync(next, 0, ct);
        await next.StopAsync(ct);
    }

    private static async Task<DurableResourceLeaseObligationSnapshot> SingleAsync(IHost host, CancellationToken ct)
    {
        var rows = new List<DurableResourceLeaseObligationSnapshot>();
        await foreach (var lease in host.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>().EnumerateOutstandingAsync(ct))
            rows.Add(lease);
        return Assert.Single(rows);
    }

    private static async Task AssertReservedAsync(IHost host, int expected, CancellationToken ct)
    {
        var pools = host.Services.GetRequiredService<IDurableResourcePoolManagement>();
        Assert.Equal(expected, (await pools.GetAsync(Press, ct)).ReservedUnits);
        Assert.Equal(expected, (await pools.GetAsync(Crane, ct)).ReservedUnits);
    }

    private static IHost Worker(PostgreSqlContainer db, DurableWorkflowDefinition<int, int> flow, Reject reject,
        bool reviewPress = false, StorageReservationProbe.CancellationHandoff? handoff = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(reject);
        reject.RejectionSource?.Register<Reject>(builder.Services);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        handoff?.Register(builder.Services);
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("warehouse"),
                Pools = [
                    DurableResourcePoolDefinition.Create(Press, 1, reviewPress ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromMinutes(10)),
                    DurableResourcePoolDefinition.Create(Crane, 1, TimeSpan.FromMinutes(10))]
            }
        }).AddWorkflow(flow);
        return builder.Build();
    }

    private sealed class Rejection() : OrcaCoreException("INVALID", "Invalid order");
    private sealed class Reject : IStep<int>
    {
        internal ProtectedEvidenceStore? IndependentSend { get; init; }
        internal ProtectedEvidenceStore? RejectionSource { get; init; }
        public TaskCompletionSource<InstanceId> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Return { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Entries;
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Entries);
            Entered.TrySetResult(context.Execution.WorkflowInstanceId);
            await Return.Task.WaitAsync(token);
            if (IndependentSend is not null) await IndependentSend.SendAsync(context.Execution.OperationId.Value, token);
            if (RejectionSource is not null) await RejectionSource.RecordAsync("Rejected", token);
            return new StepResult.Failed(new Rejection());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
