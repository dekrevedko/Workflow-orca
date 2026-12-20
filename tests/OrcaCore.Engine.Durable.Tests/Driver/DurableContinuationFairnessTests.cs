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
    public async Task MismatchedSignalPoisonsOnlyItsOwnClaimBeforeCheckingNotBefore()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new InMemoryWorkflowProvider();
        var registry = new DurableDefinitionRegistry { Contracts = new DurableContractBindings(store.ContractCatalog, []) };
        var processor = new DurableCommandProcessor(store.Events) { Definitions = registry };
        var runtime = new DurableWorkflowRuntime(processor, registry, TimeProvider.System);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i).End().Build();
        runtime.RegisterDefinition(definition);
        var worker = runtime.Capabilities!;
        var id = InstanceId.Parse(Guid.NewGuid().ToString());
        var other = InstanceId.Parse(Guid.NewGuid().ToString());
        var signal = new DurableContinuationSignal { InstanceId = other, OccurredAt = DateTimeOffset.UtcNow,
            NotBefore = DateTimeOffset.UtcNow.AddDays(1) };
        var row = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, signal.Serialize()) { WorkerInstanceId = id.Value };
        Assert.True((await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(id), ExpectedVersion = StreamVersion.Empty, OutboxRecords = [row],
            Activation = new WorkerActivation(worker.Definitions.Single(), worker.Executions.Single(), [])
        }, token)).IsSuccess);
        var pump = new DurableContinuationPump(store, runtime, processor);
        await pump.PumpOnceAsync(new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token);
        Assert.Equal(OutboxRecordState.Poisoned, (await store.GetStateAsync(row.OutboxRecordId, token)).Value);
        Assert.Empty(await store.LoadTailAsync(new WorkflowStreamId(other), StreamVersion.Empty, token));
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlternatingPumps_KeepProtectedDispatchWithTheAdmissionOwner(bool timed)
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryWorkflowProvider();
        var pool = new InMemoryResourcePoolStore();
        await pool.UpsertPoolAsync(new ResourcePoolDefinition("ledger", 1, LeaseDuration: null), ct);
        using var services = new ServiceCollection().AddSingleton<Increment>().BuildServiceProvider();
        var definition = Workflow.Durable<LoopState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(_ => new LoopState())
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("ledger"))),
                lease =>
                {
                    var step = lease.Then<Increment>();
                    if (timed) step.WithStepTimeout(TimeSpan.FromMinutes(1));
                }).End().Build();

        (DurableWorkflowRuntime Runtime, DurableContinuationPump Pump) Worker()
        {
            var processor = new DurableCommandProcessor(store, pool);
            var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(services),
                TimeProvider.System, new DurableDriverBudget(1, TimeSpan.FromMinutes(1)));
            runtime.RegisterDefinition(definition);
            return (runtime, new DurableContinuationPump(store, runtime, processor));
        }

        var a = Worker();
        var b = Worker();
        var start = await a.Runtime.StartOrGetAsync<int, LoopState>("invoice", definition.DefinitionId,
            definition.DefinitionVersion, 0, ct);
        var loader = new DurableAggregateLoader(store);
        for (var i = 0; i < 16 && !(await loader.LoadAsync(start.InstanceId, ct)).IsTerminal; i++)
        {
            var pump = i % 2 == 0 ? b.Pump : a.Pump;
            Assert.True(await pump.PumpOnceAsync(new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)), ct) > 0);
        }
        Assert.Equal(WorkflowInstanceStatus.Completed, (await loader.LoadAsync(start.InstanceId, ct)).Status);
        Assert.Single((await store.LoadTailAsync(new WorkflowStreamId(start.InstanceId),
            StreamVersion.Empty, ct)).OfType<WorkflowStepCompletedEvent>(), e => e.StepPath.Contains("/lease/", StringComparison.Ordinal));
        var ledger = (await pool.GetPoolAsync("ledger", ct)).Value;
        Assert.Empty(ledger.HeldTickets);
        Assert.Equal(1, ledger.AvailableCapacity);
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
