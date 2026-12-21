using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Serialization;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableWorkerControlTests
{
    [Theory]
    [InlineData("wait", true)]
    [InlineData("step-before-wait", false)]
    [InlineData("step-after-wait", false)]
    [InlineData("missing-proof", false)]
    [InlineData("wrong-proof", false)]
    public async Task ControlOnlyCancellation_RequiresExactWaitOnlyLeaseEvidence(string scenario, bool release)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new InMemoryWorkflowProvider();
        var pools = new InMemoryResourcePoolStore();
        await pools.UpsertPoolAsync(new ResourcePoolDefinition("database", 1, LeaseDuration: null), token);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("database")));
        var signal = WorkflowEventContract.Create(EventName.Create("approve"), EventContractVersion.Initial);
        var builder = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
        var flow = scenario switch
        {
            "step-before-wait" => builder.AcquireResources(request,
                b => b.Then<NoOpStep>().Wait(signal, _ => CorrelationId.Create("invoice"))),
            "step-after-wait" => builder.AcquireResources(request,
                b => b.Wait(signal, _ => CorrelationId.Create("invoice")).Then<NoOpStep>()),
            _ => builder.AcquireResources(request, b => b.Wait(signal, _ => CorrelationId.Create("invoice")))
        };
        var definition = flow.End().Build();
        using var services = new ServiceCollection().AddTransient<NoOpStep>().BuildServiceProvider();
        var registry = new DurableDefinitionRegistry(services)
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []),
            Partition = "default"
        };
        var processor = new DurableCommandProcessor(store.Events, pools) { Definitions = registry };
        var original = new DurableWorkflowRuntime(processor, registry, TimeProvider.System, projectionStore: store);
        original.RegisterDefinition(definition);
        var started = await original.StartOrGetAsync<string, State>("control-only", definition.DefinitionId,
            definition.DefinitionVersion, "invoice", token);
        var id = started.InstanceId;
        for (var n = 0; n < 8 && (await store.GetAsync(id, token)).Value.ActiveWaits.Count == 0; n++)
            await original.DriveAsync(id, token);
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var owner = envelope.OwnedObligations.Single(o => o.Kind == DurableOwnedObligationKind.Wait);
        if (scenario.StartsWith("step-", StringComparison.Ordinal)) owner.WaitOnlyLeaseDigest.Should().BeNull();
        else owner.WaitOnlyLeaseDigest.Should().NotBeNullOrEmpty();
        if (scenario is "missing-proof" or "wrong-proof")
        {
            var changed = envelope with
            {
                OwnedObligations = envelope.OwnedObligations.Select(o => o != owner ? o : o with
                {
                    WaitOnlyLeaseDigest = scenario == "missing-proof" ? null : "wrong"
                }).ToArray()
            };
            await using var writer = await DurableInstanceOwner.TryTakeAsync(processor.Runtime, id, InstanceControl.None, token);
            // Isolate the wait proof fault from a damaged checkpoint binding.
            var altered = checkpoint with { Payload = changed.Serialize() };
            (await store.AppendAsync(new ProviderCommitBatch
            {
                Owner = writer!.Grant, OwnerProtectedHead = ProtectedPosition.From(altered),
                StreamId = new WorkflowStreamId(id), ExpectedVersion = checkpoint.StreamVersion,
                Checkpoint = altered
            }, token)).IsSuccess.Should().BeTrue();
        }

        var empty = new DurableDefinitionRegistry
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
        };
        var control = new DurableCommandProcessor(store.Events, pools) { Definitions = empty };
        var recovery = new DurableWorkflowRuntime(control, empty, TimeProvider.System, projectionStore: store);
        recovery.Capabilities!.Executions.Should().BeEmpty();
        _ = await control.ProcessAsync(new CancelWorkflowCommand
            { CommandId = CommandId.New(), InstanceId = id, RequestedAt = DateTimeOffset.UtcNow }, token);
        await recovery.DriveAsync(id, DurableDriveMode.Required, token);
        (await store.GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        var result = DurableExecutionEnvelopeV2.Deserialize((await store.LoadCheckpointAsync(id, token)).Value.Payload);
        var lease = result.OwnedObligations.Single(o => o.Kind == DurableOwnedObligationKind.Resource);
        lease.LeasePhase.Should().Be(release ? nameof(DurableLeaseObligationPhase.Released)
            : nameof(DurableLeaseObligationPhase.Quarantined));
        (await pools.GetPoolAsync("database", token)).Value.AvailableCapacity.Should().Be(release ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ControlOnlyDiscovery_RecoversDeadOwnerAndElectsDeadlineBeforeCancellation(bool expire)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new StoreClock();
        using var store = new InMemoryWorkflowProvider(clock);
        var registry = new DurableDefinitionRegistry
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
        };
        var original = new DurableWorkflowRuntime(
            new DurableCommandProcessor(store.Events) { Definitions = registry }, registry, clock, projectionStore: store);
        var signal = WorkflowEventContract.Create(EventName.Create("approve"), EventContractVersion.Initial);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .CompleteWithin(TimeSpan.FromMinutes(1))
            .Wait(signal, _ => CorrelationId.Create("control-only")).End().Build();
        original.RegisterDefinition(definition);
        var instance = await original.StartOrGetAsync<int, int>("control-crash", definition.DefinitionId,
            definition.DefinitionVersion, 42, token);
        var id = instance.InstanceId;
        (await store.GetAsync(id, token)).Value.ActiveWaits.Should().ContainSingle();

        // A remote operator registered cancellation and died before publishing its fact.
        var authority = (IInstanceAuthorityStore)store.Events;
        var lost = await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
            row.Take(Guid.NewGuid(), "default", now, InstanceControl.Cancellation), token);
        lost.Should().NotBeNull();
        var empty = new DurableDefinitionRegistry
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
        };
        var control = new DurableCommandProcessor(store.Events) { Definitions = empty };
        var recovery = new DurableWorkflowRuntime(control, empty, clock, projectionStore: store);
        var discovery = (IWorkerRecoverySelection)store.Events;
        clock.Advance(TimeSpan.FromSeconds(expire ? 65 : 35));
        var found = await discovery.DiscoverEligibleAsync(recovery.Capabilities!, 1, token);
        found.Should().ContainSingle().Which.Should().Be(id.Value);
        await recovery.DriveAsync(id, DurableDriveMode.RequiredShared, token);
        var status = expire ? WorkflowInstanceStatus.TimedOut : WorkflowInstanceStatus.Cancelled;
        (await store.GetAsync(id, token)).Value.Status.Should().Be(status);
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        history.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(status);
        history.OfType<WorkflowParkedEvent>().Should().BeEmpty();
        history.OfType<WorkflowContinuationAttemptFailedEvent>().Should().BeEmpty();
        (await authority.UpdateAuthorityAsync(id.Value, (row, now) => row.Owns(lost!, now), token)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 6)]
    [InlineData(false, 60)]
    public async Task V1OnlyWorker_ExpiresCrashedV2InitWithoutCheckpointOrTimer(bool release, int seconds)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new StoreClock();
        using var store = new InMemoryWorkflowProvider(clock);
        var registry = new DurableDefinitionRegistry
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
        };
        var processor = new DurableCommandProcessor(store.Events) { Definitions = registry };
        var original = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: store);
        var definition = Workflow.Durable<int>(DefinitionId.New(), new DefinitionVersion(2)).Init<int>(i => i)
            .CompleteWithin(TimeSpan.FromSeconds(seconds)).End().Build();
        original.RegisterDefinition(definition);
        var input = DurableStartInput.Capture(1);
        var start = await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(
            "lost-init", definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint.Value,
            input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token);
        var id = start.InstanceId!;
        var facts = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        var first = facts.Should().ContainSingle().Which.Should().BeOfType<WorkflowStartedEvent>().Which;
        var encoded = WorkflowEventCodec.Serialize(first);
        var restored = (WorkflowStartedEvent)WorkflowEventCodec.Deserialize(nameof(WorkflowStartedEvent), encoded);
        restored.WorkflowDeadline.Should().Be(clock.GetUtcNow().AddSeconds(seconds));
        (await store.LoadCheckpointAsync(id, token)).HasValue.Should().BeFalse();

        // Match a crash inside Init after taking the drive epoch but before any append.
        // A clean release must keep the independent deadline wake as well.
        var authority = (IInstanceAuthorityStore)store.Events;
        var lost = await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
            row.Take(Guid.NewGuid(), "default", now, InstanceControl.None, driving: true), token);
        lost.Should().NotBeNull();
        if (release)
            (await authority.UpdateAuthorityAsync(id.Value, (row, now) => row.Release(lost!, now, false), token))
                .Should().BeTrue();

        var previous = new DurableDefinitionRegistry
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
        };
        var control = new DurableCommandProcessor(store.Events) { Definitions = previous };
        var recovery = new DurableWorkflowRuntime(control, previous, clock, projectionStore: store);
        recovery.RegisterDefinition(Workflow.Durable<int>(definition.DefinitionId, DefinitionVersion.Initial)
            .Init<int>(_ => throw new InvalidOperationException("Wrong initializer.")).End().Build());
        var discovery = (IWorkerRecoverySelection)store.Events;
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        (await discovery.DiscoverEligibleAsync(recovery.Capabilities!, 1, token)).Should().BeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));
        (await discovery.DiscoverEligibleAsync(recovery.Capabilities!, 1, token))
            .Should().ContainSingle().Which.Should().Be(id.Value);
        await recovery.DriveAsync(id, DurableDriveMode.RequiredShared, token);
        (await store.GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.TimedOut);
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        history.Should().HaveCount(2);
        history.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status
            .Should().Be(WorkflowInstanceStatus.TimedOut);
        (await discovery.DiscoverEligibleAsync(recovery.Capabilities!, 1, token)).Should().BeEmpty();
        (await authority.UpdateAuthorityAsync(id.Value, (row, now) => row.Owns(lost!, now), token)).Should().BeFalse();
    }

    private sealed class StoreClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan interval) => now += interval;
    }

    public sealed class State;

    private sealed class NoOpStep : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
