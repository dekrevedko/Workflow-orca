using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ManagementSplitCacheAsync(Fixture f, Actor actor, ServiceProvider reader, ConfirmationEventView events)
    {
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
        { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        var cp = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(cp.Payload);
        var lease = ConfirmationLease(cp, token); Assert.Equal("Quarantined", lease.LeasePhase);
        Assert.Empty(cp.RuntimeState.ActiveResourceTickets); Assert.All(await f.TicketsAsync(f.Owner), row => Assert.False(row.ReviewMarked));
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
        var x = lease.LeaseTickets.Single(row => row.PoolName == "X"); var y = lease.LeaseTickets.Single(row => row.PoolName == "Y");
        var split = lease with { LeaseTickets = [x,
            y with { TicketId = Guid.CreateVersion7().ToString("N"), Units = 1 },
            y with { TicketId = Guid.CreateVersion7().ToString("N"), Units = 1 }] };
        var modified = envelope with { OwnedObligations = envelope.OwnedObligations.Select(row => row.ProtectionToken == token.Value ? split : row).ToArray() };
        Assert.All(split.LeaseTickets, row => Assert.False(row.ReviewMarked));
        var w = await f.VersionAsync();
        Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = new(f.Owner), ExpectedVersion = w,
            Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
            Checkpoint = cp with { Payload = modified.Serialize(), StreamVersion = new(w.Value + 1) }
        }, f.Ct)).IsSuccess);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            { phase = "R07-unmarked-native-Q-split-cache", split, originalW = f.Original, actualG = await f.TicketsAsync(f.Owner), receipt = false }));
        var observed = await ReadManagementAsync(f, reader, token, "R07-split-cache-native-unmarked-no-receipt", observedEvents: events);
        AssertManagementGroup(observed, f.Original, "R07.SplitCacheRequiresOriginalGroup:");
        Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls); Assert.Empty(f.Physical);
    }

    private static async Task ManagementQuarantineAsync(Fixture f, Actor actor, ServiceProvider reader,
        ConfirmationEventView events, Func<IServiceCollection> services, ResourceManagementCertification.Case schedule)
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
        // The historical lexical cache is partial. The provider checkpoint binding is intact.
        var overlay = cp with { Payload = modified.Serialize(), StreamVersion = new(w.Value + 1) };
        Assert.True((await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = new(f.Owner), ExpectedVersion = w,
            Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
            Checkpoint = overlay, OwnerProtectedHead = ProtectedPosition.From(overlay)
        }, f.Ct)).IsSuccess);
        Assert.Empty((await f.CheckpointAsync()).RuntimeState.ActiveResourceTickets);
        Assert.Equal(schedule == ResourceManagementCertification.Case.QuarantineEmpty ? 0 : 1,
            ConfirmationLease(await f.CheckpointAsync(), token).LeaseTickets.Count);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            { phase = "R07-Q-mark-sources-before-query", currentG = marked, originalW = acquired.Tickets, lexicalW = modified.OwnedObligations }));

        var before = await ReadManagementAsync(f, reader, token, "R07-detached-before-G-release", observedEvents: events);
        AssertManagementGroup(before, marked, "R07.DetachedOriginalGroupDisplayed:");
        Assert.Null(before.AcceptedConfirmationId);
        await ManagementUnavailableOriginalAsync(f, reader, events, token, marked, "before-native-G-release");

        var checkpoint = await f.CheckpointAsync(); var oldW = await f.VersionAsync();
        var oldG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var heldPoolSample = await f.Pools.ListPoolsAsync(f.Ct);
        Assert.Equal(marked, heldPoolSample.SelectMany(pool => pool.HeldTickets)
            .Where(row => row.HolderInstanceId.Equals(f.Owner)).OrderBy(row => row.PoolName));
        var winner = StopConfirmationId.Create("r07-detached-winner-" + f.Partition.Value);
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
            f.Lease.HolderKey!, token, winner, f.Clock.Now), f.Ct));
        var released = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
        Assert.Equal(f.Owner, released.HolderInstanceId); Assert.Equal(f.Lease.HolderKey, released.HolderKey); Assert.Equal(token, released.ProtectionToken);
        Assert.Equal(winner, released.ConfirmationId); Assert.Equal(marked, released.ReleasedTickets.OrderBy(row => row.PoolName));
        Assert.Equal(oldG.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(oldW, await f.VersionAsync()); Assert.Equal(checkpoint.Payload, (await f.CheckpointAsync()).Payload);
        Assert.Empty(await f.TicketsAsync(f.Owner)); var rival = await f.TicketsAsync(f.Rival); Assert.Equal(2, rival.Length);
        var rivalLease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Payload)
            .OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        Assert.Equal(new[] { "X", "Y" }, rival.Select(row => row.PoolName));
        Assert.Equal(rivalLease.LeaseRequirements.OrderBy(row => row.PoolName), rival.Select(row => new ResourcePoolRequirement(row.PoolName, row.Count)));
        Assert.Equal(2, rival.Select(row => row.TicketId).Distinct().Count());
        foreach (var actual in rival)
        {
            var original = f.Original.Single(row => row.PoolName == actual.PoolName);
            Assert.DoesNotContain(f.Original, row => row.TicketId == actual.TicketId); Assert.Equal(original.Count, actual.Count);
            Assert.Equal(original.ProviderGeneration + 1, actual.ProviderGeneration); Assert.NotEqual(original.HolderKey, actual.HolderKey);
            Assert.Equal(f.Rival, actual.HolderInstanceId); Assert.Equal(rivalLease.HolderKey, actual.HolderKey);
            Assert.Equal(rivalLease.FiberId, actual.FiberId?.Value); Assert.Equal(rivalLease.ScopeId, actual.ScopeId?.Value);
        }
        using (var raw = JsonDocument.Parse((await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload))
        {
            var rows = raw.RootElement.GetProperty("State").GetProperty("Tickets").EnumerateArray()
                .Where(row => row.GetProperty("InstanceId").GetString() == f.Rival.ToString()).ToArray();
            Assert.Equal(2, rows.Length); Assert.All(rows, row => Assert.Equal(rivalLease.ProtectionToken, row.GetProperty("ProtectionToken").GetString()));
        }
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-Q-receipt-mark-source-after-native-transfer", released, rival }));
        var gap = await ReadManagementAsync(f, reader, token, "R07-detached-G-released-W-still-Q", observedEvents: events);
        AssertManagementGroup(gap, marked, "R07.DetachedOriginalGroupAfterTransfer:"); Assert.Null(gap.AcceptedConfirmationId);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(gap));
        AssertManagementGroup(before, marked, "R07.DetachedSnapshotRemainsDetached:");
        var fullReads = events.FullReads.Count;
        Assert.Null(await reader.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(LeaseProtectionToken.Parse("r07-detached-unknown"), f.Ct));
        Assert.Equal(fullReads, events.FullReads.Count); Assert.All(events.FullReads, instance => Assert.Equal(f.Owner, instance));
        await ManagementUnavailableOriginalAsync(f, reader, events, token, marked, "after-native-G-release-with-genuine-receipt");

        // Restore a native complete cache with no review marks: only the validated receipt can now supply X=true.
        var complete = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload) with
        {
            OwnedObligations = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations.Select(row => row.ProtectionToken == token.Value
                ? row with { LeaseTickets = f.Original.Select(ticket => new DurableLeaseTicketState
                {
                    TicketId = ticket.TicketId.ToString("N"), PoolName = ticket.PoolName, Units = ticket.Count,
                    ProviderGeneration = ticket.ProviderGeneration, ReviewDeadline = ticket.ReviewDeadline, ReviewMarked = false
                }).ToArray() } : row).ToArray()
        };
        Assert.All(acquired.Tickets, row => Assert.False(row.ReviewMarked));
        Assert.All(ConfirmationLease(checkpoint with { Payload = complete.Serialize() }, token).LeaseTickets, row => Assert.False(row.ReviewMarked));
        Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = new(f.Owner), ExpectedVersion = oldW,
            Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
            Checkpoint = checkpoint with { Payload = complete.Serialize(), StreamVersion = new(oldW.Value + 1) }
        }, f.Ct)).IsSuccess);
        var publicationBase = await f.VersionAsync(); Assert.Equal(oldW.Value + 1, publicationBase.Value);
        Assert.Empty(await f.TicketsAsync(f.Owner));
        try
        {
            events.History = _ => [];
            var priorG = new ManagementReceiptView(f.Pools, token) { PoolSample = heldPoolSample };
            await using var legacyReader = ManagementRoot(f, services, events, queryPools: priorG);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
                { phase = "R07-controlled-retained-earlier-G-sample", sampleG = oldG.Version, currentG = oldG.Version + 1, heldPoolSample }));
            var legacy = await ReadManagementAsync(f, legacyReader, token, "R07-complete-known-cache-unavailable-original", observedEvents: events);
            AssertManagementGroup(legacy, f.Original, "R07.CompleteLegacyRetainsOnlyKnownMarks:"); Assert.Null(legacy.AcceptedConfirmationId);
        }
        finally { events.History = null; }
        var malformed = new ManagementReceiptView(f.Pools, token)
        {
            Rewrite = value => value with { ReleasedTickets = value.ReleasedTickets.Select(ticket => ticket.PoolName == "Y"
                ? ticket with { ExpiresAt = (ticket.ExpiresAt ?? ticket.AcquiredAt).AddTicks(1), ReviewMarked = true } : ticket).ToArray() }
        };
        await using (var invalidReader = ManagementRoot(f, services, events, queryPools: malformed))
        {
            var rejected = await ReadManagementAsync(f, invalidReader, token, "R07-Q-malformed-full-receipt-cannot-enrich", observedEvents: events);
            AssertManagementGroup(rejected, f.Original, "R07.MalformedReceiptCannotEnrichMarks:"); Assert.Null(rejected.AcceptedConfirmationId);
            Assert.Equal(2, malformed.DecoratedReads);
        }
        var completeGap = await ReadManagementAsync(f, reader, token, "R07-complete-Q-cache-receipt-only-X-mark", observedEvents: events);
        AssertManagementGroup(completeGap, marked, "R07.CompleteCacheUsesOnlyValidatedReceiptMarks:"); Assert.Null(completeGap.AcceptedConfirmationId);
        Assert.All(ConfirmationLease(await f.CheckpointAsync(), token).LeaseTickets, row => Assert.False(row.ReviewMarked));
        var publicationHistory = await f.HistoryAsync();

        var recovery = reader.GetRequiredService<IDurableResourceLeaseRecovery>();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await recovery.ConfirmProtectedWorkStoppedAsync(token,
            StopConfirmationId.Create("r07-distinct-loser-" + f.Partition.Value), f.Ct));
        Assert.Equal(publicationBase.Value + 1, (await f.VersionAsync()).Value);
        var afterPublication = await f.HistoryAsync(); Assert.Equal(publicationHistory.Count + 1, afterPublication.Count);
        Assert.Equal(publicationHistory.Select(row => row.EventId), afterPublication.Take(publicationHistory.Count).Select(row => row.EventId));
        Assert.IsType<WorkflowExecutionPositionChangedEvent>(Assert.Single(afterPublication.Skip(publicationHistory.Count)));
        var tombstone = ConfirmationLease(await f.CheckpointAsync(), token);
        Assert.Equal("Released", tombstone.LeasePhase); Assert.Equal(winner.Value, tombstone.AcceptedConfirmationId);
        Assert.Equal(marked.Select(row => (row.TicketId.ToString("N"), row.PoolName, row.Count, row.ProviderGeneration, row.ReviewDeadline, row.ReviewMarked)),
            tombstone.LeaseTickets.OrderBy(row => row.PoolName).Select(row => (row.TicketId, row.PoolName, row.Units, row.ProviderGeneration, row.ReviewDeadline, row.ReviewMarked)));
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

    private static async Task ManagementUnavailableOriginalAsync(Fixture f, ServiceProvider reader, ConfirmationEventView events,
        LeaseProtectionToken token, IReadOnlyList<ResourcePoolTicket> expected, string cut)
    {
        var diagnostics = reader.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        foreach (var variant in new[] { "missing-prefix", "duplicate-acquisition", "provider-io" })
        {
            var checkpoint = await f.CheckpointAsync(); var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var originalHistory = await f.HistoryAsync(); var beforeReads = events.FullReads.Count;
            try
            {
                events.History = actual =>
                {
                    if (variant == "provider-io") throw new IOException("R07 controlled selected history I/O failure.");
                    if (variant == "missing-prefix") return actual.Take(actual.Count - 1).ToArray();
                    var duplicate = actual.ToArray(); var index = Array.FindLastIndex(duplicate, row => row is WorkflowExecutionPositionChangedEvent);
                    Assert.True(index >= 0); var acquired = Assert.Single(actual.OfType<WorkflowResourcePoolAcquiredEvent>(), row => row.HolderKey == f.Lease.HolderKey);
                    duplicate[index] = acquired with { EventId = EventId.Create(Guid.CreateVersion7().ToString()) };
                    return duplicate;
                };
                var getError = await Record.ExceptionAsync(async () => { _ = await diagnostics.GetAsync(token, f.Ct); });
                var afterGetReads = events.FullReads.Count; var emitted = false;
                await using var enumerator = diagnostics.EnumerateOutstandingAsync(f.Ct).GetAsyncEnumerator(f.Ct);
                var enumerationError = await Record.ExceptionAsync(async () => { emitted = await enumerator.MoveNextAsync(); });
                var expectedError = variant == "provider-io" ? "R07 controlled selected history I/O failure." :
                    "A resource lease diagnostic has incomplete original grant evidence.";
                Assert.True(getError?.Message == expectedError && enumerationError?.Message == expectedError && !emitted &&
                    (variant == "provider-io" ? getError is IOException && enumerationError is IOException :
                        getError is InvalidOperationException && enumerationError is InvalidOperationException),
                    "R07.UnavailableOriginalFailsVisibly:" + cut + ":" + variant);
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = "R07-unavailable-original-native-query-flank", cut, variant, checkpoint.StreamVersion, G = g.Version,
                    beforeReads, afterGetReads, afterEnumerationReads = events.FullReads.Count, emitted,
                    getError = getError?.Message, enumerationError = enumerationError?.Message
                }));
            }
            finally { events.History = null; }
            Assert.Equal(checkpoint.StreamVersion, (await f.CheckpointAsync()).StreamVersion); Assert.Equal(checkpoint.Payload, (await f.CheckpointAsync()).Payload);
            Assert.Equal(g.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Equal(g.Record!.Payload.ToArray(), (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
            Assert.Equal(originalHistory.Select(row => row.EventId), (await f.HistoryAsync()).Select(row => row.EventId));
            var ordinary = await ReadManagementAsync(f, reader, token, "R07-restored-original-after-" + cut + "-" + variant, observedEvents: events);
            AssertManagementGroup(ordinary, expected, "R07.RestoredOriginalQueryPasses:");
        }
    }
}
