using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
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
    internal static async Task RunConfirmationAsync(Func<IServiceCollection> services, Type? providerType,
        ResourceConfirmationCertification.Case schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, Case.TerminationRetiresReadyAdmission, TimeSpan.FromHours(2),
            nestedLease: schedule == ResourceConfirmationCertification.Case.WrongStableTicket);
        await f.InitializeAsync(providerType);
        var actor = f.Actor();
        await PrepareRequiredAdmissionAsync(f, actor);
        Assert.Equal(1, actor.CommandRuntime.Admissions.Count);
        await QueueRivalAsync(f);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
        { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        Assert.Equal(0, actor.CommandRuntime.Admissions.Count);
        Assert.Equal(WorkflowInstanceStatus.Terminated, (await f.CheckpointAsync()).Status);
        await AssertQuarantinedAsync(f);
        Assert.Equal(0, f.OwnerCalls); Assert.Empty(f.Physical);
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
        var acquisition = Assert.Single((await f.HistoryAsync()).OfType<WorkflowResourcePoolAcquiredEvent>(),
            row => row.HolderKey == f.Lease.HolderKey);
        Assert.Equal(f.Original, acquisition.Tickets.OrderBy(row => row.PoolName));
        Assert.Equal(new[] { 2L, 1L }, f.Original.Select(row => row.ProviderGeneration));
        await f.ObserveAsync("R06-native-quarantine-before-historical-overlay");

        if (schedule is ResourceConfirmationCertification.Case.PartialReleased or ResourceConfirmationCertification.Case.PartialConfirmerRace or
            ResourceConfirmationCertification.Case.MatchingPartialReceipt or ResourceConfirmationCertification.Case.StartupGap or
            ResourceConfirmationCertification.Case.EmptyAlreadyConfirmed)
        {
            var checkpoint = await f.CheckpointAsync();
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            var modified = envelope with { OwnedObligations = envelope.OwnedObligations.Select(row =>
                row.ProtectionToken == token.Value ? row with { LeaseTickets = schedule == ResourceConfirmationCertification.Case.EmptyAlreadyConfirmed
                    ? [] : row.LeaseTickets.Where(ticket => ticket.PoolName == "X").ToArray() } : row).ToArray() };
            var expected = await f.VersionAsync();
            // The historical lexical cache is partial. The provider checkpoint binding is intact.
            var overlay = checkpoint with { Payload = modified.Serialize(), StreamVersion = new(expected.Value + 1) };
            Assert.True((await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
            {
                StreamId = new(f.Owner), ExpectedVersion = expected,
                Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                    InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
                Checkpoint = overlay, OwnerProtectedHead = ProtectedPosition.From(overlay)
            }, f.Ct)).IsSuccess);
            Assert.Equal(schedule == ResourceConfirmationCertification.Case.EmptyAlreadyConfirmed ? 0 : 1,
                ConfirmationLease(await f.CheckpointAsync(), token).LeaseTickets.Count);
            Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
            await f.ObserveAsync("R06-historical-partial-cache-native-W");
        }

        if (schedule == ResourceConfirmationCertification.Case.FullReleased)
        {
            f.Clock.Advance(TimeSpan.FromHours(1));
            await f.Pools.ExpireTicketsAsync(f.Clock.Now, f.Ct);
            var marked = await f.TicketsAsync(f.Owner);
            Assert.True(marked.Single(row => row.PoolName == "X").ReviewMarked);
            Assert.False(marked.Single(row => row.PoolName == "Y").ReviewMarked);
            await f.ObserveAsync("R06-one-pool-real-review-mark");
        }
        var pools = new ConfirmationPoolView(f.Pools, f, schedule == ResourceConfirmationCertification.Case.MatchingPartialReceipt);
        var events = new ConfirmationEventView { Inner = f.EventStore };
        await using var root = ConfirmationRoot(f, services, pools, events);
        var recovery = root.GetRequiredService<IDurableResourceLeaseRecovery>();
        var confirmation = StopConfirmationId.Create("r06-no-author-entry-" + f.Partition.Value);
        // Polling an active quarantine and its unrelated queued rival must not resolve histories.
        await root.GetRequiredService<OrcaCore.Engine.Durable.Driver.DurableResourceLeaseRecovery>().ReconcileReleaseGapsAsync(f.Owner, f.Ct);
        Assert.Empty(events.FullReads);
        if (schedule == ResourceConfirmationCertification.Case.PartialConfirmerRace)
            await ConfirmationRaceAsync(f, services, token, confirmation, inMemory: providerType is null);
        else if (schedule is ResourceConfirmationCertification.Case.EmptyAlreadyConfirmed or ResourceConfirmationCertification.Case.StartupGap)
        {
            Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
                f.Lease.HolderKey!, token, confirmation, f.Clock.Now), f.Ct));
            if (schedule == ResourceConfirmationCertification.Case.StartupGap)
            {
                var fresh = f.Actor(); var before = await f.VersionAsync();
                var started = await fresh.Runtime.StartOrGetAsync<string, State>(f.Partition.Value + "-A", f.OwnerDefinition.DefinitionId,
                    f.OwnerDefinition.DefinitionVersion, "owner", f.Ct);
                Assert.Equal(f.Owner, started.InstanceId);
                Assert.True((await f.VersionAsync()).Value > before.Value, "R06.StartupGapRepairsOriginalGroup: fresh StartOrGet must reconcile full original authority");
            }
            else Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await recovery.ConfirmProtectedWorkStoppedAsync(token, StopConfirmationId.Create("fresh-" + f.Partition.Value), f.Ct));
        }
        else if (schedule == ResourceConfirmationCertification.Case.WrongStableTicket)
            await ConfirmationMalformedAsync(f, recovery, pools, token, confirmation);
        else if (schedule == ResourceConfirmationCertification.Case.NoIndependentAuthority)
            await ConfirmationNoAuthorityAsync(f, recovery, events, token, confirmation);
        else Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
                await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        var genuine = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
        Assert.Equal(confirmation, genuine.ConfirmationId);
        Assert.Equal(f.Original.Select(ConfirmationTicket), genuine.ReleasedTickets.OrderBy(row => row.PoolName).Select(ConfirmationTicket));
        Assert.Empty(await f.TicketsAsync(f.Owner));
        Assert.Equal(2, (await f.TicketsAsync(f.Rival)).Length);
        foreach (var promoted in await f.TicketsAsync(f.Rival))
        {
            var original = f.Original.Single(row => row.PoolName == promoted.PoolName);
            Assert.NotEqual(original.TicketId, promoted.TicketId); Assert.NotEqual(original.HolderKey, promoted.HolderKey);
            Assert.Equal(original.Count, promoted.Count); Assert.Equal(original.ProviderGeneration + 1, promoted.ProviderGeneration);
        }
        await f.ObserveAsync("R06-after-real-G-confirmation-and-W-publication");
        var retained = ConfirmationLease(await f.CheckpointAsync(), token);
        if (schedule == ResourceConfirmationCertification.Case.MatchingPartialReceipt)
        {
            Assert.Equal(1, pools.DecoratedReads);
            Assert.True(retained.LeasePhase == "Quarantined" && retained.AcceptedConfirmationId is null,
                "R06.PartialReceiptCannotSelfAuthenticate: a partial cache and matching partial receipt cannot close the independent original X+Y grant");
            pools.Partial = false;
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await recovery.ConfirmProtectedWorkStoppedAsync(token, StopConfirmationId.Create("repair-" + f.Partition.Value), f.Ct));
            retained = ConfirmationLease(await f.CheckpointAsync(), token);
        }
        Assert.True(retained.LeasePhase == "Released" && retained.AcceptedConfirmationId == confirmation.Value,
            "R06.CompleteOriginalGrantCloses: the genuine full original X+Y receipt must close the terminal occurrence despite a partial lexical cache");
        Assert.True(f.Original.Select(ConfirmationTicket).SequenceEqual(retained.LeaseTickets.OrderBy(row => row.PoolName)
            .Select(row => (row.TicketId, row.PoolName, row.Units, row.ProviderGeneration))),
            "R06.ReleasedFactsComplete: a Released tombstone must retain the full independently established original group");
        var diagnostic = await root.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(token, f.Ct);
        Assert.NotNull(diagnostic);
        Assert.Equal(confirmation, diagnostic.AcceptedConfirmationId); Assert.Equal(2, diagnostic.Tickets.Count);
        Assert.Equal(f.Owner, diagnostic.InstanceId); Assert.Equal(f.Lease.FiberId, diagnostic.FiberOccurrence);
        Assert.Equal(f.Lease.ScopeId ?? "root", diagnostic.ScopeOccurrence); Assert.Equal(token, diagnostic.ProtectionToken);
        Assert.Equal(genuine.ReleasedTickets.OrderBy(row => row.PoolName).Select(row =>
                (row.TicketId.ToString("N"), row.PoolName, row.Count, row.ProviderGeneration, row.ReviewDeadline, row.ReviewMarked)),
            diagnostic.Tickets.OrderBy(row => row.Pool.Value).Select(row =>
                (row.TicketId, row.Pool.Value, row.Units, row.ProviderGeneration, (DateTimeOffset?)row.ReviewDeadline, row.ReviewMarked)));
        var w = await f.VersionAsync(); var g = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        var payload = (await f.CheckpointAsync()).Payload;
        var history = JsonSerializer.Serialize(await f.HistoryAsync());
        var governance = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray();
        events.FullReads.Clear();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        Assert.Equal(w, await f.VersionAsync()); Assert.Equal(g, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(payload, (await f.CheckpointAsync()).Payload);
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(governance, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
        Assert.Empty(events.FullReads);
        Assert.Equal(token, (await f.Pools.GetConfirmationBindingAsync(confirmation, f.Ct)).Value);
        var rival = f.Actor();
        for (var turn = 0; turn < 16 && (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
            await rival.Runtime.DriveAsync(f.Rival, f.Ct);
        Assert.Equal(1, f.RivalCalls); Assert.Equal(0, f.OwnerCalls);
        await f.ObserveAsync("R06-final-exact-repair-and-rival-physical-completion");
    }

    private static DurableOwnedObligationState ConfirmationLease(CheckpointWrite checkpoint, LeaseProtectionToken token) =>
        Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations, row => row.ProtectionToken == token.Value);
    private static (string, string, int, long) ConfirmationTicket(ResourcePoolTicket row) =>
        (row.TicketId.ToString("N"), row.PoolName, row.Count, row.ProviderGeneration);

    private sealed class ConfirmationPoolView(IResourcePoolStore inner, Fixture f, bool partial) : IResourcePoolStore
    {
        internal bool Partial = partial;
        internal int DecoratedReads;
        internal Func<ResourcePoolReleaseEvidence, ResourcePoolReleaseEvidence>? Rewrite;
        internal ResourcePoolStopConfirmationStatus? LastConfirmationStatus;
        public Task UpsertPoolAsync(ResourcePoolDefinition definition, CancellationToken ct) => inner.UpsertPoolAsync(definition, ct);
        public Task<ResourcePoolAcquireResult> AcquireAsync(ResourcePoolAcquireRequest request, CancellationToken ct) => inner.AcquireAsync(request, ct);
        public Task<ResourcePoolReleaseResult> ReleaseAsync(ResourcePoolReleaseRequest request, CancellationToken ct) => inner.ReleaseAsync(request, ct);
        public Task<Option<ResourcePoolSnapshot>> GetPoolAsync(string pool, CancellationToken ct) => inner.GetPoolAsync(pool, ct);
        public Task<IReadOnlyList<ResourcePoolSnapshot>> ListPoolsAsync(CancellationToken ct) => inner.ListPoolsAsync(ct);
        public Task<ResourcePoolExpiryResult> ExpireTicketsAsync(DateTimeOffset now, CancellationToken ct) => inner.ExpireTicketsAsync(now, ct);
        public Task<Option<LeaseProtectionToken>> GetConfirmationBindingAsync(StopConfirmationId id, CancellationToken ct = default) => inner.GetConfirmationBindingAsync(id, ct);
        public async Task<ResourcePoolStopConfirmationStatus> ConfirmAndReleaseAsync(ResourcePoolStopConfirmationRequest request, CancellationToken ct = default)
        {
            var result = await inner.ConfirmAndReleaseAsync(request, ct); LastConfirmationStatus = result; return result;
        }
        public Task PurgeReleaseEvidenceAsync(InstanceId instance, CancellationToken ct = default) => inner.PurgeReleaseEvidenceAsync(instance, ct);
        public async Task<Option<ResourcePoolReleaseEvidence>> GetReleaseEvidenceAsync(LeaseProtectionToken token, CancellationToken ct = default)
        {
            var actual = await inner.GetReleaseEvidenceAsync(token, ct);
            if (!actual.HasValue || (!Partial && Rewrite is null) || token.Value != f.Lease.ProtectionToken) return actual;
            Assert.Equal("Quarantined", ConfirmationLease(await f.CheckpointAsync(), token).LeasePhase);
            Interlocked.Increment(ref DecoratedReads);
            var shown = Rewrite is { } rewrite ? rewrite(actual.Value) : actual.Value with
                { ReleasedTickets = actual.Value.ReleasedTickets.Where(row => row.PoolName == "X").ToArray() };
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R06-synthetic-receipt-view", actual = actual.Value, shown }));
            return Option<ResourcePoolReleaseEvidence>.Some(shown);
        }
    }
}
