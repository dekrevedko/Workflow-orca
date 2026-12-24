using AwesomeAssertions;
using System.Reflection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Facade;

public sealed class DurableWorkflowFacadeTests
{
    [Fact]
    [Trait("AC", "AC-636")]
    public async Task Settlement_IsUnsupportedBeforeAnyProviderAccess_WithTokenFirstPrecedence()
    {
        var store = new InMemoryWorkflowProvider();
        var eventStore = DispatchProxy.Create<AllProviderPorts, ProviderProbe>();
        var probes = new[] { (ProviderProbe)(object)eventStore };
        foreach (var probe in probes) probe.Target = store;
        var notifications = new DurableFacadeNotificationHub();
        var processor = new DurableCommandProcessor(eventStore, runtimeObserver: notifications);
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: eventStore);
        var registry = new DurableWorkflowDefinitionRegistry(runtime, eventStore, eventStore, processor, notifications, TimeProvider.System);
        var definition = registry.Register(Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value)).End(state => state.Value.Value).Build()).GetHandleOrThrow();
        WorkflowInstanceHandle instance = (await definition.StartOrGetAsync(new Input(1), StartIdempotencyKey.Create("unsupported-settlement"), TestContext.Current.CancellationToken)).GetHandleOrThrow();
        foreach (var probe in probes) { probe.Calls = 0; probe.Armed = true; }
        await Assert.ThrowsAsync<NotSupportedException>(async () => await instance.WaitForSettlementAsync(TestContext.Current.CancellationToken));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await instance.WaitForSettlementAsync(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await instance.WaitForTerminalAsync(cancelled.Token));
        probes.Should().OnlyContain(probe => probe.Calls == 0);
        foreach (var probe in probes) { probe.Armed = false; probe.ObservationOnly = true; }
        var terminal = await instance.WaitForTerminalAsync(TestContext.Current.CancellationToken);
        Assert.Equal(WorkflowInstanceStatus.Completed, terminal.Status);
        Assert.Equal(instance.InstanceId, terminal.InstanceId);
        Assert.All(probes, probe => Assert.Equal(1, probe.ObservationProjections));
    }

    public interface AllProviderPorts : IWorkflowEventStore, IWorkflowProjectionStore, IWorkflowStartIdempotencyStore, IWorkflowInboxStore, IWorkflowOutboxStore;

    public class ProviderProbe : DispatchProxy
    {
        internal object Target { get; set; } = null!;
        internal int Calls { get; set; }
        internal bool Armed { get; set; }
        internal bool ObservationOnly { get; set; }
        internal int ObservationProjections { get; private set; }
        internal Func<Task<Option<CheckpointWrite>>, Task<Option<CheckpointWrite>>>? CheckpointRead { get; set; }
        internal int CheckpointCalls { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls++;
            if (Armed) throw new InvalidOperationException("Settlement accessed a provider.");
            if (ObservationOnly)
            {
                // A successful typed workflow needs no checkpoint, output, claim or write.
                if (targetMethod!.Name == nameof(IWorkflowProjectionStore.GetAsync)) ObservationProjections++;
                else Assert.Equal(nameof(IWorkflowEventStore.LoadTailAsync), targetMethod.Name);
            }
            var result = targetMethod!.Invoke(Target, args);
            if (targetMethod.Name == nameof(IWorkflowEventStore.LoadCheckpointAsync))
            {
                CheckpointCalls++;
                if (CheckpointRead is { } read) return read((Task<Option<CheckpointWrite>>)result!);
            }
            return result;
        }
    }
    [Fact]
    [Trait("AC", "AC-502")]
    public async Task MissingCheckpointReadIsNotRetriedAcrossFirstCommit()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkflowProvider();
        var ports = DispatchProxy.Create<AllProviderPorts, ProviderProbe>();
        var probe = (ProviderProbe)(object)ports;
        probe.Target = store;
        var notifications = new DurableFacadeNotificationHub();
        var processor = new DurableCommandProcessor(ports, runtimeObserver: notifications);
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: ports);
        var registry = new DurableWorkflowDefinitionRegistry(runtime, ports, ports, processor, notifications, TimeProvider.System);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value))
            .Wait(WorkflowEventContract.Create(EventName.Create("resume"), EventContractVersion.Initial),
                _ => CorrelationId.Create("state-query"))
            .End().Build();
        var handle = registry.Register(definition).GetHandleOrThrow();
        var input = DurableStartInput.Capture(new Input(17));
        var start = await new DurableStartService(processor).StartOrGetAsync(
            new StartOrGetRequest("state-query", definition.DefinitionId, definition.DefinitionVersion,
                definition.DefinitionFingerprint.Value, input.Fingerprint.Value, input.Payload, DateTimeOffset.UtcNow), token);
        var instance = await handle.GetInstanceAsync(start.InstanceId!, token);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.CheckpointRead = async pending =>
        {
            var result = await pending;
            Assert.False(result.HasValue);
            captured.TrySetResult();
            await release.Task.WaitAsync(token);
            return result;
        };
        probe.CheckpointCalls = 0;
        probe.Calls = 0;
        var query = instance.GetStateAsync<State>(token).AsTask();
        try
        {
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            // Drive with the unwrapped store so only the query is held at the captured read.
            var writerProcessor = new DurableCommandProcessor(store);
            var writer = new DurableWorkflowRuntime(writerProcessor, new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: store);
            writer.RegisterDefinition(definition);
            await writer.DriveAsync(start.InstanceId!, DurableDriveMode.Required, token);
            Assert.True((await store.LoadCheckpointAsync(start.InstanceId!, token)).HasValue);
            release.SetResult();
            var error = await Assert.ThrowsAsync<WorkflowStateUnavailableException>(() => query);
            Assert.Equal(instance.InstanceId, error.InstanceId);
            Assert.Equal("WF-STATE-UNAVAILABLE", error.Code);
            Assert.Equal(1, probe.CheckpointCalls);
            Assert.Equal(2, probe.Calls);
            probe.CheckpointRead = null;
            probe.Calls = 0;
            Assert.Equal(new State(17), await instance.GetStateAsync<State>(token));
            Assert.Equal(1, probe.Calls);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    [Trait("AC", "AC-502")]
    public async Task StateQueryPreservesTypePrecedenceAndReadFailures()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkflowProvider();
        var ports = DispatchProxy.Create<AllProviderPorts, ProviderProbe>();
        var probe = (ProviderProbe)(object)ports;
        probe.Target = store;
        var notifications = new DurableFacadeNotificationHub();
        var processor = new DurableCommandProcessor(ports, runtimeObserver: notifications);
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: ports);
        var registry = new DurableWorkflowDefinitionRegistry(runtime, ports, ports, processor, notifications, TimeProvider.System);
        var definition = registry.Register(Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value)).End().Build()).GetHandleOrThrow();
        var instance = (await definition.StartOrGetAsync(new Input(1), StartIdempotencyKey.Create("state-errors"), token)).GetHandleOrThrow();
        var failure = new IOException("checkpoint provider failure");
        probe.CheckpointRead = _ => Task.FromException<Option<CheckpointWrite>>(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => instance.GetStateAsync<State>(token).AsTask()));
        probe.CheckpointRead = async pending =>
        {
            var checkpoint = await pending;
            Assert.True(checkpoint.HasValue);
            return Option<CheckpointWrite>.Some(checkpoint.Value with { ContentType = "invalid/checkpoint" });
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => instance.GetStateAsync<State>(token).AsTask());

        probe.CheckpointRead = null;
        probe.Calls = 0;
        var mismatch = await Assert.ThrowsAsync<WorkflowStateTypeMismatchException>(
            () => instance.GetStateAsync<string>(token).AsTask());
        Assert.Equal(instance.InstanceId, mismatch.InstanceId);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    [Trait("AC", "AC-503")]
    public async Task Registry_StartsReopensAndReturnsCommittedTypedOutput()
    {
        var services = CreateFacade();
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value))
            .End(
                state => new Output(state.Value.Value + 1),
                WorkflowOutcomeName.Create("completed"))
            .Build();

        var handle = services.Registry.Register(definition).GetHandleOrThrow();
        var start = await handle.StartOrGetAsync(
            new Input(41),
            StartIdempotencyKey.Create("durable-facade-start"),
            TestContext.Current.CancellationToken);

        start.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle<Output>>.Accepted>()
            .Which.WasExisting.Should().BeFalse();
        (await start.WaitForOutputAsync(TestContext.Current.CancellationToken))
            .Should().Be(new Output(42));

        var instance = start.GetHandleOrThrow();
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        snapshot.Outcome.Should().Be(WorkflowOutcomeName.Create("completed"));
        (await instance.GetStateAsync<State>(TestContext.Current.CancellationToken))
            .Should().Be(new State(41));

        var reopened = await handle.GetInstanceAsync(
            instance.InstanceId,
            TestContext.Current.CancellationToken);
        (await reopened.GetOutputAsync(TestContext.Current.CancellationToken))
            .Should().BeOfType<WorkflowOutputResult<Output>.Available>()
            .Which.Output.Should().Be(new Output(42));

        var replay = await handle.StartOrGetAsync(
            new Input(41),
            StartIdempotencyKey.Create("durable-facade-start"),
            TestContext.Current.CancellationToken);
        replay.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle<Output>>.Accepted>()
            .Which.WasExisting.Should().BeTrue();
        replay.GetHandleOrThrow().InstanceId.Should().Be(instance.InstanceId);
    }

    [Fact]
    public async Task StartConflictAndModeMismatchAreClosedResults()
    {
        var services = CreateFacade();
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value))
            .End(WorkflowOutcomeName.Create("completed"))
            .Build();
        var handle = services.Registry.Register(definition).GetHandleOrThrow();
        _ = await handle.StartOrGetAsync(
            new Input(1),
            StartIdempotencyKey.Create("durable-conflict"),
            TestContext.Current.CancellationToken);

        var conflict = await handle.StartOrGetAsync(
            new Input(2),
            StartIdempotencyKey.Create("durable-conflict"),
            TestContext.Current.CancellationToken);
        conflict.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle>.Conflict>();
        var exception = () => conflict.GetHandleOrThrow();
        exception.Should().Throw<WorkflowStartIdempotencyConflictException>();

        var ephemeral = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value))
            .End(WorkflowOutcomeName.Create("completed"))
            .Build();
        services.Registry.Register(ephemeral)
            .Should().BeOfType<WorkflowRegistrationResult<EphemeralDefinitionHandle<Input>>.HostIncompatible>()
            .Which.Error.Should().BeOfType<DefinitionHostCompatibilityFailure.EngineModeMismatch>();
    }

    [Fact]
    public async Task ActiveWaitProjection_PreservesAuthoredLocationAndDeadlineAcrossHostReplacement()
    {
        var store = new InMemoryWorkflowProvider();
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Input>(input => new State(input.Value))
            .Wait(
                WorkflowEventContract.Create(EventName.Create("approval"), EventContractVersion.Initial),
                _ => CorrelationId.Create("durable-active-wait"),
                TimeSpan.FromHours(1))
            .End()
            .Build();
        var firstHost = CreateFacade(store);
        var started = await firstHost.Registry.Register(definition)
            .GetHandleOrThrow()
            .StartOrGetAsync(
                new Input(1),
                StartIdempotencyKey.Create("durable-active-wait"),
                TestContext.Current.CancellationToken);
        var first = await started.GetHandleOrThrow()
            .GetSnapshotAsync(TestContext.Current.CancellationToken);

        var replacementHost = CreateFacade(store);
        var reopened = await replacementHost.Registry.Register(definition)
            .GetHandleOrThrow()
            .GetInstanceAsync(first.InstanceId, TestContext.Current.CancellationToken);
        var recovered = await reopened.GetSnapshotAsync(TestContext.Current.CancellationToken);

        var originalWait = first.ActiveWaits.Should().ContainSingle().Which;
        var recoveredWait = recovered.ActiveWaits.Should().ContainSingle().Which;
        originalWait.AuthoredLocation.Value.Should().Be("workflow:$/n:00000001");
        originalWait.Deadline.Should().Be(originalWait.RegisteredAt.AddHours(1));
        recoveredWait.Should().BeEquivalentTo(originalWait);
    }

    private static FacadeServices CreateFacade(InMemoryWorkflowProvider? suppliedStore = null)
    {
        var store = suppliedStore ?? new InMemoryWorkflowProvider();
        var notifications = new DurableFacadeNotificationHub();
        var processor = new DurableCommandProcessor(store, runtimeObserver: notifications);
        var runtime = new DurableWorkflowRuntime(
            processor,
            new DurableDefinitionRegistry(),
            TimeProvider.System,
            projectionStore: store);
        var registry = new DurableWorkflowDefinitionRegistry(
            runtime,
            store,
            store,
            processor,
            notifications,
            TimeProvider.System);
        return new FacadeServices(registry, store);
    }

    private sealed record FacadeServices(
        DurableWorkflowDefinitionRegistry Registry,
        InMemoryWorkflowProvider Store);

    private sealed record Input(int Value);
    private sealed record State(int Value);
    private sealed record Output(int Value);
}
