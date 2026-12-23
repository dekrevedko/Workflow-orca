using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlEnvelopeLimitTests
{
    [Fact]
    public async Task OversizedEnvelope_ParksAtLastCommitAndDoesNotRepeatWorkAfterRestart()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        await using var server = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await server.StartAsync(ct);
        await using (var schema = new PostgreSqlWorkflowStore(server.GetConnectionString()))
            await schema.InitializeAsync(ct);

        // First rejected ASCII lengths at the five 4 MiB boundaries, in definition order.
        int[] sizes = [3144608, 3144677, 3144608, 3144773, 3144572];
        var approved = WorkflowOutcomeName.Create("approved");
        static string Text(int n) => new('x', n);
        static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
        var admission = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(Text).Then<Pass>().End(approved).Build();
        var completion = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(Number).Then<Grow>().End(approved).Build();
        var second = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(Number).Then<Grow>().Then<Pass>().End(approved).Build();
        var end = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(Text).End(approved).Build();
        var output = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).End(s => Text(s.Value), approved).Build();
        var grow = new Grow();
        var pass = new Pass();
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton(grow).AddSingleton(pass).AddSingleton<IMessageDispatcher, Lifecycle>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(server.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("limits"), Pools = [] }
            }).AddWorkflow(admission).AddWorkflow(completion).AddWorkflow(second).AddWorkflow(end).AddWorkflow(output);
            return builder.Build();
        }

        var ids = new List<InstanceId>();
        var checkpoints = new List<byte[]?>();
        foreach (var restart in new[] { false, true })
        {
            using var worker = Worker();
            var registry = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            var store = worker.Services.GetRequiredService<IWorkflowEventStore>();
            var keys = worker.Services.GetRequiredService<IWorkflowStartIdempotencyStore>();
            var handles = new[] { registry.GetRequiredHandle(admission.Reference), registry.GetRequiredHandle(completion.Reference),
                registry.GetRequiredHandle(second.Reference), registry.GetRequiredHandle(end.Reference) };
            var typed = registry.GetRequiredHandle(output.Reference);
            // First host only drives foreground starts. The replacement runs hosted pumps.
            if (restart) await worker.StartAsync(ct);
            for (var i = 0; i < sizes.Length; i++)
            {
                var key = StartIdempotencyKey.Create($"oversize-{i}");
                WorkflowInstanceHandle instance = i < handles.Length
                    ? (await handles[i].StartOrGetAsync(sizes[i], key, ct)).GetHandleOrThrow()
                    : (await typed.StartOrGetAsync(sizes[i], key, ct)).GetHandleOrThrow();
                var id = instance.InstanceId;
                Assert.Equal(id, (await keys.GetStartedAsync(key.Value, ct)).Value.InstanceId);
                var snapshot = await instance.GetSnapshotAsync(ct);
                Assert.Equal(WorkflowInstanceStatus.Waiting, snapshot.Status);
                Assert.Null(snapshot.Failure);
                var projections = worker.Services.GetRequiredService<IWorkflowProjectionStore>();
                Assert.StartsWith("SFE-LIMIT-010:", (await projections.GetAsync(id, ct)).Value.ErrorSummary, StringComparison.Ordinal);
                Assert.Null(snapshot.Outcome);
                var checkpoint = await store.LoadCheckpointAsync(id, ct);
                Assert.Equal(i is 1 or 2, checkpoint.HasValue);
                var events = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, ct);
                var parked = Assert.Single(events.OfType<WorkflowParkedEvent>());
                Assert.Equal(1, parked.FailedAttemptCount);
                Assert.Equal(checkpoint.HasValue ? checkpoint.Value.StreamVersion : (StreamVersion?)null, parked.PositionStreamVersion);
                Assert.Empty(events.OfType<WorkflowContinuationAttemptFailedEvent>());
                if (!restart)
                {
                    ids.Add(id);
                    checkpoints.Add(checkpoint.HasValue ? checkpoint.Value.Payload : null);
                    continue;
                }
                Assert.Equal(ids[i], id);
                if (checkpoint.HasValue) Assert.Equal(checkpoints[i], checkpoint.Value.Payload);
                if (i < handles.Length)
                    Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle>.Conflict>(
                        await handles[i].StartOrGetAsync(1, key, ct));
                else
                    Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<string>>.Conflict>(
                        await typed.StartOrGetAsync(1, key, ct));
                await Assert.ThrowsAsync<NotSupportedException>(() => instance.WaitForSettlementAsync(ct).AsTask());
                Assert.Equal(WorkflowCancellationRequestStatus.Requested, await instance.RequestCancellationAsync(ct));
                // The replacement pump can own the turn that publishes the terminal event.
                snapshot = await instance.GetSnapshotAsync(ct);
                var observed = snapshot.Status;
                while (snapshot.Status == WorkflowInstanceStatus.CancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
                    snapshot = await instance.GetSnapshotAsync(ct);
                }
                Assert.Equal(WorkflowInstanceStatus.Cancelled, snapshot.Status);
                Assert.NotNull(snapshot.CompletedAt);
                TestContext.Current.TestOutputHelper?.WriteLine($"Boundary {i}: {observed} -> {snapshot.Status}");
                var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, ct);
                Assert.Single(history.OfType<WorkflowCancellationRequestedEvent>());
                Assert.Equal(WorkflowInstanceStatus.Cancelled, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
                Assert.Single(history.OfType<WorkflowParkedEvent>());
                Assert.Empty(history.OfType<WorkflowContinuationAttemptFailedEvent>());
            }
            if (restart) await worker.StopAsync(ct);
            Assert.Equal(2, grow.Calls);
            Assert.Equal(0, pass.Calls);
        }
    }

    private sealed class Grow : IStep<string>
    {
        public int Calls;
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            context.ReplaceState(new string('x', int.Parse(context.State, CultureInfo.InvariantCulture)));
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Pass : IStep<string>
    {
        public int Calls;
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
