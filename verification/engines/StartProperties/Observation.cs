using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;

internal static class Observation
{
    // Strict Coyote cannot intercept the facade's Task.WaitAsync(CancellationToken).
    // Schedule the real hub with a model subscriber and retained callback instead.
    internal static async Task HubAsync()
    {
        using var hub = new DurableFacadeNotificationHub();
        var owner = InstanceId.Parse("716e14ee-175b-4567-9887-eba0c53b8029");
        var previous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new Arm(state => ((TaskCompletionSource)state!).TrySetResult(), previous);
        stale.Dispose();
        int hints = 0;
        hub.InstanceCommitted += id =>
        {
            if (id.Equals(owner)) { hints++; current.TrySetResult(); }
        };
        var callback = Task.Run(stale.Fire);
        var notify = Task.Run(async () => await hub.OnCommandCompletedAsync(
            new(default, owner, DurableCommandOutcome.Committed, new StreamVersion(2), 1, true, false, null, null), default));
        await callback;
        if (current.Task.IsCompleted && hints == 0) throw new InvalidDataException("Stale wake");
        await notify;
        if (!current.Task.IsCompleted || hints != 1 || !previous.Task.IsCompleted)
            throw new InvalidDataException("Missing hint or callback");
    }

    internal static async Task RunAsync(int rounds)
    {
        using var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var projections = services.GetRequiredService<IWorkflowProjectionStore>();
        var clock = new ManualClock();
        using var hub = new DurableFacadeNotificationHub();
        var processor = new DurableCommandProcessor(store, runtimeObserver: hub);
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(services), clock,
            projectionStore: projections);
        var registry = new DurableWorkflowDefinitionRegistry(runtime, projections, store, processor, hub, clock);
        var contract = WorkflowEventContract.Create(EventName.Create("release"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("observation");
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Wait(contract, _ => correlation).End(x => x.Value + 1).Build();
        var handle = registry.Register(definition).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(41, StartIdempotencyKey.Create("observer"))).GetHandleOrThrow();
        var waiting = instance.WaitForOutputAsync().AsTask();
        var previous = await clock.TakeAsync();
        for (int i = 0; i < rounds; i++)
        {
            previous.Fire();
            var next = await clock.TakeAsync();
            if (!previous.Disposed) throw new InvalidDataException("Old arm is still active");
            previous.Fire();
            if (next.Signal.Task.IsCompleted) throw new InvalidDataException("Stale arm woke a later round");
            previous = next;
        }
        var ingress = new DurableWorkflowEventIngressCore(runtime, projections,
            services.GetRequiredService<IWorkflowInboxStore>(), driveAfterAcceptance: true);
        var input = WorkflowInboundEvent.Create(contract, EventId.Create("done"), correlation,
            null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId));
        var accepted = await ingress.AcceptAsync(input);
        if (accepted is not WorkflowEventAcceptanceResult.Accepted || await waiting != 42 || !clock.Last!.Disposed)
            throw new InvalidDataException("Observation failed to settle");
    }

    private sealed class ManualClock : TimeProvider
    {
        private TaskCompletionSource<Arm> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Arm? Last;
        internal async Task<Arm> TakeAsync()
        {
            var item = await ready.Task;
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return item;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            var arm = new Arm(callback, (TaskCompletionSource)state!);
            Last = arm;
            ready.TrySetResult(arm);
            return arm;
        }
    }

    internal sealed class Arm(TimerCallback callback, TaskCompletionSource signal) : ITimer
    {
        internal TaskCompletionSource Signal => signal;
        internal bool Disposed { get; private set; }
        internal void Fire() => callback(signal);
        public bool Change(TimeSpan due, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
