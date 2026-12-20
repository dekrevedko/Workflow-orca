using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using Projection = OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class SnapshotConsistencyTests
{
    private static readonly WorkflowEventContract<int> Transfer =
        WorkflowEventContract<int>.Create(EventName.Create("bank-transfer-v2"), new EventContractVersion(2));

    public sealed class TransferGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class Settle(TransferGate gate) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var amount = context.ResumedEvent?.GetPayload(Transfer) ?? throw new InvalidOperationException("Missing transfer.");
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(token);
            context.ReplaceState(amount);
            return new StepResult.Completed();
        }
    }

    private sealed class ProjectionReadCut(IWorkflowProjectionStore inner) : IWorkflowProjectionStore
    {
        private readonly AsyncLocal<bool> observing = new();
        private int paused;
        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkflowInstanceSnapshot> Snapshot(WorkflowInstanceHandle handle, CancellationToken token)
        {
            observing.Value = true;
            try { return await handle.GetSnapshotAsync(token); }
            finally { observing.Value = false; }
        }

        public Task ApplyAsync(IReadOnlyList<ProjectionWrite> operations, CancellationToken token) =>
            inner.ApplyAsync(operations, token);

        public async Task<Option<Projection>> GetAsync(InstanceId instance, CancellationToken token)
        {
            var captured = await inner.GetAsync(instance, token);
            if (observing.Value && Interlocked.Exchange(ref paused, 1) == 0)
            {
                Captured.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return captured;
        }

        public Task<IReadOnlyList<Projection>> FindActiveWaitsAsync(DefinitionId? definition, EventName name,
            CorrelationId correlation, CancellationToken token) =>
            inner.FindActiveWaitsAsync(definition, name, correlation, token);

        public Task<IReadOnlyList<Projection>> FindActiveWaitsAsync(DefinitionId? definition, EventName name,
            EventContractVersion version, CorrelationId correlation, CancellationToken token) =>
            inner.FindActiveWaitsAsync(definition, name, version, correlation, token);

        public Task<IReadOnlyList<Projection>> ListLeaseRecoveryCandidatesAsync(CancellationToken token) =>
            inner.ListLeaseRecoveryCandidatesAsync(token);
    }

    [Fact]
    public async Task Issue129_SnapshotAcrossPaymentMatchPreservesTheEntireWaitOrObservesRunning()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var gate = new TransferGate();
        ProjectionReadCut? cut = null;
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value)
            .Wait(Transfer, _ => CorrelationId.Create("transfer-2026"), TimeSpan.FromMinutes(10))
            .Then<Settle>()
            .End(s => s.Value).Build();
        IHost Build(bool observe)
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            var services = builder.Services;
            services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            services.AddSingleton(gate).AddTransient<Settle>();
            if (observe)
            {
                var registration = services.Single(service => service.ServiceType == typeof(IWorkflowProjectionStore));
                services.Remove(registration);
                services.AddSingleton<IWorkflowProjectionStore>(provider =>
                    cut = new ProjectionReadCut((IWorkflowProjectionStore)registration.ImplementationFactory!(provider)));
            }
            services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(definition);
            return builder.Build();
        }

        using var observer = Build(observe: true);
        using var worker = Build(observe: false);
        await observer.StartAsync(ct);
        await worker.StartAsync(ct);
        var handle = (await observer.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(definition.Reference).StartOrGetAsync(0, StartIdempotencyKey.Create("transfer-2026"), ct))
            .GetHandleOrThrow();
        // Start acceptance can precede a competing reader's wait registration.
        // Establish the actual pre-match position before cutting the read.
        var initial = await handle.GetSnapshotAsync(ct);
        while (initial.ActiveWaits.Count == 0 &&
               initial.Status is WorkflowInstanceStatus.Pending or WorkflowInstanceStatus.Running)
        {
            ct.ThrowIfCancellationRequested();
            initial = await handle.GetSnapshotAsync(ct);
        }
        var before = Assert.Single(initial.ActiveWaits);
        Assert.NotNull(before.EventContract);
        Assert.Equal(Transfer.Version, before.EventContract.Version);
        Assert.NotNull(before.Deadline);

        // Delay only this public read after its genuine PostgreSQL projection SELECT.
        // The other host commits the normal supported payment match before the checkpoint SELECT.
        var snapshot = cut!.Snapshot(handle, ct);
        await cut.Captured.Task.WaitAsync(ct);
        var ingress = worker.Services.GetRequiredService<IWorkflowEventIngress>();
        var delivery = ingress.AcceptAsync(WorkflowInboundEvent<int>.Create(Transfer, EventId.Create("transfer-confirmed"),
            CorrelationId.Create("transfer-2026"), null, TimeProvider.System.GetUtcNow(),
            new WorkflowEventRoute.Direct(handle.InstanceId), 4900), ct).AsTask();
        WorkflowInstanceSnapshot observed;
        try
        {
            await gate.Entered.Task.WaitAsync(ct);
            cut.Release.TrySetResult();
            observed = await snapshot;
        }
        finally
        {
            cut.Release.TrySetResult();
            gate.Release.TrySetResult();
        }

        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await delivery);
        Assert.Equal(4900, await handle.WaitForOutputAsync(ct));
        await observer.StopAsync(ct);
        await worker.StopAsync(ct);
        if (observed.Status == WorkflowInstanceStatus.Waiting)
        {
            var reported = Assert.Single(observed.ActiveWaits);
            Assert.Equal(before.WaitId, reported.WaitId);
            Assert.Equal(before.EventContract.Version, reported.EventContract?.Version);
            Assert.Equal(before.Deadline, reported.Deadline);
        }
        else
        {
            Assert.Equal(WorkflowInstanceStatus.Running, observed.Status);
            Assert.Empty(observed.ActiveWaits);
        }
    }
}
