using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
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
    public sealed class ColdOwnershipSchedules : TheoryData<bool, bool, bool>
    {
        public ColdOwnershipSchedules()
        {
            foreach (var resize in new[] { false, true })
            foreach (var deadline in new[] { false, true })
            foreach (var reserveFirst in new[] { false, true })
                Add(resize, deadline, reserveFirst);
        }
    }

    public static async Task ColdOwnershipAsync(Func<IServiceCollection> services, Type? providerType,
        bool resize, bool deadline, bool reserveFirst)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = guard.Token;
        var partition = ResourceGovernancePartitionId.Create($"owner-{Guid.CreateVersion7():N}");
        var clock = new QueueClock { Now = DateTimeOffset.UtcNow.AddSeconds(30) };
        var x = ResourcePoolName.Create("X");
        var y = ResourcePoolName.Create("Y");
        ServiceProvider Host(IServiceCollection registrations) =>
            BuildHost(registrations, partition, DurableResourcePoolDefinition.Create(x, 2, TimeSpan.FromHours(1)),
                DurableResourcePoolDefinition.Create(y, 2, TimeSpan.FromHours(1)));
        await using var host = Host(services());
        if (providerType is not null)
            await host.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(ct);
        await using var peer = Host(services());
        foreach (var actor in new[] { host, peer })
            EventStoreCertificationTests.SetClaimClock(actor.GetRequiredService<IWorkflowOutboxStore>(), clock.GetUtcNow);
        var events = peer.GetRequiredService<IWorkflowEventStore>();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
        var pools = host.GetRequiredService<IResourcePoolStore>();
        var governance = host.GetRequiredService<IDurableResourceGovernanceStore>();
        var blocker = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var held = Assert.Single((await pools.AcquireAsync(new(blocker, "block", [new("X", 2)], clock.Now, null), ct)).Tickets);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(x), ResourceLeaseRequirement.Require(y));
        var root = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        var a = (deadline ? root.CompleteWithin(TimeSpan.FromMinutes(2)) : root)
            .AcquireResources(request, body => body.Then<CountedStep>()).End().Build();
        var b = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .AcquireResources(request, body => body.Then<CountedStep>()).End().Build();
        var runtime = CreateRuntime(host, NullDurableResourceLeaseCertificationGate.Instance);
        runtime.RegisterDefinition(a);
        runtime.RegisterDefinition(b);
        var first = (await runtime.StartOrGetAsync<int, int>($"first-{partition}", a.DefinitionId, a.DefinitionVersion, 1, ct)).InstanceId;
        var second = (await runtime.StartOrGetAsync<int, int>($"second-{partition}", b.DefinitionId, b.DefinitionVersion, 2, ct)).InstanceId;
        var firstLease = await ObligationAsync(events, first, ct);
        var secondLease = await ObligationAsync(events, second, ct);
        var ids = new[] { first, second };
        var versions = new Dictionary<InstanceId, long>();
        foreach (var id in ids)
        {
            // A fresh reader has observed its queued position and drained any
            // wake from the initial enqueue. Only the racing operation can wake it.
            Assert.True(await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
            {
                var reader = Assert.IsType<ExecutionGrant>(
                    row.Take(Guid.NewGuid(), partition.Value, now, InstanceControl.None, driving: true));
                return row.Release(reader, now, false);
            }, ct));
            Assert.Null(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.RecoverAt, ct));
            versions.Add(id, (await events.LoadCheckpointAsync(id, ct)).Value.StreamVersion.Value);
        }
        var queue = (await pools.GetPoolAsync("X", ct)).Value.QueuedWaiters;
        Assert.Equal(ids, queue.Select(w => w.HolderInstanceId));
        var positions = queue.Select(w => w.WaiterId).ToArray();
        Assert.Equal(positions, (await pools.GetPoolAsync("Y", ct)).Value.QueuedWaiters.Select(w => w.WaiterId));
        Assert.Equal("Queued", firstLease.LeasePhase);
        Assert.Equal("Queued", secondLease.LeasePhase);
        Assert.NotEqual(firstLease.ProtectionToken, secondLease.ProtectionToken);
        var baseline = (await governance.LoadLatestAsync(partition, ct)).Version;

        async Task PresentStopAsync()
        {
            if (deadline)
            {
                clock.Now = Assert.IsType<DateTimeOffset>(await authority.UpdateAuthorityAsync(first.Value,
                    (row, _) => row.WorkflowDeadline, ct));
                // Persist the exact provider-time observation before the detached
                // writer rechecks its version vector, even under clock rollback.
                Assert.Equal(clock.Now, await authority.UpdateAuthorityAsync(first.Value,
                    (row, now) => row.Observe(now), ct));
                return;
            }

            // Commit only the control. Simulate a lost worker before the
            // workflow append, keeping the checkpoint vector exactly equal.
            var control = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(first.Value,
                (row, now) => row.Take(Guid.NewGuid(), partition.Value, now, InstanceControl.Cancellation), ct));
            Assert.Equal(InstanceControl.Cancellation, control.Control);
            Assert.True(await authority.UpdateAuthorityAsync(first.Value,
                (row, now) => row.Release(control, now, true), ct));
        }

        var probe = new AdmissionStoreProbe(governance);
        var attempts = new List<ResourceGovernanceAppendResult>();
        probe.BeforeAttempt = async (revision, cuts) =>
        {
            if (attempts.Count > 0) return;
            Assert.Null(GovernanceFence.Owner.Value);
            Assert.Equal(baseline, revision);
            Assert.Equal(versions.Count, cuts.Count);
            foreach (var id in ids) Assert.Equal(versions[id], cuts[id]);
            if (!reserveFirst) await PresentStopAsync();
        };
        probe.AfterAttempt = result => { attempts.Add(result); return Task.CompletedTask; };
        await using var writer = Host(services().AddSingleton<IDurableResourceGovernanceStore>(probe));
        EventStoreCertificationTests.SetClaimClock(writer.GetRequiredService<IWorkflowOutboxStore>(), clock.GetUtcNow);
        if (resize)
        {
            var manager = writer.GetRequiredService<IDurableResourcePoolManagement>();
            var resized = Assert.IsType<DurableResourcePoolResizeResult.Applied>(
                await manager.ResizeAsync(x, 4, ResourcePoolOperationId.Create("unblock"), ct));
            Assert.Equal(4, resized.Snapshot.ConfiguredCapacity);
        }
        else
        {
            var released = await writer.GetRequiredService<IResourcePoolStore>()
                .ReleaseAsync(new(blocker, "block", clock.Now), ct);
            Assert.Equal(held, Assert.Single(released.ReleasedTickets));
        }
        if (reserveFirst) await PresentStopAsync();
        Assert.Equal(reserveFirst ? 1 : 2, attempts.Count);
        if (!reserveFirst) Assert.IsType<ResourceGovernanceAppendResult.Conflict>(attempts[0]);
        Assert.IsType<ResourceGovernanceAppendResult.Committed>(attempts[^1]);
        Assert.Equal(baseline + 1, (await governance.LoadLatestAsync(partition, ct)).Version);
        var originals = new List<ResourcePoolTicket>();
        foreach (var name in new[] { "X", "Y" })
        {
            var pool = (await pools.GetPoolAsync(name, ct)).Value;
            var tickets = pool.HeldTickets.Where(t => !t.HolderInstanceId.Equals(blocker)).ToArray();
            if (reserveFirst)
            {
                Assert.Empty(pool.QueuedWaiters);
                var one = Assert.Single(tickets, t => t.HolderInstanceId.Equals(first));
                var two = Assert.Single(tickets, t => t.HolderInstanceId.Equals(second));
                Assert.Equal(2, tickets.Length);
                Assert.Equal(one.ProviderGeneration + 1, two.ProviderGeneration);
                originals.AddRange(tickets);
            }
            else
            {
                Assert.True(tickets.Length == 0, "A closed FIFO head must be withdrawn before a follower can receive either ticket.");
                Assert.Equal(positions, pool.QueuedWaiters.Select(w => w.WaiterId));
            }
        }
        foreach (var id in ids) Assert.Equal(versions[id], (await events.LoadCheckpointAsync(id, ct)).Value.StreamVersion.Value);
        Assert.Equal(0, host.GetRequiredService<CountedStep>().Calls);
        if (!reserveFirst) Assert.Contains(first.Value, await authority.DiscoverExpiredAsync(100, ct));
        // A holder key alone is not authority to withdraw or release.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pools.ReleaseAsync(new(first, firstLease.HolderKey!, clock.Now), ct));
        Assert.Equal(baseline + 1, (await governance.LoadLatestAsync(partition, ct)).Version);
        ProviderCommitBatch? last = null;
        var appendProbe = new DagEventStoreProbe { Inner = events, AfterAppend = batch => last = batch };
        var replacement = CreateRuntime(peer, NullDurableResourceLeaseCertificationGate.Instance, events: appendProbe);
        replacement.RegisterDefinition(a);
        replacement.RegisterDefinition(b);
        await replacement.DriveAsync(first, ct);
        var stopped = (await events.LoadCheckpointAsync(first, ct)).Value;
        Assert.Equal(deadline ? WorkflowInstanceStatus.TimedOut : WorkflowInstanceStatus.Cancelled, stopped.Status);
        Assert.Equal(0, peer.GetRequiredService<CountedStep>().Calls);
        var receipt = (await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(firstLease.ProtectionToken!), ct)).Value;
        Assert.Equal(originals.Where(t => t.HolderInstanceId.Equals(first)).OrderBy(t => t.PoolName),
            receipt.ReleasedTickets.OrderBy(t => t.PoolName));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pools.PurgeReleaseEvidenceAsync(first, ct));
        Assert.True((await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(firstLease.ProtectionToken!), ct)).HasValue);
        Assert.Contains(second.Value, await authority.DiscoverExpiredAsync(100, ct));
        var successor = new List<ResourcePoolTicket>();
        foreach (var name in new[] { "X", "Y" })
        {
            var pool = (await pools.GetPoolAsync(name, ct)).Value;
            Assert.Empty(pool.QueuedWaiters);
            Assert.DoesNotContain(pool.HeldTickets, t => t.HolderInstanceId.Equals(first));
            var ticket = Assert.Single(pool.HeldTickets, t => t.HolderInstanceId.Equals(second));
            if (reserveFirst) Assert.Contains(ticket, originals);
            successor.Add(ticket);
        }
        // A protected body can finish before the visit that releases its tickets.
        // Only continue from the follower's own committed wake after a yield.
        last = null;
        var finished = await ProtectedLeaseVisits.DriveAsync(replacement, second,
            peer.GetRequiredService<IWorkflowOutboxStore>(), () => last, ct);
        Assert.Equal(DurableSegmentOutcome.Terminal, finished.Outcome);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await events.LoadCheckpointAsync(second, ct)).Value.Status);
        Assert.Equal(1, peer.GetRequiredService<CountedStep>().Calls);
        var history = await events.LoadTailAsync(new(second), StreamVersion.Empty, ct);
        Assert.Equal(successor, Assert.Single(history.OfType<WorkflowResourcePoolAcquiredEvent>()).Tickets.OrderBy(t => t.PoolName));
        Assert.Equal(successor, Assert.Single(history.OfType<WorkflowResourcePoolReleasedEvent>()).Tickets.OrderBy(t => t.PoolName));
        Assert.Single(history.OfType<WorkflowStepCompletedEvent>(), step => step.StepPath == "root/1/lease/0");

        // Reusing the diagnostic holder string for an unscoped reservation
        // cannot erase the scoped receipt while its owner is retained.
        var alias = Assert.Single((await pools.AcquireAsync(new(first, firstLease.HolderKey!,
            [new("Y", 1)], clock.Now, null), ct)).Tickets);
        Assert.Equal(alias, Assert.Single((await pools.ReleaseAsync(new(first, firstLease.HolderKey!, clock.Now), ct)).ReleasedTickets));
        Assert.True((await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(firstLease.ProtectionToken!), ct)).HasValue);

        // Exercise the maintenance retirement transition and retry the purge.
        var secondToken = LeaseProtectionToken.Parse(secondLease.ProtectionToken!);
        Assert.True((await pools.GetReleaseEvidenceAsync(secondToken, ct)).HasValue);
        await authority.UpdateAuthorityAsync(first.Value, (row, now) =>
        {
            Assert.True(row.CanMaintain(now));
            row.Retire();
            return true;
        }, ct);
        var beforePurge = (await governance.LoadLatestAsync(partition, ct)).Version;
        await pools.PurgeReleaseEvidenceAsync(first, ct);
        await pools.PurgeReleaseEvidenceAsync(first, ct);
        Assert.Equal(beforePurge + 1, (await governance.LoadLatestAsync(partition, ct)).Version);
        Assert.False((await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(firstLease.ProtectionToken!), ct)).HasValue);
        Assert.True((await pools.GetReleaseEvidenceAsync(secondToken, ct)).HasValue);
    }
}
