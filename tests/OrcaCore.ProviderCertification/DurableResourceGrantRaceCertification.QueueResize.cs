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
    public enum QueueResizeCase { MixedPoolDebt, HistoricalOperationBinding, ClosedHeadPrefix, ReleaseWinsShrink }
    public sealed class QueueResizeSchedules : TheoryData<QueueResizeCase>
    {
        public QueueResizeSchedules() { foreach (var value in Enum.GetValues<QueueResizeCase>()) Add(value); }
    }

    public static async Task QueueResizeAsync(Func<IServiceCollection> services, Type? providerType, QueueResizeCase schedule)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1)); var ct = timeout.Token;
        var partition = ResourceGovernancePartitionId.Create($"queue-debt-{Guid.CreateVersion7():N}");
        var initial = schedule == QueueResizeCase.ClosedHeadPrefix ? 1 : 2;
        var clock = new QueueClock();
        ServiceProvider Host(IWorkflowEventStore? workflow = null, IDurableResourceGovernanceStore? observed = null)
        {
            var collection = services().AddSingleton<TimeProvider>(clock);
            if (workflow is not null) collection.AddSingleton(workflow);
            if (observed is not null) collection.AddSingleton(observed);
            return BuildHost(collection, partition,
                DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), initial, TimeSpan.FromHours(1)),
                DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), initial, TimeSpan.FromHours(2)));
        }
        await using var host = Host();
        if (providerType is not null)
            await host.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(ct);
        var pools = host.GetRequiredService<IResourcePoolStore>(); var events = host.GetRequiredService<IWorkflowEventStore>();
        var governance = host.GetRequiredService<IDurableResourceGovernanceStore>();
        Assert.IsAssignableFrom<ICheckpointGuardedResourceGovernanceStore>(governance);
        await pools.GetPoolAsync("X", ct);

        if (schedule == QueueResizeCase.ClosedHeadPrefix)
        {
            var a = await Pending([new("X", 3)], false); var b = await Pending([new("X", 2)], false); var c = await Pending([new("Y", 1)], false);
            var wa = await Queue(a); var wb = await Queue(b); var wc = await Queue(c);
            var checkpoint = (await events.LoadCheckpointAsync(a.HolderInstanceId, ct)).Value;
            var previous = await Head();
            var closer = new DagEventStoreProbe { Inner = events, AfterAppend = batch =>
            { if (batch.Events.Any(e => e is WorkflowCancellationRequestedEvent)) throw new WorkerStopped(); } };
            await Assert.ThrowsAsync<WorkerStopped>(() => new DurableCommandProcessor(closer, pools).ProcessAsync(new CancelWorkflowCommand
            { InstanceId = a.HolderInstanceId, CommandId = CommandId.New(), RequestedAt = clock.GetUtcNow() }, ct));
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await events.LoadCheckpointAsync(a.HolderInstanceId, ct)).Value.Status);
            Assert.True((await events.LoadCheckpointAsync(a.HolderInstanceId, ct)).Value.StreamVersion.Value > checkpoint.StreamVersion.Value);
            AssertHeadEqual(previous, await Head());
            await Resize("Y", 2, "idle-Y");
            Assert.Equal(previous.Version + 1, (await Head()).Version);
            Assert.Empty(await Tickets(b));
            Assert.Empty(await Tickets(c));
            var remaining = (await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters;
            Assert.Equal(new[] { wa.WaiterId, wb.WaiterId }, remaining.Select(w => w.WaiterId));
            Assert.Equal(wc.WaiterId, Assert.Single((await pools.GetPoolAsync("Y", ct)).Value.QueuedWaiters).WaiterId);
            await Snapshot("X", 1, 0, 0, 2, null); await Snapshot("Y", 2, 0, 0, 1, null);
            // B and C fit now, but stopped A still owns the head until withdrawal.
            await Resize("X", 2, "fit-behind-stopped");
            Assert.True((await Tickets(b)).Length == 0 && (await Tickets(c)).Length == 0,
                "R02.StoppedHeadBlocksFollowers: cancellation intent alone cannot release the head");
            await Resize("X", 1, "restore-before-withdrawal");
            await new DurableCommandProcessor(events, pools).ProcessAsync(new CancelWorkflowCommand
            { InstanceId = a.HolderInstanceId, CommandId = CommandId.New(), RequestedAt = clock.GetUtcNow() }, ct);
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await events.LoadCheckpointAsync(a.HolderInstanceId, ct)).Value.Status);
            Assert.Empty((await pools.GetReleaseEvidenceAsync(a.ProtectionToken!, ct)).Value.ReleasedTickets);
            Assert.True((await Tickets(b)).Length == 0 && (await Tickets(c)).Length == 0,
                "R02.LiveHeadBlocksDisjoint: live nonfit B must block C on idle Y");
            Assert.Equal(wb.WaiterId, Assert.Single((await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters).WaiterId);
            Assert.Equal(wc.WaiterId, Assert.Single((await pools.GetPoolAsync("Y", ct)).Value.QueuedWaiters).WaiterId);
            await Snapshot("X", 1, 0, 0, 1, null); await Snapshot("Y", 2, 0, 0, 1, null);
            var before = await Head(); await Resize("X", 2, "fit-X");
            Assert.Equal(before.Version + 1, (await Head()).Version);
            Assert.True((await Tickets(b)).Length == 1 && (await Tickets(c)).Length == 1, "R02.WithdrawClosedHead: withdrawn A must not stop B and C");
            AssertWhole(b, await Tickets(b)); AssertWhole(c, await Tickets(c)); Assert.Empty(await Tickets(a));
            var afterPrefix = (await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters;
            Assert.Empty(afterPrefix);
            Assert.Empty((await pools.GetPoolAsync("Y", ct)).Value.QueuedWaiters);
            await Snapshot("X", 2, 2, 0, afterPrefix.Count, clock.GetUtcNow().AddHours(1));
            await Snapshot("Y", 2, 1, 0, 0, clock.GetUtcNow().AddHours(2));
            Assert.Equal(0, host.GetRequiredService<CountedStep>().Calls);
            return;
        }
        var h = await Pending([new("X", schedule == QueueResizeCase.HistoricalOperationBinding ? 1 : 2), new("Y", 1)], true);
        var original = await Tickets(h); AssertWhole(h, original);
        if (schedule == QueueResizeCase.HistoricalOperationBinding)
        {
            var baseline = await Head(); var applied = await Resize("X", 3, "opA");
            Assert.Equal(baseline.Version + 1, (await Head()).Version);
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(ResourcePoolOperationId.Create("opA"), ResourcePoolName.Create("X"), 3,
                new(ResourcePoolName.Create("X"), 3, 1, 0, 0, original.Single(t => t.PoolName == "X").ReviewDeadline)), applied);
            await Snapshot("X", 3, 1, 0, 0, original.Single(t => t.PoolName == "X").ReviewDeadline);
            var afterA = await Head(); var second = await Resize("X", 1, "opB"); var beforeReplay = await Head();
            Assert.Equal(afterA.Version + 1, beforeReplay.Version);
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(ResourcePoolOperationId.Create("opB"), ResourcePoolName.Create("X"), 1,
                new(ResourcePoolName.Create("X"), 1, 1, 0, 0, original.Single(t => t.PoolName == "X").ReviewDeadline)), second);
            await using var reader = Host(); var management = reader.GetRequiredService<IDurableResourcePoolManagement>();
            var replay = await management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("opA"), ct);
            Assert.True(applied.Equals(replay), "R02.HistoricalReceipt: replay must return original applied snapshot rather than current state");
            AssertHeadEqual(beforeReplay, await Head(), "R02.ResizeReplayReadOnly");
            await Snapshot("X", 1, 1, 0, 0, original.Single(t => t.PoolName == "X").ReviewDeadline);
            foreach (var attempt in new[] { (Pool: "Y", Capacity: 3, Cut: "R02.PoolBinding"), (Pool: "X", Capacity: 4, Cut: "R02.CapacityBinding") })
            {
                var result = await management.ResizeAsync(ResourcePoolName.Create(attempt.Pool), attempt.Capacity, ResourcePoolOperationId.Create("opA"), ct);
                Assert.True(result is DurableResourcePoolResizeResult.Conflict, attempt.Cut+": bound operation must conflict");
                var conflict = Assert.IsType<DurableResourcePoolResizeResult.Conflict>(result);
                Assert.Equal(ResourcePoolOperationId.Create("opA"), conflict.OperationId);
                Assert.Equal(ResourcePoolName.Create("X"), conflict.RecordedPool); Assert.Equal(3, conflict.RecordedCapacity);
                Assert.Equal(ResourcePoolName.Create(attempt.Pool), conflict.AttemptedPool); Assert.Equal(attempt.Capacity, conflict.AttemptedCapacity);
                AssertHeadEqual(beforeReplay, await Head()); Assert.Equal(original, await Tickets(h));
            }
            Assert.Equal(0, reader.GetRequiredService<CountedStep>().Calls);
        }
        else
        {
            var t = await Pending([new("X", 1), new("Y", 1)], false); var wt = await Queue(t);
            if (schedule == QueueResizeCase.MixedPoolDebt)
            {
                var disjoint = await Pending([new("Y", 1)], false); var wd = await Queue(disjoint);
                var prior = await Head(); await Resize("X", 1, "shrink");
                Assert.Equal(prior.Version + 1, (await Head()).Version);
                AssertOriginalQueueTickets(original, await Tickets(h));
                await Snapshot("X", 1, 2, 1, 1, original.Single(t => t.PoolName == "X").ReviewDeadline);
                await Snapshot("Y", 2, 1, 0, 2, original.Single(t => t.PoolName == "Y").ReviewDeadline);
                Assert.Equal(0, (await pools.GetPoolAsync("X", ct)).Value.AvailableCapacity);
                foreach (var ticket in original.OrderBy(t => t.ReviewDeadline))
                {
                    clock.Now = ticket.ReviewDeadline!.Value.AddTicks(1); prior = await Head();
                    var expired = await pools.ExpireTicketsAsync(clock.GetUtcNow(), ct);
                    Assert.Equal(ticket with { ReviewMarked = true }, Assert.Single(expired.ExpiredTickets).Ticket);
                    Assert.Equal(clock.GetUtcNow(), expired.ExpiredTickets[0].ExpiredAt);
                    Assert.Equal(prior.Version + 1, (await Head()).Version);
                    var current = await Tickets(h); AssertOriginalQueueTickets(original, current);
                    var markedX = current.Single(x => x.PoolName == "X"); var markedY = current.Single(x => x.PoolName == "Y");
                    Assert.True(markedX.ReviewMarked); Assert.Equal(ticket.PoolName == "Y", markedY.ReviewMarked);
                    await Snapshot("X", 1, 2, 1, 1, markedX.ReviewDeadline);
                    await Snapshot("Y", 2, 1, 0, 2, original.Single(t => t.PoolName == "Y").ReviewDeadline);
                    var beforeRepeat = await Head(); Assert.Empty((await pools.ExpireTicketsAsync(clock.GetUtcNow(), ct)).ExpiredTickets);
                    AssertHeadEqual(beforeRepeat, await Head());
                }
                prior = await Head(); await Resize("X", 2, "clear-debt");
                Assert.Equal(prior.Version + 1, (await Head()).Version); AssertOriginalQueueTickets(original, await Tickets(h));
                Assert.True((await Tickets(t)).Length == 0 && (await Tickets(disjoint)).Length == 0, "R02.DebtBlocksAdmission: restoring capacity only to reserved units leaves no free X for the head");
                await Snapshot("X", 2, 2, 0, 1, original.Single(x => x.PoolName == "X").ReviewDeadline);
                Assert.Equal(0, (await pools.GetPoolAsync("X", ct)).Value.AvailableCapacity);
                Assert.All(await Tickets(h), ticket => Assert.True(ticket.ReviewMarked));
                await Snapshot("Y", 2, 1, 0, 2, original.Single(x => x.PoolName == "Y").ReviewDeadline);
                Assert.Empty(await Tickets(t)); Assert.Empty(await Tickets(disjoint));
                Assert.Equal(wt.WaiterId, Assert.Single((await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters).WaiterId);
                Assert.Equal(new[] { wt.WaiterId, wd.WaiterId }, (await pools.GetPoolAsync("Y", ct)).Value.QueuedWaiters.Select(w => w.WaiterId));
                prior = await Head();
                var release = await InstanceOwnerTests.UnderGrantAsync(events, h.HolderInstanceId,
                    () => pools.ReleaseAsync(new(h.HolderInstanceId, h.HolderKey, clock.GetUtcNow()), ct), ct);
                Assert.Equal(prior.Version + 1, (await Head()).Version); AssertOriginalQueueTickets(original, release.ReleasedTickets);
                Assert.Equal(new[] { t.HolderInstanceId, disjoint.HolderInstanceId }, release.GrantedWaiters.Select(w => w.HolderInstanceId));
                Assert.Empty(await Tickets(h)); var tt = await Tickets(t); var dt = await Tickets(disjoint); AssertWhole(t, tt); AssertWhole(disjoint, dt);
                foreach (var ticket in tt) Assert.Equal(original.Single(o => o.PoolName == ticket.PoolName).ProviderGeneration + 1, ticket.ProviderGeneration);
                Assert.Equal(original.Single(o => o.PoolName == "Y").ProviderGeneration + 2, Assert.Single(dt).ProviderGeneration);
                var promoted = tt.Concat(dt).ToArray();
                Assert.Equal(3, promoted.Select(ticket => ticket.TicketId).Distinct().Count());
                Assert.All(promoted, ticket => Assert.DoesNotContain(original, old => old.TicketId == ticket.TicketId));
                await Snapshot("X", 2, 1, 0, 0, clock.GetUtcNow().AddHours(1));
                await Snapshot("Y", 2, 2, 0, 0, clock.GetUtcNow().AddHours(2));
            }
            else
            {
                var baseline = await Head(); var probe = new AdmissionStoreProbe(governance); var attempts = 0;
                ResourceGovernanceHead? winning = null; ResourcePoolTicket[] transferred = [];
                probe.BeforeAttempt = async (_, _) =>
                {
                    if (++attempts != 1) return;
                    await using var releaser = Host();
                    var release = await InstanceOwnerTests.UnderGrantAsync(events, h.HolderInstanceId,
                        () => releaser.GetRequiredService<IResourcePoolStore>().ReleaseAsync(
                            new(h.HolderInstanceId, h.HolderKey, clock.GetUtcNow()), ct), ct);
                    AssertOriginalQueueTickets(original, release.ReleasedTickets);
                    Assert.Equal(t.HolderInstanceId, Assert.Single(release.GrantedWaiters).HolderInstanceId);
                    winning = await Head(); Assert.Equal(baseline.Version + 1, winning.Version);
                    transferred = await Tickets(t); AssertWhole(t, transferred); Assert.Empty(await Tickets(h));
                    Assert.Equal(2, transferred.Select(ticket => ticket.TicketId).Distinct().Count());
                    Assert.All(transferred, ticket => Assert.DoesNotContain(original, old => old.TicketId == ticket.TicketId));
                    foreach (var ticket in transferred) Assert.Equal(original.Single(o => o.PoolName == ticket.PoolName).ProviderGeneration + 1, ticket.ProviderGeneration);
                };
                probe.AfterAttempt = async result =>
                {
                    if (attempts != 1) return;
                    AssertHeadEqual(winning!, await Head(), "R02.ShrinkCAS");
                    Assert.Equal(winning!.Version, Assert.IsType<ResourceGovernanceAppendResult.Conflict>(result).ActualVersion);
                    Assert.Empty(await Tickets(h)); Assert.Equal(transferred, await Tickets(t));
                };
                await using var shrinker = Host(events, probe);
                var resized = Assert.IsType<DurableResourcePoolResizeResult.Applied>(await shrinker.GetRequiredService<IDurableResourcePoolManagement>()
                    .ResizeAsync(ResourcePoolName.Create("X"), 1, ResourcePoolOperationId.Create("racing-shrink"), ct));
                Assert.Equal(2, attempts); Assert.Equal(winning!.Version + 1, (await Head()).Version);
                Assert.Equal(transferred, await Tickets(t)); Assert.Empty(await Tickets(h));
                await Snapshot("X", 1, 1, 0, 0, transferred.Single(t => t.PoolName == "X").ReviewDeadline);
                await Snapshot("Y", 2, 1, 0, 0, transferred.Single(t => t.PoolName == "Y").ReviewDeadline);
                var beforeReplay = await Head(); Assert.Equal(resized, await Resize("X", 1, "racing-shrink")); AssertHeadEqual(beforeReplay, await Head());
                Assert.Equal(0, shrinker.GetRequiredService<CountedStep>().Calls);
            }
        }
        Assert.Equal(0, host.GetRequiredService<CountedStep>().Calls);

        ValueTask<ResourceGovernanceHead> Head() => governance.LoadLatestAsync(partition, ct);
        async Task<DurableResourcePoolResizeResult.Applied> Resize(string name, int capacity, string operation)
        {
            await using var actor = Host();
            return Assert.IsType<DurableResourcePoolResizeResult.Applied>(await actor.GetRequiredService<IDurableResourcePoolManagement>()
                .ResizeAsync(ResourcePoolName.Create(name), capacity, ResourcePoolOperationId.Create(operation), ct));
        }
        async Task Snapshot(string name, int capacity, int reserved, int debt, int queued, DateTimeOffset? oldest)
        {
            await using var actor = Host(); var manager = actor.GetRequiredService<IDurableResourcePoolManagement>();
            var actual = await manager.GetAsync(ResourcePoolName.Create(name), ct);
            Assert.Equal(new DurableResourcePoolSnapshot(ResourcePoolName.Create(name), capacity, reserved, debt, queued, oldest), actual);
            Assert.Equal(actual, Assert.Single(await manager.ListAsync(ct), p => p.Name.Value == name));
        }
        async Task<ResourcePoolWaiter> Queue(ResourcePoolAcquireRequest request)
        {
            var result = await pools.AcquireAsync(request, ct); Assert.Equal(ResourcePoolAcquireStatus.Queued, result.Status);
            Assert.Empty(result.Tickets); Assert.Empty(await Tickets(request)); return result.QueuedWaiter!;
        }
        async Task<ResourcePoolAcquireRequest> Pending(ResourcePoolRequirement[] required, bool held)
        {
            var authored = required.Select(r => ResourceLeaseRequirement.Require(ResourcePoolName.Create(r.PoolName), r.Count)).ToArray();
            var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value)
                .AcquireResources(ResourceLeaseRequest.Create(authored[0], authored.Skip(1).ToArray()), scope => scope.Then<CountedStep>()).End().Build();
            var gate = new InterruptedGrant(held ? DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted : DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted);
            var runtime = CreateRuntime(host, gate); runtime.RegisterDefinition(definition);
            await Assert.ThrowsAsync<WorkerStopped>(() => runtime.StartOrGetAsync<int, int>($"debt-owner-{Guid.CreateVersion7():N}", definition.DefinitionId, definition.DefinitionVersion, 0, ct));
            var fact = gate.Fact!; var obligation = await ObligationAsync(events, fact.InstanceId, ct);
            Assert.Equal(required.OrderBy(r => r.PoolName), obligation.LeaseRequirements.OrderBy(r => r.PoolName));
            Assert.Equal(fact.LeaseProtectionToken.Value, obligation.ProtectionToken);
            return new(fact.InstanceId, obligation.HolderKey!, required, clock.GetUtcNow(), null)
            { FiberId = new FiberId(obligation.FiberId), ScopeId = obligation.ScopeId is null ? null : new ScopeId(obligation.ScopeId), ProtectionToken = fact.LeaseProtectionToken };
        }
        async Task<ResourcePoolTicket[]> Tickets(ResourcePoolAcquireRequest request)
        {
            var tickets = (await Task.WhenAll(new[] { "X", "Y" }.Select(n => pools.GetPoolAsync(n, ct))))
                .SelectMany(p => p.Value.HeldTickets).Where(t => t.HolderInstanceId.Equals(request.HolderInstanceId)).OrderBy(t => t.PoolName).ToArray();
            using var raw = JsonDocument.Parse((await Head()).Record!.Payload);
            var records = raw.RootElement.GetProperty("State").GetProperty("Tickets").EnumerateArray().Where(t => t.GetProperty("InstanceId").GetString() == request.HolderInstanceId.ToString()).ToArray();
            Assert.Equal(tickets.Length, records.Length);
            foreach (var record in records) Assert.Equal(request.ProtectionToken!.Value, record.GetProperty("ProtectionToken").GetString());
            return tickets;
        }
    }
    private static void AssertOriginalQueueTickets(IReadOnlyList<ResourcePoolTicket> original, IReadOnlyList<ResourcePoolTicket> actual) =>
        Assert.True(original.Select(t => t with { ReviewMarked = false }).OrderBy(t => t.PoolName)
            .SequenceEqual(actual.Select(t => t with { ReviewMarked = false }).OrderBy(t => t.PoolName)), "R02.ShrinkRetainsTickets: immutable original ticket set must survive until release");
    private sealed class QueueClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
