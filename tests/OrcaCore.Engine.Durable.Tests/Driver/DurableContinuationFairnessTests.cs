using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableContinuationFairnessTests
{
    [Fact]
    public async Task SharedContinuationTurn_YieldsLongInstancesAndResumesEachStepOnce()
    {
        const int steps = 48;
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryWorkflowProvider();
        using var services = new ServiceCollection().AddSingleton<Increment>().BuildServiceProvider();
        var starter = new DurableWorkflowRuntime(new DurableCommandProcessor(store), new DurableDefinitionRegistry(services),
            TimeProvider.System, new DurableDriverBudget(2, TimeSpan.FromMinutes(1)));
        var chain = Workflow.Durable<LoopState>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(_ => new LoopState());
        for (var i = 0; i < steps; i++) chain = chain.Then<Increment>();
        var definition = chain.End().Build();
        starter.RegisterDefinition(definition);
        var instances = new List<InstanceId>();
        foreach (var key in new[] { "invoice-a", "invoice-b" })
        {
            var start = await starter.StartOrGetAsync<int, LoopState>(key, definition.DefinitionId,
                definition.DefinitionVersion, 0, ct);
            instances.Add(start.InstanceId);
        }

        var processor = new DurableCommandProcessor(store);
        var worker = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(services), TimeProvider.System);
        worker.RegisterDefinition(definition);
        var pump = new DurableContinuationPump(store, worker, processor);
        Task<int> Turn() => pump.PumpOnceAsync(new OutboxClaimRequest(200, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)), ct);
        async Task<int> Completions(InstanceId id) => (await store.LoadTailAsync(new WorkflowStreamId(id),
            StreamVersion.Empty, ct)).OfType<WorkflowStepCompletedEvent>().Count();

        Assert.True(await Turn() > 0);
        foreach (var id in instances)
            Assert.InRange(await Completions(id), 2, steps - 1);

        for (var i = 0; i < 16; i++)
        {
            if (await Turn() == 0) break;
        }
        foreach (var id in instances)
        {
            Assert.Equal(WorkflowInstanceStatus.Completed, (await new DurableAggregateLoader(store).LoadAsync(id, ct)).Status);
            Assert.Equal(steps, await Completions(id));
        }
    }

    public sealed class LoopState { public int Count { get; set; } }
    public sealed class Increment : IStep<LoopState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<LoopState> context, CancellationToken cancellationToken)
        {
            context.State.Count++;
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
