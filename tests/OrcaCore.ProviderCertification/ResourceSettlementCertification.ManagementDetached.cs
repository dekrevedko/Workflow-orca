using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ManagementQuarantineAsync(Fixture f, Actor actor, ServiceProvider reader,
        ConfirmationEventView events, ResourceManagementCertification.Case schedule)
    {
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        f.Clock.Advance(TimeSpan.FromHours(1)); await f.Pools.ExpireTicketsAsync(f.Clock.Now, f.Ct);
        var marked = await f.TicketsAsync(f.Owner);
        Assert.Equal(f.Original.Select(row => row with { ReviewMarked = false }), marked.Select(row => row with { ReviewMarked = false }));
        Assert.True(marked.Single(row => row.PoolName == "X").ReviewMarked); Assert.False(marked.Single(row => row.PoolName == "Y").ReviewMarked);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
        { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        Assert.Equal(0, actor.CommandRuntime.Admissions.Count); Assert.Equal(WorkflowInstanceStatus.Terminated, (await f.CheckpointAsync()).Status);
        var quarantined = ConfirmationLease(await f.CheckpointAsync(), token);
        Assert.Equal("Quarantined", quarantined.LeasePhase); Assert.Null(quarantined.AcceptedConfirmationId);
        Assert.Equal(f.Lease.ObligationId, quarantined.ObligationId); Assert.Equal(f.Lease.HolderKey, quarantined.HolderKey);
        Assert.Equal(f.Lease.FiberId, quarantined.FiberId); Assert.Equal(f.Lease.ScopeId, quarantined.ScopeId);
        Assert.Equal(f.Lease.LeaseRequirements, quarantined.LeaseRequirements);
        Assert.Equal(f.Original.Select(row => row.TicketId.ToString("N")), quarantined.LeaseTickets.OrderBy(row => row.PoolName).Select(row => row.TicketId));
        Assert.Empty((await f.CheckpointAsync()).RuntimeState.ActiveResourceTickets); Assert.Empty(await f.TicketsAsync(f.Rival));
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
        var acquired = Assert.Single((await f.HistoryAsync()).OfType<WorkflowResourcePoolAcquiredEvent>(), row => row.HolderKey == f.Lease.HolderKey);
        Assert.Equal(f.Original, acquired.Tickets.OrderBy(row => row.PoolName));
        await f.ObserveAsync("R07-native-Q-full-original-before-overlay");

        var cp = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(cp.Payload);
        var modified = envelope with { OwnedObligations = envelope.OwnedObligations.Select(row => row.ProtectionToken == token.Value
            ? row with { LeaseTickets = schedule == ResourceManagementCertification.Case.QuarantineEmpty ? [] :
                row.LeaseTickets.Where(ticket => ticket.PoolName == "X").Select(ticket => ticket with
                { ReviewMarked = marked.Single(actual => actual.TicketId.ToString("N") == ticket.TicketId).ReviewMarked }).ToArray() }
            : row).ToArray() };
        var w = await f.VersionAsync();
        Assert.True((await f.EventStore.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(f.Owner), ExpectedVersion = w,
            Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
            Checkpoint = cp with { Payload = modified.Serialize(), StreamVersion = new(w.Value + 1) }
        }, f.Ct)).IsSuccess);
        Assert.Empty((await f.CheckpointAsync()).RuntimeState.ActiveResourceTickets);
        Assert.Equal(schedule == ResourceManagementCertification.Case.QuarantineEmpty ? 0 : 1,
            ConfirmationLease(await f.CheckpointAsync(), token).LeaseTickets.Count);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            { phase = "R07-Q-mark-sources-before-query", currentG = marked, originalW = acquired.Tickets, lexicalW = modified.OwnedObligations }));

        var before = await ReadManagementAsync(f, reader, token, "R07-detached-before-G-release", observedEvents: events);
        AssertManagementGroup(before, marked, "R07.DetachedOriginalGroupDisplayed:");
        Assert.Null(before.AcceptedConfirmationId);

        var checkpoint = await f.CheckpointAsync(); var oldW = await f.VersionAsync();
        var oldG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var winner = StopConfirmationId.Create("r07-detached-winner-" + f.Partition.Value);
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
            f.Lease.HolderKey!, token, winner, f.Clock.Now), f.Ct));
        var released = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
        Assert.Equal(winner, released.ConfirmationId); Assert.Equal(marked, released.ReleasedTickets.OrderBy(row => row.PoolName));
        Assert.Equal(oldG.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(oldW, await f.VersionAsync()); Assert.Equal(checkpoint.Payload, (await f.CheckpointAsync()).Payload);
        Assert.Empty(await f.TicketsAsync(f.Owner)); var rival = await f.TicketsAsync(f.Rival); Assert.Equal(2, rival.Length);
        foreach (var actual in rival)
        {
            var original = f.Original.Single(row => row.PoolName == actual.PoolName);
            Assert.NotEqual(original.TicketId, actual.TicketId); Assert.Equal(original.Count, actual.Count);
            Assert.Equal(original.ProviderGeneration + 1, actual.ProviderGeneration); Assert.NotEqual(original.HolderKey, actual.HolderKey);
        }
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-Q-receipt-mark-source-after-native-transfer", released, rival }));
        var gap = await ReadManagementAsync(f, reader, token, "R07-detached-G-released-W-still-Q", observedEvents: events);
        AssertManagementGroup(gap, marked, "R07.DetachedOriginalGroupAfterTransfer:"); Assert.Null(gap.AcceptedConfirmationId);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(gap));
        AssertManagementGroup(before, marked, "R07.DetachedSnapshotRemainsDetached:");
        var fullReads = events.FullReads.Count;
        Assert.Null(await reader.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(LeaseProtectionToken.Parse("r07-detached-unknown"), f.Ct));
        Assert.Equal(fullReads, events.FullReads.Count); Assert.All(events.FullReads, instance => Assert.Equal(f.Owner, instance));

        var recovery = reader.GetRequiredService<IDurableResourceLeaseRecovery>();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await recovery.ConfirmProtectedWorkStoppedAsync(token,
            StopConfirmationId.Create("r07-distinct-loser-" + f.Partition.Value), f.Ct));
        Assert.Equal(oldW.Value + 1, (await f.VersionAsync()).Value);
        Assert.Equal(oldG.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        var settled = await ReadManagementAsync(f, reader, token, "R07-detached-confirmed-Released-Get-only",
            expectedOutstanding: false, observedEvents: events);
        Assert.Equal(DurableResourceLeaseObligationStatus.Released, settled.Status); Assert.Equal(winner, settled.AcceptedConfirmationId);
        AssertManagementGroup(settled, marked, "R07.DetachedReleasedRetainsFullGroup:");
        var settledW = await f.VersionAsync();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await recovery.ConfirmProtectedWorkStoppedAsync(token, winner, f.Ct));
        Assert.Equal(settledW, await f.VersionAsync()); Assert.Equal(oldG.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(rival, await f.TicketsAsync(f.Rival)); Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls); Assert.Empty(f.Physical);
        await f.ObserveAsync("R07-detached-all-current-assertions-complete");
    }
}
