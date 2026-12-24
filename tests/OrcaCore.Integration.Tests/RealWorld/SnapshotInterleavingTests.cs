using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.TestSupport;
using Projection = OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class SnapshotInterleavingTests(JobDatabase database) : IClassFixture<JobDatabase>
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
    [Trait("KnownIssue", "129")]
    public async Task SnapshotPausedAcrossPaymentMatchCannotInventVersionOrLoseAuthoredDeadline()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = budget.Token;
        var gate = new TransferGate();
        ProjectionReadCut? cut = null;
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value)
            .Wait(Transfer, _ => CorrelationId.Create("transfer-2026"), TimeSpan.FromMinutes(10))
            .Then<Settle>()
            .End(s => s.Value).Build();
        await using var observerCluster = new RecoveryWorkers<int, int>(database, definition, services =>
        {
            services.AddSingleton(gate).AddTransient<Settle>();
            var registration = services.Single(service => service.ServiceType == typeof(IWorkflowProjectionStore));
            services.Remove(registration);
            services.AddSingleton<IWorkflowProjectionStore>(provider =>
            {
                cut = new ProjectionReadCut((IWorkflowProjectionStore)registration.ImplementationFactory!(provider));
                return cut;
            });
        });
        await using var workerCluster = new RecoveryWorkers<int, int>(database, definition,
            services => services.AddSingleton(gate).AddTransient<Settle>());
        var observer = await observerCluster.AddAsync(ct);
        var worker = await workerCluster.AddAsync(ct);
        var handle = await observerCluster.StartAsync(observer, 0, "transfer-2026", ct);
        var registration = await DurableObservation.ReadUntilAsync(handle,
            snapshot => snapshot.ActiveWaits.Count > 0, ct);
        Assert.Equal(WorkflowInstanceStatus.Waiting, registration.Status);
        var before = Assert.Single(registration.ActiveWaits);
        Assert.Equal(Transfer, before.EventContract);
        Assert.NotNull(before.Deadline);

        // Delay only this public read after its genuine PostgreSQL projection SELECT.
        // The other host commits the normal supported payment match before the checkpoint SELECT.
        var snapshot = cut!.Snapshot(handle, ct);
        await cut.Captured.Task.WaitAsync(ct);
        var ingress = worker.Services.GetRequiredService<IWorkflowEventIngress>();
        var delivery = ingress.AcceptAsync(WorkflowInboundEvent<int>.Create(Transfer, EventId.Create("transfer-confirmed"),
            CorrelationId.Create("transfer-2026"), null, DateTimeOffset.UtcNow,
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
        // This definition has no other wait, delay, or resource queue. Waiting requires the original one.
        if (observed.Status == WorkflowInstanceStatus.Waiting)
            Assert.True(observed.ActiveWaits.Count == 1,
                $"Snapshot reported Waiting with {observed.ActiveWaits.Count} authored waits across its only payment match.");
        foreach (var reported in observed.ActiveWaits)
        {
            Assert.Equal(before.WaitId, reported.WaitId);
            Assert.Equal(before.EventContract, reported.EventContract);
            Assert.Equal(before.Deadline, reported.Deadline);
        }
    }
}
