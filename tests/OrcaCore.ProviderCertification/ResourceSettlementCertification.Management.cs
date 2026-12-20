using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    internal static async Task RunManagementAsync(Func<IServiceCollection> services, Type? providerType, ResourceManagementCertification.Case schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, schedule == ResourceManagementCertification.Case.QuarantineAge
                ? Case.FailedOutcomeQuarantinesBeforeMerge : Case.TerminationRetiresReadyAdmission, TimeSpan.FromHours(2),
            nestedLease: schedule is ResourceManagementCertification.Case.ActivePartial or ResourceManagementCertification.Case.ActiveEmpty);
        await f.InitializeAsync(providerType);
        var events = new ConfirmationEventView { Inner = f.EventStore };
        await using var reader = ManagementRoot(f, services, events);
        if (schedule == ResourceManagementCertification.Case.LegacyResizeReplay)
        { await ManagementLegacyResizeAsync(f, services, providerType); return; }
        if (schedule == ResourceManagementCertification.Case.AdmissionVisibility)
        { await ManagementAdmissionAsync(f, reader); return; }
        if (schedule == ResourceManagementCertification.Case.QuarantineAge)
        {
            await ManagementQuarantineAgeAsync(f, reader, events, services);
            foreach (var legacyMode in new[] { "absent", "explicit-null" })
            {
                await using var legacy = new Fixture(services, deadline.Token, Case.FailedOutcomeQuarantinesBeforeMerge, TimeSpan.FromHours(2));
                await legacy.InitializeAsync(providerType);
                var legacyEvents = new ConfirmationEventView { Inner = legacy.EventStore };
                await using var legacyReader = ManagementRoot(legacy, services, legacyEvents);
                await ManagementQuarantineAgeAsync(legacy, legacyReader, legacyEvents, services, legacyMode);
            }
            await ManagementWorkflowTimeoutStampAsync(services, providerType, deadline.Token);
            return;
        }
        var actor = f.Actor(); await PrepareRequiredAdmissionAsync(f, actor); await QueueRivalAsync(f);
        Assert.Equal(0, f.OwnerCalls); Assert.Empty(f.Physical);
        if (schedule == ResourceManagementCertification.Case.LatestHead)
        { await ManagementLatestHeadAsync(f, reader, services); return; }
        if (schedule == ResourceManagementCertification.Case.ReadCut)
        { await ManagementReadCutAsync(f, actor, services); return; }
        if (schedule == ResourceManagementCertification.Case.IntegrityViews)
        { await ManagementIntegrityAsync(f, actor, reader, events, services); return; }
        if (schedule == ResourceManagementCertification.Case.QuarantineSplitCache)
        { await ManagementSplitCacheAsync(f, actor, reader, events); return; }
        if (schedule is ResourceManagementCertification.Case.QuarantinePartial or ResourceManagementCertification.Case.QuarantineEmpty)
        { await ManagementQuarantineAsync(f, actor, reader, events, services, schedule); return; }
        if (schedule == ResourceManagementCertification.Case.PoolStateAndCreation)
        { await ManagementPoolStateAsync(f, actor, reader, services); return; }
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var first = await ReadManagementAsync(f, reader, token, "R07-full-view-before-cache-shape");
        AssertManagementGroup(first, f.Original, "R07.FullViewOriginalGroup:");
        if (schedule is ResourceManagementCertification.Case.ActivePartial or ResourceManagementCertification.Case.ActiveEmpty)
        {
            var cp = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(cp.Payload);
            var modified = envelope with { OwnedObligations = envelope.OwnedObligations.Select(row => row.ProtectionToken == token.Value
                ? row with { LeaseTickets = schedule == ResourceManagementCertification.Case.ActiveEmpty
                    ? [] : row.LeaseTickets.Where(ticket => ticket.PoolName == "X").ToArray() } : row).ToArray() };
            var w = await f.VersionAsync();
            Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
            {
                StreamId = new(f.Owner), ExpectedVersion = w,
                Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                    InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
                Checkpoint = cp with { Payload = modified.Serialize(), StreamVersion = new(w.Value + 1) }
            }, f.Ct)).IsSuccess);
            Assert.Equal(2, (await f.CheckpointAsync()).RuntimeState.ActiveResourceTickets.Count);
            Assert.Equal(schedule == ResourceManagementCertification.Case.ActiveEmpty ? 0 : 1,
                ConfirmationLease(await f.CheckpointAsync(), token).LeaseTickets.Count);
            Assert.NotNull(f.Lease.ScopeId); // Real routed child positive flank.
        }
        f.Clock.Advance(TimeSpan.FromHours(1)); await f.Pools.ExpireTicketsAsync(f.Clock.Now, f.Ct);
        var current = await f.TicketsAsync(f.Owner);
        Assert.Equal(f.Original.Select(row => row with { ReviewMarked = false }), current.Select(row => row with { ReviewMarked = false }));
        Assert.True(current.Single(row => row.PoolName == "X").ReviewMarked);
        Assert.False(current.Single(row => row.PoolName == "Y").ReviewMarked);
        await ReadManagementAsync(f, reader, token, "R07-active-current-review-and-membership",
            reviewedGroup: (current, "R07.FullOriginalGroupDisplayed:"));
        Assert.All(first.Tickets, row => Assert.False(row.ReviewMarked));
        Assert.Null(await reader.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(LeaseProtectionToken.Parse("R07-unknown"), f.Ct));
        Assert.Empty(events.FullReads);
    }

    private static ServiceProvider ManagementRoot(Fixture f, Func<IServiceCollection> services, IWorkflowEventStore events,
        bool reusePools = true, int creationY = 2, TimeSpan? reviewY = null, string nameY = "Y", IResourcePoolStore? queryPools = null,
        IDurableResourceGovernanceStore? queryGovernance = null, IWorkflowProjectionStore? queryProjections = null)
    {
        var collection = services().AddSingleton<TimeProvider>(f.Clock.TimeProvider);
        collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = f.Structured,
            ResourcePools = new DurableResourcePoolOptions { PartitionId = f.Partition, Pools =
                [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 1, TimeSpan.FromHours(1)),
                 DurableResourcePoolDefinition.Create(ResourcePoolName.Create(nameY), creationY, reviewY ?? TimeSpan.FromHours(2))] }
        });
        collection.AddSingleton(events).AddSingleton(queryProjections ?? f.ProjectionStore).AddSingleton(queryGovernance ?? f.Governance);
        if (reusePools) collection.AddSingleton(queryPools ?? f.Pools);
        return collection.BuildServiceProvider();
    }

    private static async Task<DurableResourceLeaseObligationSnapshot> ReadManagementAsync(Fixture f, ServiceProvider root,
        LeaseProtectionToken token, string phase, DurableResourceLeaseObligationStatus? expectedStatus = null,
        bool expectedOutstanding = true, ConfirmationEventView? observedEvents = null,
        (IReadOnlyList<ResourcePoolTicket> Tickets, string Marker)? reviewedGroup = null)
    {
        var w = await f.VersionAsync(); var cp = (await f.CheckpointAsync()).Payload;
        var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var payload = g.Record!.Payload.ToArray();
        var history = (await f.HistoryAsync()).Select(row => row.EventId).ToArray();
        var diagnostics = root.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        var beforeHistory = observedEvents?.FullReads.Count;
        var get = await diagnostics.GetAsync(token, f.Ct); Assert.NotNull(get);
        var afterGetHistory = observedEvents?.FullReads.Count;
        var all = new List<DurableResourceLeaseObligationSnapshot>();
        await foreach (var row in diagnostics.EnumerateOutstandingAsync(f.Ct)) all.Add(row);
        if (expectedOutstanding)
        {
            var listed = Assert.Single(all, row => row.ProtectionToken.Equals(token));
            Assert.Equal(JsonSerializer.Serialize(get), JsonSerializer.Serialize(listed));
        }
        else Assert.DoesNotContain(all, row => row.ProtectionToken.Equals(token));
        Assert.Equal(f.Owner, get.InstanceId); Assert.Equal(token, get.ProtectionToken);
        var checkpoint = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = Assert.Single(envelope.OwnedObligations, row => row.ProtectionToken == token.Value);
        Assert.Equal(lease.ObligationId, get.ObligationId); Assert.Equal(envelope.PlanBinding.DefinitionId, get.DefinitionId);
        Assert.Equal(envelope.PlanBinding.DefinitionVersion, get.DefinitionVersion);
        Assert.Equal(envelope.ContinueAsNewGeneration, get.Generation);
        Assert.Equal(lease.FiberId, get.FiberOccurrence); Assert.Equal(lease.ScopeId ?? "root", get.ScopeOccurrence);
        if (reviewedGroup is { } reviewed)
        {
            Assert.Equal("Held", lease.LeasePhase); // Only the governance ticket changed.
            AssertManagementGroup(get, reviewed.Tickets, reviewed.Marker);
            expectedStatus = DurableResourceLeaseObligationStatus.ReviewMarked;
        }
        Assert.True((expectedStatus ?? Enum.Parse<DurableResourceLeaseObligationStatus>(lease.LeasePhase!)) == get.Status,
            (expectedStatus == DurableResourceLeaseObligationStatus.PendingCommit ? "R07.NativeGReservationVisible:" : "R07.ObservedPhaseMatches:") + phase);
        Assert.Equal(lease.AcceptedConfirmationId, get.AcceptedConfirmationId?.Value);
        Assert.Equal(w, await f.VersionAsync()); Assert.Equal(cp, (await f.CheckpointAsync()).Payload);
        Assert.Equal(g.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(payload, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
        Assert.Equal(history, (await f.HistoryAsync()).Select(row => row.EventId));
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase, W = w.Value, G = g.Version,
            get, outstanding = all, original = f.Original, ownerCalls = f.OwnerCalls,
            historyReads = new { beforeHistory, afterGetHistory, afterOutstandingHistory = observedEvents?.FullReads.Count } }));
        await f.ObserveAsync(phase + "-raw-native");
        return get;
    }

    private static void AssertManagementGroup(DurableResourceLeaseObligationSnapshot snapshot, IReadOnlyList<ResourcePoolTicket> original, string marker)
    {
        var expected = original.OrderBy(row => row.PoolName).Select(row =>
            (row.TicketId.ToString("N"), row.PoolName, row.Count, row.ProviderGeneration, row.ReviewDeadline, row.ReviewMarked));
        var actual = snapshot.Tickets.OrderBy(row => row.Pool.Value).Select(row =>
            (row.TicketId, row.Pool.Value, row.Units, row.ProviderGeneration, (DateTimeOffset?)row.ReviewDeadline, row.ReviewMarked));
        Assert.True(expected.SequenceEqual(actual), marker + "Get and Outstanding must expose the complete immutable original group with matching current review facts");
    }

    private static async Task ManagementAdmissionAsync(Fixture f, ServiceProvider reader)
    {
        var b1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var b2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowB1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowB2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DurableResourceLeaseCommitBarrierFact? b2Fact = null;
        f.Finally.Add(() => { allowB1.TrySetResult(); allowB2.TrySetResult(); });
        f.Gate.OnFact = fact =>
        {
            if (f.Owner is null) f.Owner = fact.InstanceId;
            if (!f.Owner.Equals(fact.InstanceId)) return;
            if (fact.Barrier == DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted)
            { b1.TrySetResult(); allowB1.Task.WaitAsync(f.Ct).GetAwaiter().GetResult(); }
            if (fact.Barrier == DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted)
            { b2Fact = fact; b2.TrySetResult(); allowB2.Task.WaitAsync(f.Ct).GetAwaiter().GetResult(); }
        };
        var actor = f.Actor(); var prepared = Task.Run(() => PrepareRequiredAdmissionAsync(f, actor), f.Ct); f.Tasks.Add(prepared);
        try
        {
            await AwaitSignalAsync(f, b1.Task, prepared, "R07.B1ActualPendingBoundary");
            var cp = await f.CheckpointAsync(); var lease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(cp.Payload).OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
            var token = LeaseProtectionToken.Parse(lease.ProtectionToken!);
            Assert.Equal("Queued", lease.LeasePhase); Assert.Empty(await f.TicketsAsync(f.Owner));
            var queued = await ReadManagementAsync(f, reader, token, "R07-native-B1-queued-zero");
            Assert.Equal(DurableResourceLeaseObligationStatus.Queued, queued.Status); Assert.Empty(queued.Tickets);
            allowB1.TrySetResult(); await AwaitSignalAsync(f, b2.Task, prepared, "R07.B2ActualGovernanceBoundary");
            Assert.Equal(cp.StreamVersion, (await f.CheckpointAsync()).StreamVersion);
            Assert.Equal(cp.Payload, (await f.CheckpointAsync()).Payload);
            f.Original = await f.TicketsAsync(f.Owner); Assert.Equal(2, f.Original.Length);
            Assert.True(DurableLeaseGrantAuthority.IsCompleteGroup(f.Owner, lease, f.Original));
            var owner = new DurableResourceLeaseOwner(f.Owner, checked((int)DurableExecutionEnvelopeV2.Deserialize(cp.Payload).ContinueAsNewGeneration),
                lease.ObligationId, lease.FiberId, lease.ScopeId ?? "root", lease.HolderKey!, token.Value);
            var proof = await ((IDurableResourceLeaseOwnershipStore)f.Pools).ReadReservationAsync(owner, f.Original, cp.StreamVersion.Value, f.Ct);
            Assert.NotNull(proof); Assert.NotNull(b2Fact); Assert.Equal(owner, proof.Owner);
            Assert.Equal(cp.StreamVersion.Value, proof.WorkflowVersion); Assert.Equal(b2Fact.GovernanceVersion, proof.Position.Version);
            Assert.Equal(f.Original, proof.Tickets.OrderBy(row => row.PoolName));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-independent-native-B2-proof", proof, lease.LeaseRequirements, fact = b2Fact }));
            await QueueRivalAsync(f);
            var pending = await ReadManagementAsync(f, reader, token, "R07-native-B2-reserved-before-W-acquisition", DurableResourceLeaseObligationStatus.PendingCommit);
            Assert.True(pending.Status == DurableResourceLeaseObligationStatus.PendingCommit,
                "R07.NativeGReservationVisible: exact G reservation before W acquisition must be discoverable as PendingCommit, not empty Queued");
            AssertManagementGroup(pending, f.Original, "R07.PendingOriginalGroup:");
            var rival = DurableExecutionEnvelopeV2.Deserialize((await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Payload).OwnedObligations.Single(row => row.Kind == DurableOwnedObligationKind.Resource);
            var blocked = await reader.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(LeaseProtectionToken.Parse(rival.ProtectionToken!), f.Ct);
            Assert.NotNull(blocked); Assert.Equal(DurableResourceLeaseObligationStatus.Queued, blocked.Status); Assert.Empty(blocked.Tickets);
            Assert.Equal(0, f.OwnerCalls); allowB2.TrySetResult(); await prepared.WaitAsync(f.Ct);
            var held = await ReadManagementAsync(f, reader, token, "R07-native-after-activation");
            Assert.Equal(DurableResourceLeaseObligationStatus.Held, held.Status); AssertManagementGroup(held, f.Original, "R07.ActivatedOriginalGroup:");
        }
        finally { allowB1.TrySetResult(); allowB2.TrySetResult(); }
    }

    private static async Task ManagementPoolStateAsync(Fixture f, Actor actor, ServiceProvider reader, Func<IServiceCollection> services)
    {
        var management = reader.GetRequiredService<IDurableResourcePoolManagement>(); var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var list = await management.ListAsync(f.Ct);
        foreach (var name in new[] { "X", "Y" })
        {
            var ticket = f.Original.Single(row => row.PoolName == name); Assert.False(ticket.ReviewMarked);
            var pool = await management.GetAsync(ResourcePoolName.Create(name), f.Ct);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-before-review-pool-snapshot", name, expected = ticket, pool, listed = list.Single(row => row.Name.Value == name), G = before.Version }));
            Assert.True(pool.OldestReviewDeadline == ticket.ReviewDeadline,
                "R07.FutureReviewDeadlineVisible: the oldest held review deadline includes future unmarked tickets");
            Assert.Equal(ticket.Count, pool.ReservedUnits); Assert.Equal(0, pool.ResizeDebt); Assert.Equal(1, pool.QueuedRequestCount);
            Assert.Equal(pool, list.Single(row => row.Name.Value == name));
        }
        Assert.Equal(before.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        f.Clock.Advance(TimeSpan.FromHours(1)); await f.Pools.ExpireTicketsAsync(f.Clock.Now, f.Ct);
        var marked = await f.TicketsAsync(f.Owner);
        Assert.Equal(f.Original.Select(row => row with { ReviewMarked = false }), marked.Select(row => row with { ReviewMarked = false }));
        Assert.True(marked.Single(row => row.PoolName == "X").ReviewMarked); Assert.False(marked.Single(row => row.PoolName == "Y").ReviewMarked);
        foreach (var ticket in f.Original)
        {
            var pool = await management.GetAsync(ResourcePoolName.Create(ticket.PoolName), f.Ct);
            Assert.Equal(ticket.ReviewDeadline, pool.OldestReviewDeadline); Assert.Equal(ticket.Count, pool.ReservedUnits);
        }
        var y = ResourcePoolName.Create("Y"); var a = ResourcePoolOperationId.Create("r07-shrink-" + f.Partition.Value);
        var original = Assert.IsType<DurableResourcePoolResizeResult.Applied>(await management.ResizeAsync(y, 1, a, f.Ct));
        Assert.Equal(1, original.Snapshot.ResizeDebt); Assert.Equal(2, original.Snapshot.ReservedUnits);
        Assert.Equal(f.Original.Single(row => row.PoolName == "Y").ReviewDeadline, original.Snapshot.OldestReviewDeadline);
        await using var cold = ManagementRoot(f, services, f.EventStore, reusePools: false);
        var coldManager = cold.GetRequiredService<IDurableResourcePoolManagement>(); Assert.Equal(1, (await coldManager.GetAsync(y, f.Ct)).ConfiguredCapacity);
        await using var wrong = ManagementRoot(f, services, f.EventStore, reusePools: false, creationY: 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.GetRequiredService<IDurableResourcePoolManagement>().GetAsync(y, f.Ct).AsTask());
        await using var wrongReview = ManagementRoot(f, services, f.EventStore, reusePools: false, reviewY: TimeSpan.FromHours(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrongReview.GetRequiredService<IDurableResourcePoolManagement>().GetAsync(y, f.Ct).AsTask());
        await using var wrongName = ManagementRoot(f, services, f.EventStore, reusePools: false, nameY: "Z");
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrongName.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(f.Ct).AsTask());
        var b = ResourcePoolOperationId.Create("r07-upsize-" + f.Partition.Value);
        await coldManager.ResizeAsync(y, 3, b, f.Ct); Assert.Equal(original, await management.ResizeAsync(y, 1, a, f.Ct));
        Assert.Equal(3, (await management.GetAsync(y, f.Ct)).ConfiguredCapacity);
        var stable = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var invalid = ResourcePoolOperationId.Create("r07-invalid-" + f.Partition.Value);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => management.ResizeAsync(y, 0, invalid, f.Ct).AsTask());
        await Assert.ThrowsAsync<ResourcePoolNotConfiguredException>(() => management.GetAsync(ResourcePoolName.Create("absent"), f.Ct).AsTask());
        await Assert.ThrowsAsync<ResourcePoolNotConfiguredException>(() => management.ResizeAsync(ResourcePoolName.Create("absent"), 1, invalid, f.Ct).AsTask());
        Assert.Equal(stable.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(stable.Record!.Payload.ToArray(), (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
        Assert.IsType<DurableResourcePoolResizeResult.Applied>(await management.ResizeAsync(y, 3, invalid, f.Ct));
        Assert.Equal(0, f.OwnerCalls); Assert.Equal(1, actor.CommandRuntime.Admissions.Count);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
        { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
            f.Lease.HolderKey!, token, StopConfirmationId.Create("r07-pool-state-" + f.Partition.Value), f.Clock.Now), f.Ct));
        Assert.Empty(await f.TicketsAsync(f.Owner)); var promoted = await f.TicketsAsync(f.Rival); Assert.Equal(2, promoted.Length);
        foreach (var name in new[] { "X", "Y" })
        {
            var pool = await management.GetAsync(ResourcePoolName.Create(name), f.Ct); var ticket = promoted.Single(row => row.PoolName == name);
            Assert.Equal(name == "X" ? 1 : 3, pool.ConfiguredCapacity); Assert.Equal(ticket.Count, pool.ReservedUnits);
            Assert.Equal(0, pool.ResizeDebt); Assert.Equal(0, pool.QueuedRequestCount);
            Assert.Equal(f.Clock.Now.AddHours(name == "X" ? 1 : 2), ticket.ReviewDeadline);
            Assert.Equal(ticket.ReviewDeadline, pool.OldestReviewDeadline);
        }
        Assert.Equal(original, await management.ResizeAsync(y, 1, a, f.Ct)); // Keep A's saved pre-transfer response.
        Assert.Equal(1, original.Snapshot.ResizeDebt); Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls);
        await f.ObserveAsync("R07-pool-state-complete-current-and-original-response");
    }
}
