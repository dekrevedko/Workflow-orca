using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Hosting.Tests;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DurableResourceGrantRaceCertification
{
    public enum AtomicAdmissionCase
    {
        GrantAndReplay, QueueNoPartialAndPromote, OwnerChangesBeforeGrant, OwnerChangesBeforeQueue,
        BatchAllOwnersLive, BatchSecondOwnerChangesRelease, BatchSecondOwnerChangesResize, GovernanceConflictAndRetry
    }

    public sealed class AtomicAdmissionSchedules : TheoryData<AtomicAdmissionCase>
    {
        public AtomicAdmissionSchedules() { foreach (var value in Enum.GetValues<AtomicAdmissionCase>()) Add(value); }
    }

    public static async Task AtomicAdmissionAsync(Func<IServiceCollection> services, Type? providerType, AtomicAdmissionCase schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = deadline.Token;
        var resize = schedule == AtomicAdmissionCase.BatchSecondOwnerChangesResize;
        var partition = ResourceGovernancePartitionId.Create($"atomic-{Guid.CreateVersion7():N}");
        ServiceProvider Host(IWorkflowEventStore? workflow = null, IDurableResourceGovernanceStore? governance = null)
        {
            var collection = services();
            if (workflow is not null) collection.AddSingleton(workflow);
            if (governance is not null) collection.AddSingleton(governance);
            return BuildHost(collection, partition,
                DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), schedule == AtomicAdmissionCase.QueueNoPartialAndPromote ? 1 : 2, TimeSpan.FromHours(1)),
                DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), resize ? 1 : 2, TimeSpan.FromHours(1)));
        }
        await using var seed = Host();
        if (providerType is not null)
            await seed.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(ct);
        var pools = seed.GetRequiredService<IResourcePoolStore>();
        var events = seed.GetRequiredService<IWorkflowEventStore>();
        var store = seed.GetRequiredService<IDurableResourceGovernanceStore>();
        Assert.IsAssignableFrom<ICheckpointGuardedResourceGovernanceStore>(store);
        var requirements = new[] { new ResourcePoolRequirement("X", 1), new ResourcePoolRequirement("Y", 2) };
        await pools.GetPoolAsync("X", ct);
        var beforeInitialGrant = await store.LoadLatestAsync(partition, ct);
        var facts = new Dictionary<InstanceId, DurableResourceLeaseCommitBarrierFact>();
        var head = await PendingAsync(requirements, schedule == AtomicAdmissionCase.GrantAndReplay
            ? DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted
            : DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted);
        if (schedule == AtomicAdmissionCase.GrantAndReplay)
        {
            // Inspect the real winning bytes before a reader's format validation can
            // hide a partial-publication source control behind a parser exception.
            using var raw = JsonDocument.Parse((await store.LoadLatestAsync(partition, ct)).Record!.Payload);
            AssertWhole(head, raw.RootElement.GetProperty("State").GetProperty("Tickets"));
        }
        var checkpoint = (await events.LoadCheckpointAsync(head.HolderInstanceId, ct)).Value;
        // A new selected engine actor must observe the same actual provider checkpoint and partition.
        await using (var witness = Host())
        {
            Assert.Equal(checkpoint.StreamVersion, (await witness.GetRequiredService<IWorkflowEventStore>()
                .LoadCheckpointAsync(head.HolderInstanceId, ct)).Value.StreamVersion);
            var projected = await witness.GetRequiredService<IResourcePoolStore>().GetPoolAsync("X", ct);
            Assert.Equal((await pools.GetPoolAsync("X", ct)).Value.HeldTickets, projected.Value.HeldTickets);
            AssertHeadEqual(await store.LoadLatestAsync(partition, ct),
                await witness.GetRequiredService<IDurableResourceGovernanceStore>().LoadLatestAsync(partition, ct));
        }
        if (schedule == AtomicAdmissionCase.GrantAndReplay)
        {
            var before = await store.LoadLatestAsync(partition, ct);
            var original = await TicketsAsync(head);
            AssertWhole(head, original);
            Assert.Equal(beforeInitialGrant.Version + 1, before.Version);
            var fact = facts[head.HolderInstanceId];
            Assert.Equal(partition, fact.PartitionId); Assert.Equal(before.Version, fact.GovernanceVersion);
            Assert.Equal(checkpoint.StreamVersion.Value, fact.WorkflowVersion);
            Assert.Equal(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).ContinueAsNewGeneration, (long)fact.Generation);
            Assert.Equal(head.ProtectionToken, fact.LeaseProtectionToken);
            Assert.Equal(head.FiberId!.Value.Value, fact.FiberOccurrence);
            Assert.Equal(head.ScopeId?.Value ?? "root", fact.ScopeOccurrence);
            Assert.Equal(original.Select(t => (t.TicketId.ToString("N"), t.PoolName, t.Count, t.ProviderGeneration)),
                fact.Tickets.OrderBy(t => t.Pool.Value).Select(t => (t.TicketId, t.Pool.Value, t.Units, t.ProviderGeneration)));
            await using var replay = Host();
            var result = await replay.GetRequiredService<IResourcePoolStore>().AcquireAsync(head, ct);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, result.Status);
            Assert.Equal(original.OrderBy(t => t.PoolName), result.Tickets.OrderBy(t => t.PoolName));
            AssertHeadEqual(before, await store.LoadLatestAsync(partition, ct), "R01.ReplayReadOnly");
            Assert.Equal(checkpoint.StreamVersion, (await events.LoadCheckpointAsync(head.HolderInstanceId, ct)).Value.StreamVersion);
            Assert.Empty((await events.LoadTailAsync(new WorkflowStreamId(head.HolderInstanceId), StreamVersion.Empty, ct))
                .OfType<WorkflowResourcePoolAcquiredEvent>());
            Assert.Equal(0, seed.GetRequiredService<CountedStep>().Calls);
            return;
        }
        var blocker = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "blocker",
            [new ResourcePoolRequirement("Y", 1)], DateTimeOffset.UtcNow, null);
        var needsBlocker = schedule is AtomicAdmissionCase.QueueNoPartialAndPromote or AtomicAdmissionCase.OwnerChangesBeforeQueue
            or AtomicAdmissionCase.BatchAllOwnersLive or AtomicAdmissionCase.BatchSecondOwnerChangesRelease;
        if (needsBlocker) Assert.Equal(ResourcePoolAcquireStatus.Granted, (await pools.AcquireAsync(blocker, ct)).Status);
        if (schedule is AtomicAdmissionCase.QueueNoPartialAndPromote or AtomicAdmissionCase.BatchAllOwnersLive
            or AtomicAdmissionCase.BatchSecondOwnerChangesRelease or AtomicAdmissionCase.BatchSecondOwnerChangesResize)
        {
            var queued = await pools.AcquireAsync(head, ct);
            Assert.True(queued.Status == ResourcePoolAcquireStatus.Queued, $"R01.SecondPoolCapacity: expected Queued, actual {queued.Status}");
            Assert.Empty(queued.Tickets);
            Assert.Empty(await TicketsAsync(head));
            Assert.Equal(requirements, queued.QueuedWaiter!.Requirements);
            var tail = await PendingAsync([new ResourcePoolRequirement("X", 1)], DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted);
            var queuedTail = await pools.AcquireAsync(tail, ct);
            Assert.Equal(ResourcePoolAcquireStatus.Queued, queuedTail.Status);
            var tailWaiter = queuedTail.QueuedWaiter!;
            var baseline = await store.LoadLatestAsync(partition, ct);
            await AssertManagementAsync();
            Assert.Equal(new[] { head.HolderInstanceId, tail.HolderInstanceId },
                (await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters.Select(w => w.HolderInstanceId));
            Assert.Equal(head.HolderInstanceId, Assert.Single((await pools.GetPoolAsync("Y", ct)).Value.QueuedWaiters).HolderInstanceId);
            var closesTail = schedule is AtomicAdmissionCase.BatchSecondOwnerChangesRelease or AtomicAdmissionCase.BatchSecondOwnerChangesResize;
            var probe = new AdmissionStoreProbe(store);
            var attempts = 0;
            IReadOnlyDictionary<InstanceId, long>? firstObserved = null;
            probe.BeforeAttempt = async (_, observed) =>
            {
                if (++attempts != 1) return;
                firstObserved = observed;
                Assert.Equal(checkpoint.StreamVersion, (await events.LoadCheckpointAsync(head.HolderInstanceId, ct)).Value.StreamVersion);
                if (closesTail) await CloseWithoutGovernanceAsync(tail.HolderInstanceId);
            };
            probe.AfterAttempt = async result =>
            {
                if (attempts != 1 || !closesTail) return;
                AssertHeadEqual(baseline, await store.LoadLatestAsync(partition, ct), "R01.AllSelectedOwnersFence");
                Assert.Equal(baseline.Version, Assert.IsType<ResourceGovernanceAppendResult.Conflict>(result).ActualVersion);
                Assert.Empty(await TicketsAsync(head)); Assert.Empty(await TicketsAsync(tail));
                // Metadata is checked only after exercising and independently inspecting the rejected stale proposal.
                Assert.Equal(2, firstObserved!.Count);
                Assert.Equal(checkpoint.StreamVersion.Value, firstObserved[head.HolderInstanceId]);
            };
            await using var promoting = Host(events, probe);
            if (resize)
                Assert.IsType<DurableResourcePoolResizeResult.Applied>(await promoting.GetRequiredService<IDurableResourcePoolManagement>()
                    .ResizeAsync(ResourcePoolName.Create("Y"), 2, ResourcePoolOperationId.Create("admit-both"), ct));
            else await promoting.GetRequiredService<IResourcePoolStore>().ReleaseAsync(
                new ResourcePoolReleaseRequest(blocker.HolderInstanceId, blocker.HolderKey, DateTimeOffset.UtcNow), ct);
            Assert.Equal(closesTail ? 2 : 1, attempts);
            Assert.Equal(baseline.Version + 1, (await store.LoadLatestAsync(partition, ct)).Version);
            AssertWhole(head, await TicketsAsync(head));
            if (closesTail)
            {
                Assert.Empty(await TicketsAsync(tail));
                Assert.Equal(tailWaiter.WaiterId, Assert.Single((await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters).WaiterId);
            }
            else if (schedule == AtomicAdmissionCase.QueueNoPartialAndPromote)
            {
                Assert.Empty(await TicketsAsync(tail));
                Assert.Equal(tailWaiter.WaiterId, Assert.Single((await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters).WaiterId);
            }
            else AssertWhole(tail, await TicketsAsync(tail));
            Assert.Equal(0, seed.GetRequiredService<CountedStep>().Calls);
            var finalX = (await pools.GetPoolAsync("X", ct)).Value;
            var finalY = (await pools.GetPoolAsync("Y", ct)).Value;
            Assert.Equal(closesTail || schedule == AtomicAdmissionCase.QueueNoPartialAndPromote ? 1 : 2, finalX.HeldTickets.Sum(t => t.Count));
            Assert.Equal(2, finalY.HeldTickets.Sum(t => t.Count));
            Assert.DoesNotContain(finalY.HeldTickets, t => t.HolderInstanceId.Equals(blocker.HolderInstanceId));
            Assert.Equal(1, Assert.Single(finalX.HeldTickets, t => t.HolderInstanceId.Equals(head.HolderInstanceId)).ProviderGeneration);
            Assert.Equal(resize ? 1 : 2, Assert.Single(finalY.HeldTickets).ProviderGeneration);
            if (!closesTail && schedule != AtomicAdmissionCase.QueueNoPartialAndPromote)
            {
                Assert.Equal(2, Assert.Single(finalX.HeldTickets, t => t.HolderInstanceId.Equals(tail.HolderInstanceId)).ProviderGeneration);
                Assert.Empty(finalX.QueuedWaiters);
            }
            Assert.Empty(finalY.QueuedWaiters);
            Assert.Equal(checkpoint.StreamVersion, (await events.LoadCheckpointAsync(head.HolderInstanceId, ct)).Value.StreamVersion);
            Assert.Equal(0, promoting.GetRequiredService<CountedStep>().Calls);
            await AssertManagementAsync();
            return;
        }
        var beforeAcquire = await store.LoadLatestAsync(partition, ct);
        var observer = new AdmissionStoreProbe(store);
        ResourceGovernanceHead? competingHead = null;
        var calls = 0;
        observer.BeforeAttempt = async (_, observed) =>
        {
            if (++calls != 1) return;
            if (schedule == AtomicAdmissionCase.GovernanceConflictAndRetry)
            {
                await using var winner = Host();
                await winner.GetRequiredService<IDurableResourcePoolManagement>().ResizeAsync(ResourcePoolName.Create("slot"), 2,
                    ResourcePoolOperationId.Create("unrelated-winner"), ct);
                competingHead = await store.LoadLatestAsync(partition, ct);
                Assert.Equal(beforeAcquire.Version + 1, competingHead.Version);
            }
            else await CloseWithoutGovernanceAsync(head.HolderInstanceId);
        };
        observer.AfterAttempt = async result =>
        {
            if (calls != 1) return;
            AssertHeadEqual(competingHead ?? beforeAcquire, await store.LoadLatestAsync(partition, ct),
                schedule == AtomicAdmissionCase.GovernanceConflictAndRetry ? "R01.GovernanceCAS" : "R01.OwnerAdmissionFence");
            Assert.Equal((competingHead ?? beforeAcquire).Version, Assert.IsType<ResourceGovernanceAppendResult.Conflict>(result).ActualVersion);
            Assert.Empty(await TicketsAsync(head));
            Assert.DoesNotContain((await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters, w => w.HolderInstanceId.Equals(head.HolderInstanceId));
        };
        await using var contender = Host(events, observer);
        var acquired = await contender.GetRequiredService<IResourcePoolStore>().AcquireAsync(head, ct);
        if (schedule == AtomicAdmissionCase.GovernanceConflictAndRetry)
        {
            Assert.Equal(ResourcePoolAcquireStatus.Granted, acquired.Status); AssertWhole(head, acquired.Tickets);
            Assert.Equal(2, calls);
            Assert.Equal(competingHead!.Version + 1, (await store.LoadLatestAsync(partition, ct)).Version);
            Assert.Equal(2, (await pools.GetPoolAsync("slot", ct)).Value.Capacity);
            Assert.Equal(acquired.Tickets.OrderBy(t => t.PoolName), await TicketsAsync(head));
            var finalHead = await store.LoadLatestAsync(partition, ct);
            await using var replayWinner = Host();
            Assert.IsType<DurableResourcePoolResizeResult.Applied>(await replayWinner.GetRequiredService<IDurableResourcePoolManagement>()
                .ResizeAsync(ResourcePoolName.Create("slot"), 2, ResourcePoolOperationId.Create("unrelated-winner"), ct));
            AssertHeadEqual(finalHead, await store.LoadLatestAsync(partition, ct));
        }
        else
        {
            Assert.Equal(ResourcePoolAcquireStatus.Rejected, acquired.Status); Assert.Equal(1, calls);
            AssertHeadEqual(beforeAcquire, await store.LoadLatestAsync(partition, ct));
        }
        Assert.Equal(0, seed.GetRequiredService<CountedStep>().Calls);
        Assert.Equal(0, contender.GetRequiredService<CountedStep>().Calls);

        async Task<ResourcePoolAcquireRequest> PendingAsync(ResourcePoolRequirement[] required, DurableResourceLeaseCommitBarrier stop)
        {
            var authored = required.Select(r => ResourceLeaseRequirement.Require(ResourcePoolName.Create(r.PoolName), r.Count)).ToArray();
            var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value)
                .AcquireResources(ResourceLeaseRequest.Create(authored[0], authored.Skip(1).ToArray()),
                    scope => scope.Then<CountedStep>()).End().Build();
            var gate = new InterruptedGrant(stop); var runtime = CreateRuntime(seed, gate); runtime.RegisterDefinition(definition);
            await Assert.ThrowsAsync<WorkerStopped>(() => runtime.StartOrGetAsync<int, int>($"pending-{Guid.CreateVersion7():N}",
                definition.DefinitionId, definition.DefinitionVersion, 0, ct));
            var fact = gate.Fact!; facts.Add(fact.InstanceId, fact); var obligation = await ObligationAsync(events, fact.InstanceId, ct);
            Assert.Equal(required.OrderBy(r => r.PoolName), obligation.LeaseRequirements.OrderBy(r => r.PoolName));
            Assert.Equal(fact.ObligationId, obligation.ObligationId);
            Assert.Equal(fact.LeaseProtectionToken.Value, obligation.ProtectionToken);
            Assert.Equal(fact.FiberOccurrence, obligation.FiberId);
            Assert.Equal(fact.ScopeOccurrence, obligation.ScopeId ?? "root");
            return new ResourcePoolAcquireRequest(fact.InstanceId, obligation.HolderKey!, required, DateTimeOffset.UtcNow, null)
            { FiberId = new FiberId(obligation.FiberId), ScopeId = obligation.ScopeId is null ? null : new ScopeId(obligation.ScopeId), ProtectionToken = fact.LeaseProtectionToken };
        }
        async Task<ResourcePoolTicket[]> TicketsAsync(ResourcePoolAcquireRequest request)
        {
            var tickets = (await Task.WhenAll(new[] { "X", "Y" }.Select(name => pools.GetPoolAsync(name, ct))))
                .SelectMany(p => p.Value.HeldTickets).Where(t => t.HolderInstanceId.Equals(request.HolderInstanceId)).OrderBy(t => t.PoolName).ToArray();
            using var raw = JsonDocument.Parse((await store.LoadLatestAsync(partition, ct)).Record!.Payload);
            var persisted = raw.RootElement.GetProperty("State").GetProperty("Tickets").EnumerateArray()
                .Where(t => t.GetProperty("InstanceId").GetString() == request.HolderInstanceId.ToString()).ToArray();
            Assert.Equal(tickets.Length, persisted.Length);
            foreach (var ticket in persisted) Assert.Equal(request.ProtectionToken!.Value, ticket.GetProperty("ProtectionToken").GetString());
            return tickets;
        }
        async Task AssertManagementAsync()
        {
            await using var reader = Host();
            var management = reader.GetRequiredService<IDurableResourcePoolManagement>();
            var listed = await management.ListAsync(ct);
            foreach (var name in new[] { "X", "Y" })
            {
                var actual = await management.GetAsync(ResourcePoolName.Create(name), ct);
                var expected = (await pools.GetPoolAsync(name, ct)).Value;
                Assert.Equal(expected.Capacity, actual.ConfiguredCapacity);
                Assert.Equal(expected.HeldTickets.Sum(t => t.Count), actual.ReservedUnits);
                Assert.Equal(expected.QueuedWaiters.Count, actual.QueuedRequestCount);
                Assert.Equal(actual, Assert.Single(listed, p => p.Name.Value == name));
            }
        }
        async Task CloseWithoutGovernanceAsync(InstanceId instance)
        {
            var before = await store.LoadLatestAsync(partition, ct);
            var closing = new DagEventStoreProbe { Inner = events, AfterAppend = batch =>
            { if (batch.Events.Any(e => e is WorkflowCancellationRequestedEvent)) throw new WorkerStopped(); } };
            var command = new DurableCommandProcessor(closing, pools);
            await Assert.ThrowsAsync<WorkerStopped>(() => command.ProcessAsync(new CancelWorkflowCommand
            { InstanceId = instance, CommandId = CommandId.New(), RequestedAt = DateTimeOffset.UtcNow }, ct));
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await events.LoadCheckpointAsync(instance, ct)).Value.Status);
            AssertHeadEqual(before, await store.LoadLatestAsync(partition, ct));
        }
    }

    private static void AssertWhole(ResourcePoolAcquireRequest request, JsonElement persistedTickets)
    {
        var held = persistedTickets.EnumerateArray().Where(t => t.GetProperty("InstanceId").GetString() == request.HolderInstanceId.ToString() &&
            t.GetProperty("HolderKey").GetString() == request.HolderKey).ToArray();
        Assert.True(request.Requirements.OrderBy(r => r.PoolName).Select(r => (r.PoolName, r.Count)).SequenceEqual(
            held.OrderBy(t => t.GetProperty("PoolName").GetString()).Select(t => (t.GetProperty("PoolName").GetString()!, t.GetProperty("Units").GetInt32()))),
            "R01.WholeTicketSet: complete normalized request must be persisted");
    }

    private static void AssertWhole(ResourcePoolAcquireRequest request, IReadOnlyList<ResourcePoolTicket> tickets)
    {
        Assert.True(request.Requirements.Select(r => (r.PoolName, r.Count)).OrderBy(r => r.PoolName)
            .SequenceEqual(tickets.Select(t => (t.PoolName, t.Count)).OrderBy(t => t.PoolName)), "R01.WholeTicketSet: complete normalized request must be persisted");
        Assert.Equal(tickets.Count, tickets.Select(t => t.TicketId).Distinct().Count());
        Assert.All(tickets, ticket =>
        {
            Assert.Equal(request.HolderInstanceId, ticket.HolderInstanceId); Assert.Equal(request.HolderKey, ticket.HolderKey);
            Assert.Equal(request.FiberId, ticket.FiberId);
            Assert.Equal(request.ScopeId, ticket.ScopeId); Assert.True(ticket.ProviderGeneration > 0);
        });
    }

    private static void AssertHeadEqual(ResourceGovernanceHead expected, ResourceGovernanceHead actual, string cut = "R01.Head")
    {
        Assert.Equal(expected.PartitionId, actual.PartitionId);
        Assert.True(expected.Version == actual.Version, $"{cut}: governance version expected {expected.Version}, actual {actual.Version}");
        Assert.Equal(expected.Record?.Checksum, actual.Record?.Checksum);
        Assert.Equal(expected.Record?.Payload.ToArray(), actual.Record?.Payload.ToArray());
    }

    // Observe both routes; removing the production checkpoint fence must fail an assertion, never evade a gate.
    private sealed class AdmissionStoreProbe(IDurableResourceGovernanceStore inner) : ICheckpointGuardedResourceGovernanceStore
    {
        internal Func<long, IReadOnlyDictionary<InstanceId, long>, Task>? BeforeAttempt { get; set; }
        internal Func<ResourceGovernanceAppendResult, Task>? AfterAttempt { get; set; }
        public ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId id, CancellationToken ct) => inner.LoadLatestAsync(id, ct);
        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId id, CancellationToken ct) => inner.LoadAsync(id, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId id, long version, IReadOnlyList<ResourceGovernanceRecord> records, CancellationToken ct) =>
            AttemptAsync(id, version, records, null, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(ResourceGovernancePartitionId id, long version, IReadOnlyList<ResourceGovernanceRecord> records,
            IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken ct) => AttemptAsync(id, version, records, checkpoints, ct);
        public async ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
            ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records,
            InstanceId instance, long workflowVersion, CancellationToken ct)
        {
            if (BeforeAttempt is { } before) await before(expected, new Dictionary<InstanceId, long> { [instance] = workflowVersion });
            var result = await ((ICheckpointGuardedResourceGovernanceStore)inner)
                .AppendIfWorkflowHeadCurrentAsync(partition, expected, records, instance, workflowVersion, ct);
            if (AfterAttempt is { } after) await after(result);
            return result;
        }

        private async ValueTask<ResourceGovernanceAppendResult> AttemptAsync(ResourceGovernancePartitionId id, long version, IReadOnlyList<ResourceGovernanceRecord> records,
            IReadOnlyDictionary<InstanceId, long>? checkpoints, CancellationToken ct)
        {
            if (BeforeAttempt is { } before) await before(version, checkpoints ?? new Dictionary<InstanceId, long>());
            var result = checkpoints is null ? await inner.AppendAsync(id, version, records, ct)
                : await ((ICheckpointGuardedResourceGovernanceStore)inner).AppendIfCurrentAsync(id, version, records, checkpoints, ct);
            if (AfterAttempt is { } after) await after(result);
            return result;
        }
    }
}
