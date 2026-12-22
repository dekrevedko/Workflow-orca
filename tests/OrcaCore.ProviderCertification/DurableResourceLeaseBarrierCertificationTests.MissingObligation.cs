using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed partial class DurableResourceLeaseBarrierCertificationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProtectedChildStepRestart_RequiresItsOwnLease(bool admittedItem, bool removeObligation)
    {
        var token = TestContext.Current.CancellationToken;
        using var provider = InMemoryProviderPorts.Create();
        var events = provider.EventStore;
        var pools = provider.ResourcePoolStore;
        var pool = ResourcePoolName.Create("database");
        await pools.UpsertPoolAsync(new ResourcePoolDefinition(pool.Value, 1, TimeSpan.FromMinutes(5)), token);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool));
        var root = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State())
            .AcquireResources(request, _ => { });
        var joined = admittedItem
            ? root.ForEach<int, State, int>(_ => [1], ForEachOptions.Create(1), _ => new State(),
                item => item.AcquireResources(request, lease => lease.If(_ => true, nested => nested.Then<LeasedStep>()))
                    .Return(_ => 1)).WhenAll((state, _) => state.Value)
            : root.Parallel<int>(branches => branches.Branch(AuthoredBranchId.Create("lease"), state => state.Value,
                branch => branch.AcquireResources(request, lease => lease.Then<LeasedStep>())
                    .Return(_ => 1))).WhenAll((state, _) => state.Value);
        var definition = joined.Then<LeasedStep>().End().Build();
        var steps = new Services();
        DurableWorkflowRuntime Runtime(IWorkflowEventStore store)
        {
            var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store, pools),
                new DurableDefinitionRegistry(steps), TimeProvider.System);
            runtime.RegisterDefinition(definition);
            return runtime;
        }

        var acquirePath = admittedItem ? "root/2/item/0" : "root/2/branches/0/0";
        var stepPath = acquirePath + (admittedItem ? "/lease/0/then/0" : "/lease/0");
        var boundary = admittedItem ? stepPath + ":attempt-admission" : acquirePath + ":lease-activated";
        CheckpointWrite? stopped = null;
        ProviderCommitBatch? latest = null;
        var interrupted = new DagEventStoreProbe { Inner = events, AfterAppend = batch =>
        {
            latest = batch;
            if (batch.Checkpoint?.LastStepPath != boundary) return;
            stopped = batch.Checkpoint;
            throw new HostStopped();
        }};
        await Assert.ThrowsAsync<HostStopped>(async () =>
        {
            var runtime = Runtime(interrupted);
            var start = await runtime.StartOrGetAsync<string, State>(
                "protected-child", definition.DefinitionId, definition.DefinitionVersion, "start", token);
            await ProtectedLeaseVisits.DriveAsync(runtime, start.InstanceId, provider.OutboxStore,
                () => latest, token, afterYield: true);
        });
        Assert.Empty(steps.Invocations);
        var checkpoint = Assert.IsType<CheckpointWrite>(stopped);
        var instance = checkpoint.InstanceId;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = Assert.Single(envelope.OwnedObligations, o => o.LeasePhase == "Held");
        var previous = Assert.Single(envelope.OwnedObligations, o => o.LeasePhase == "Released");
        Assert.NotEqual(previous.FiberId, lease.FiberId);
        Assert.Equal(acquirePath, lease.AuthoredPath);
        var fiber = Assert.Single(envelope.Fibers, f => f.FiberId == lease.FiberId);
        Assert.Equal($"instruction:{stepPath}:Step", fiber.InstructionId);
        Assert.Equal(admittedItem, fiber.AttemptInFlight);
        var original = Assert.Single((await pools.GetPoolAsync(pool.Value, token)).Value.HeldTickets);
        Assert.Equal(Persisted(original), Assert.Single(lease.LeaseTickets));
        var stream = new WorkflowStreamId(instance);
        var occurrence = LeaseProtectionToken.Parse(lease.ProtectionToken!);
        if (removeObligation)
        {
            var damaged = envelope with { OwnedObligations = envelope.OwnedObligations.Where(o => o != lease).ToArray() };
            checkpoint = checkpoint with { Payload = damaged.Serialize() };
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = stream, ExpectedVersion = checkpoint.StreamVersion, Checkpoint = checkpoint
            }, token)).IsSuccess);
        }

        DateTimeOffset? quarantineAt = null;
        ProviderCommitBatch? quarantineBatch = null;
        var observed = new DagEventStoreProbe { Inner = events, AfterAppend = batch =>
        {
            latest = batch;
            if (batch.Checkpoint is not { } cp) return;
            var row = DurableExecutionEnvelopeV2.Deserialize(cp.Payload).OwnedObligations.SingleOrDefault(value => value.ProtectionToken == occurrence.Value);
            if (row?.LeasePhase != "Quarantined") return;
            if (quarantineBatch is null)
            {
                Assert.Equal(lease.FiberId, row.DependentFiberId);
                Assert.Equal(lease.ScopeId, row.DependentScopeId);
                quarantineBatch = batch;
                quarantineAt = Assert.Single(batch.Events.Select(value => value.OccurredAt).Distinct());
            }
            Assert.True(row.LeaseQuarantinedAt == quarantineAt, "R07.ChildNativeQuarantineTransitionStamp:");
        }};
        latest = null;
        var result = await ProtectedLeaseVisits.DriveAsync(Runtime(observed), instance, provider.OutboxStore,
            () => latest, token);
        var tail = await events.LoadTailAsync(stream, checkpoint.StreamVersion, token);
        if (removeObligation)
        {
            Assert.Empty(steps.Invocations);
            Assert.Equal(DurableSegmentOutcome.Parked, result.Outcome);
            Assert.Equal(DurableParkReason.Poison, Assert.IsType<WorkflowParkedEvent>(Assert.Single(tail)).Reason);
            Assert.Equal(checkpoint.Payload, (await events.LoadCheckpointAsync(instance, token)).Value.Payload);
            Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(pool.Value, token)).Value.HeldTickets));
            Assert.False((await pools.GetReleaseEvidenceAsync(occurrence, token)).HasValue);
            return;
        }

        Assert.Equal(DurableSegmentOutcome.Terminal, result.Outcome);
        Assert.Collection(steps.Invocations, scoped => Assert.Equal(occurrence, scoped), outside => Assert.Null(outside));
        Assert.Single(tail.OfType<WorkflowStepCompletedEvent>(), step => step.StepPath == stepPath);
        Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(tail.OfType<WorkflowTerminalEvent>()).Status);
        if (!admittedItem)
        {
            Assert.Equal(original, Assert.Single(Assert.Single(tail.OfType<WorkflowResourcePoolReleasedEvent>()).Tickets));
            return;
        }

        // This cut lost the actual admission acknowledgement. A new runtime cannot
        // infer first dispatch from the persisted in-flight frame. Its completed,
        // synchronous replacement body does not erase that recovered ambiguity.
        var completed = (await events.LoadCheckpointAsync(instance, token)).Value;
        var retained = DurableExecutionEnvelopeV2.Deserialize(completed.Payload);
        var child = Assert.Single(retained.OwnedObligations, row => row.ProtectionToken == occurrence.Value);
        Assert.True(child.LeasePhase == "Quarantined", "R05.RecoveredChildRetainsExactLease: an acknowledged-lost child retains ownership after successful recovery");
        Assert.NotNull(quarantineBatch); Assert.NotNull(quarantineAt);
        var committedEntry = tail.Skip(checked((int)(quarantineBatch.ExpectedVersion.Value - checkpoint.StreamVersion.Value))).Take(quarantineBatch.Events.Count).ToArray();
        Assert.Equal(quarantineBatch.Events.Select(row => row.EventId), committedEntry.Select(row => row.EventId));
        Assert.Equal(JsonSerializer.Serialize(lease with
        {
            LeasePhase = "Quarantined", LeaseQuarantinedAt = quarantineAt,
            // The join transfers the admission constraint to the root while
            // the original item still owns the exact quarantined tickets.
            DependentFiberId = envelope.RootFiberId, DependentScopeId = null,
            ProtectedEffects = new([], [])
        }), JsonSerializer.Serialize(child));
        Assert.Equal(JsonSerializer.Serialize(previous), JsonSerializer.Serialize(Assert.Single(retained.OwnedObligations,
            row => row.ProtectionToken == previous.ProtectionToken)));
        Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(pool.Value, token)).Value.HeldTickets));
        Assert.Empty(tail.OfType<WorkflowResourcePoolReleasedEvent>());
        Assert.False((await pools.GetReleaseEvidenceAsync(occurrence, token)).HasValue);

        // The original body never entered, and this fixture's only replacement
        // ValueTask and the complete drive have joined. It owns no external actor.
        var confirmation = StopConfirmationId.Create("r05-child-joined-" + instance.Value);
        // Both drives used standalone ports with no execution authority. Keep
        // that mode for confirmation too. Introducing authority here would
        // require a protected checkpoint binding neither drive could install.
        var confirmationPort = new DagEventStoreProbe { Inner = events };
        var recovery = new DurableResourceLeaseRecovery(
            new DurableCommandProcessor(confirmationPort, pools), provider.ProjectionStore);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await recovery.ConfirmProtectedWorkStoppedAsync(occurrence, confirmation, token));
        var receipt = (await pools.GetReleaseEvidenceAsync(occurrence, token)).Value;
        Assert.Equal(confirmation, receipt.ConfirmationId); Assert.Equal(occurrence, receipt.ProtectionToken);
        Assert.Equal(original.HolderKey, receipt.HolderKey); Assert.Equal(original, Assert.Single(receipt.ReleasedTickets));
        var released = (await events.LoadCheckpointAsync(instance, token)).Value;
        var tombstone = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(released.Payload).OwnedObligations,
            row => row.ProtectionToken == occurrence.Value);
        Assert.Equal(JsonSerializer.Serialize(child with { LeasePhase = "Released", AcceptedConfirmationId = confirmation.Value }), JsonSerializer.Serialize(tombstone));
        var confirmationTail = await events.LoadTailAsync(stream, completed.StreamVersion, token);
        Assert.IsType<WorkflowExecutionPositionChangedEvent>(Assert.Single(confirmationTail));
        var settledPool = (await pools.GetPoolAsync(pool.Value, token)).Value;
        Assert.Empty(settledPool.HeldTickets); Assert.Equal(1, settledPool.AvailableCapacity);
        var history = await events.LoadTailAsync(stream, StreamVersion.Empty, token);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await recovery.ConfirmProtectedWorkStoppedAsync(occurrence, confirmation, token));
        var replayed = (await events.LoadCheckpointAsync(instance, token)).Value;
        Assert.Equal(released.StreamVersion, replayed.StreamVersion); Assert.Equal(released.Payload, replayed.Payload);
        Assert.Equal(history.Select(row => row.EventId), (await events.LoadTailAsync(stream, StreamVersion.Empty, token)).Select(row => row.EventId));
        Assert.Equal(JsonSerializer.Serialize(receipt), JsonSerializer.Serialize((await pools.GetReleaseEvidenceAsync(occurrence, token)).Value));
        Assert.Equal(JsonSerializer.Serialize(settledPool), JsonSerializer.Serialize((await pools.GetPoolAsync(pool.Value, token)).Value));
        TestContext.Current.TestOutputHelper!.WriteLine("R05 standalone child acknowledgement loss=" + JsonSerializer.Serialize(new
            { original, quarantined = child, receipt, released = tombstone, beforeW = completed.StreamVersion.Value, afterW = released.StreamVersion.Value }));
    }
}
