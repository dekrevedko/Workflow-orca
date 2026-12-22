using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Tests.Support;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableContinuationWakeTests
{
    [Theory]
    [Trait("AC", "AC-678")]
    [InlineData("local")]
    [InlineData("held")]
    [InlineData("contended")]
    [InlineData("disabled")]
    [InlineData("lost")]
    [InlineData("wrong-worker")]
    public async Task TimerCommit_OnlyWakesEligibleDiscovery_AndPollingAloneIsSufficient(string delivery)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var clock = new FakeTimeProvider();
        using var store = new DurableTestStore(clock);
        var wake = new DurableContinuationWake();
        var step = new Entry();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Delay(TimeSpan.FromSeconds(1)).Then<Entry>().End().Build();

        (DurableWorkflowRuntime, DurableCommandProcessor, DurableContinuationPump) Host(bool eligible)
        {
            var registry = new DurableDefinitionRegistry(services)
            {
                Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
            };
            var commands = new DurableCommandRuntime(store.Events)
            {
                ContinuationWake = delivery == "disabled" ? null : wake
            };
            var processor = new DurableCommandProcessor(commands) { Definitions = registry, DeadlineClock = TimeProvider.System };
            var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: store);
            if (eligible) runtime.RegisterDefinition(flow);
            else runtime.RegisterDefinition(Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(value => value).End().Build());
            return (runtime, processor, new DurableContinuationPump(store, runtime, processor, clock, maxDegreeOfParallelism: 1));
        }

        var (owner, processor, pump) = Host(true);
        var id = (await owner.StartOrGetAsync<int, int>("wake", flow.DefinitionId,
            flow.DefinitionVersion, 1, token)).InstanceId;
        var stream = new WorkflowStreamId(id);
        var timer = Assert.Single((await store.LoadTailAsync(stream, StreamVersion.Empty, token))
            .OfType<WorkflowTimerScheduledEvent>());
        var fire = new FireTimerCommand
        {
            CommandId = CommandId.New(), InstanceId = id, TimerId = timer.TimerId, RequestedAt = timer.FireAt
        };
        Assert.Equal(DurableCommandOutcome.Conflict, (await processor.ProcessAsync(fire, token)).Outcome);
        Assert.False(wake.TryConsume());

        var interval = TimeSpan.FromSeconds(10);
        // Drain start deliveries before enabling refill. A free permit alone
        // does not prove the previous completion's rescan has run yet.
        var startRequest = new OutboxClaimRequest(8, clock.GetUtcNow(), TimeSpan.FromMinutes(1));
        while (await pump.PumpOnceAsync(startRequest, token) > 0) { }
        using var stop = new CancellationTokenSource();
        var scheduler = pump.RunSchedulerAsync(8, TimeSpan.FromMinutes(5), interval, TimeSpan.FromMinutes(1),
            delivery == "local" ? wake : null, null, action => action(), e => throw e, stop.Token, token);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Task<DurableCommandResult> FireAsync() =>
                processor.ProcessAsync(fire with { CommandId = CommandId.New() }, token);

            if (delivery == "held")
            {
                // A nested command commits under an existing owner. Even a fast reader
                // must not receive the hint while that owner still holds authority.
                await using var held = await DurableInstanceOwner.TryTakeAsync(
                    processor.Runtime, id, InstanceControl.None, token);
                Assert.NotNull(held);
                var fired = await DurableInstanceOwner.WithinAsync(held, FireAsync);
                Assert.Equal(DurableCommandOutcome.Committed, fired.Outcome);
                Assert.False(wake.TryConsume());
            }
            else
            {
                Assert.Equal(DurableCommandOutcome.Committed, (await FireAsync()).Outcome);
            }
            Assert.Single((await store.LoadTailAsync(stream, StreamVersion.Empty, token)).OfType<WorkflowTimerFiredEvent>());
            if (delivery != "local")
            {
                Assert.Equal(delivery != "disabled", wake.TryConsume());
                Assert.False(wake.TryConsume());
                if (delivery == "contended")
                {
                    // Another eligible owner may win even after a correct release.
                    // The normal poll must recover the original reminder.
                    await using var competitor = await DurableInstanceOwner.TryTakeAsync(
                        processor.Runtime, id, InstanceControl.None, token);
                    Assert.NotNull(competitor);
                    Assert.Equal(0, await pump.PumpOnceAsync(startRequest, token));
                }
                if (delivery == "wrong-worker")
                {
                    var (_, _, wrong) = Host(false);
                    Assert.Equal(0, await wrong.PumpOnceAsync(
                        new OutboxClaimRequest(8, clock.GetUtcNow(), TimeSpan.FromMinutes(1)), token));
                }
                Assert.Equal(0, step.Entries);
                clock.Advance(interval);
            }
            await step.Entered.Task.WaitAsync(token);
            if (delivery == "local") Assert.Equal(timer.FireAt, clock.GetUtcNow());
            for (var i = 0; i < 10_000; i++) wake.Signal();
            clock.Advance(interval);
            step.Release.TrySetResult();
            while ((await store.GetAsync(id, token)).Value.Status != WorkflowInstanceStatus.Completed)
                await Task.Delay(TimeSpan.FromMilliseconds(1), TimeProvider.System, token);
        }
        finally
        {
            step.Release.TrySetResult();
            await stop.CancelAsync();
            await scheduler.WaitAsync(token);
        }

        wake.TryConsume();
        Assert.Equal(DurableCommandOutcome.NoOp,
            (await processor.ProcessAsync(fire with { CommandId = CommandId.New() }, token)).Outcome);
        Assert.False(wake.TryConsume());
        Assert.Equal(1, step.Entries);
        Assert.Single((await store.LoadTailAsync(stream, StreamVersion.Empty, token)).OfType<WorkflowStepCompletedEvent>(),
            e => e.StepPath == "root/2");
        Assert.Equal(1, pump.AvailableWorkers);
    }

    [Fact]
    public async Task WaitingReaderAndPulseFloodRetainOneRescan()
    {
        var token = TestContext.Current.CancellationToken;
        var wake = new DurableContinuationWake();
        var pending = wake.WaitAsync(token);
        for (var i = 0; i < 10_000; i++) wake.Signal();
        await pending.WaitAsync(token);
        Assert.True(wake.TryConsume());
        Assert.False(wake.TryConsume());
    }

    private sealed class Entry : IStep<int>
    {
        internal int Entries;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Entries);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new StepResult.Completed();
        }
    }
}
