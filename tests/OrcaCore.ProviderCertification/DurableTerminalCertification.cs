using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class DurableTerminalCertification
{
    public static async Task VerifyAsync(Func<IServiceCollection> provider, Type marker, CancellationToken token)
    {
        var signal = WorkflowEventContract.Create(EventName.Create("paid"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("invoice-42");
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Prepare>().Wait(signal, _ => correlation).End().Build();

        ServiceProvider Host(int budget = 64)
        {
            var services = provider();
            services.AddLogging();
            services.AddTransient<Prepare>();
            services.AddOrcaCoreEventReader(signal);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                OperatingPolicy = new() { MaxCommandsPerSegment = budget },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("terminal"), Pools = [] }
            }).AddWorkflow(definition);
            return services.BuildServiceProvider();
        }

        DurableDefinitionHandle<int> Handle(ServiceProvider services) =>
            services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);

        // Initialize the real store. Keep background drivers off so only the designated worker can advance it.
        InstanceId firstId;
        await using (var first = Host())
        {
            await first.GetServices<IHostedService>().Single(service => service.GetType().Assembly == marker.Assembly)
                .StartAsync(token);
            var run = (await Handle(first).StartOrGetAsync(42, StartIdempotencyKey.Create("first"), token)).GetHandleOrThrow();
            firstId = run.InstanceId;
            Assert.Single((await run.GetSnapshotAsync(token)).ActiveWaits);
        }

        InstanceId duplicateId;
        await using (var creator = Host(budget: 1))
        {
            var start = await Handle(creator).StartOrGetAsync(42, StartIdempotencyKey.Create("duplicate"), token);
            var run = start.GetHandleOrThrow();
            duplicateId = run.InstanceId;
            Assert.NotEqual(firstId, duplicateId);
            Assert.Null((await run.GetSnapshotAsync(token)).CompletedAt);
        }

        await using var observer = Host();
        var firstHandle = await Handle(observer).GetInstanceAsync(firstId, token);
        var duplicateHandle = await Handle(observer).GetInstanceAsync(duplicateId, token);
        var completion = firstHandle.WaitForTerminalAsync(token).AsTask();
        var rejection = duplicateHandle.WaitForTerminalAsync(token).AsTask();
        Assert.False(completion.IsCompleted);
        Assert.False(rejection.IsCompleted);

        // The observer and worker have independent notification hubs. Only the store is shared.
        await using var worker = Host();
        var pump = worker.GetRequiredService<DurableContinuationPump>();
        await pump.PumpOnceAsync(new OutboxClaimRequest(16, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30)), token);
        var failed = await rejection;
        Assert.Equal(WorkflowInstanceStatus.Failed, failed.Status);
        Assert.Equal("WF-WAIT-AMBIGUOUS", failed.Failure?.Code);
        Assert.Equivalent(await duplicateHandle.GetSnapshotAsync(token), failed, strict: true);
        Assert.False(completion.IsCompleted);

        var message = WorkflowInboundEvent.Create(signal, EventId.Create("payment"), correlation, null,
            DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(firstId));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
            await worker.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));
        var terminal = await completion;
        Assert.Equal(WorkflowInstanceStatus.Completed, terminal.Status);
        Assert.Equal(firstId, terminal.InstanceId);
        Assert.Equivalent(await firstHandle.GetSnapshotAsync(token), terminal, strict: true);
        await using var reopened = Host();
        var recovered = await Handle(reopened).GetInstanceAsync(firstId, token);
        Assert.Equivalent(terminal, await recovered.WaitForTerminalAsync(token), strict: true);
    }

    private sealed class Prepare : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
