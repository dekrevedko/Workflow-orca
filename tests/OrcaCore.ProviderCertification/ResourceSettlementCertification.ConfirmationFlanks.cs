using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Hosting.Tests;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static ServiceProvider ConfirmationRoot(Fixture f, Func<IServiceCollection> services,
        IResourcePoolStore? pools, IWorkflowEventStore events, IDurableResourceGovernanceStore? governance = null)
    {
        var collection = services().AddSingleton<TimeProvider>(f.Clock.TimeProvider);
        collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = f.Structured,
            ResourcePools = new DurableResourcePoolOptions { PartitionId = f.Partition, Pools =
                [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 1, TimeSpan.FromHours(1)),
                 DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(2))] }
        });
        collection.AddSingleton(events).AddSingleton<IWorkflowProjectionStore>(f.ProjectionStore)
            .AddSingleton<IDurableResourceGovernanceStore>(governance ?? f.Governance);
        if (pools is not null) collection.AddSingleton(pools);
        else
        {
            var descriptor = collection.Last(row => row.ServiceType == typeof(IResourcePoolStore));
            collection.AddSingleton<IResourcePoolStore>(sp => new ConfirmationPoolView(
                (IResourcePoolStore)descriptor.ImplementationFactory!(sp), f, false));
        }
        return collection.BuildServiceProvider();
    }

    private sealed class ConfirmationEventView : DagEventStoreProbe, IWorkflowEventStore
    {
        internal readonly ConcurrentQueue<InstanceId> FullReads = new();
        internal Func<IReadOnlyList<WorkflowEvent>, IReadOnlyList<WorkflowEvent>>? History;
        internal Func<ProviderCommitBatch, CancellationToken, Task>? Before;
        internal Action<ProviderCommitBatch, Result<AppendEventsResult>>? After;
        public new async Task<IReadOnlyList<WorkflowEvent>> LoadTailAsync(WorkflowStreamId stream, StreamVersion after, CancellationToken ct)
        {
            var actual = await Inner.LoadTailAsync(stream, after, ct);
            if (after == StreamVersion.Empty)
            {
                FullReads.Enqueue(stream.InstanceId);
                if (History is { } view) return view(actual);
            }
            return actual;
        }
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken ct)
        {
            if (Before is { } before) await before(batch, ct);
            var result = await Inner.AppendAsync(batch, ct); After?.Invoke(batch, result); return result;
        }
    }

    private static async Task ConfirmationMalformedAsync(Fixture f, IDurableResourceLeaseRecovery recovery,
        ConfirmationPoolView pools, LeaseProtectionToken token, StopConfirmationId confirmation)
    {
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
            f.Lease.HolderKey!, token, confirmation, f.Clock.Now), f.Ct));
        var actual = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
        var variants = new (string Name, Func<ResourcePoolReleaseEvidence, ResourcePoolReleaseEvidence> View)[]
        {
            ("YTicketId", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { TicketId = Guid.CreateVersion7() } : row).ToArray() }),
            ("YGeneration", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { ProviderGeneration = row.ProviderGeneration + 1 } : row).ToArray() }),
            ("YUnits", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { Count = 1 } : row).ToArray() }),
            ("YFiber", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { FiberId = new FiberId("foreign-fiber") } : row).ToArray() }),
            ("YScope", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { ScopeId = new ScopeId("foreign-scope") } : row).ToArray() }),
            ("YOwner", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { HolderInstanceId = f.Rival } : row).ToArray() }),
            ("YHolder", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { HolderKey = "foreign-holder" } : row).ToArray() }),
            ("YPool", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { PoolName = "X" } : row).ToArray() }),
            ("YReviewDeadline", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { ReviewDeadline = row.ReviewDeadline!.Value.AddTicks(1) } : row).ToArray() }),
            ("YAcquiredAt", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { AcquiredAt = row.AcquiredAt.AddTicks(1) } : row).ToArray() }),
            ("YExpiresAt", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { ExpiresAt = row.AcquiredAt.AddHours(2) } : row).ToArray() }),
            ("DuplicateId", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Select(row => row.PoolName == "Y" ? row with { TicketId = receipt.ReleasedTickets[0].TicketId } : row).ToArray() }),
            ("DuplicateMember", receipt => receipt with { ReleasedTickets = [receipt.ReleasedTickets[0], receipt.ReleasedTickets[0]] }),
            ("MissingY", receipt => receipt with { ReleasedTickets = receipt.ReleasedTickets.Where(row => row.PoolName == "X").ToArray() })
        };
        foreach (var (name, view) in variants)
        {
            var w = await f.VersionAsync(); var g = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
            var shown = view(actual); pools.Rewrite = _ => shown; var observed = pools.DecoratedReads;
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await recovery.ConfirmProtectedWorkStoppedAsync(token, StopConfirmationId.Create(name + f.Partition.Value), f.Ct));
            Assert.True(pools.DecoratedReads > observed);
            var lease = ConfirmationLease(await f.CheckpointAsync(), token);
            Assert.True(lease.LeasePhase == "Quarantined" && lease.AcceptedConfirmationId is null,
                "R06.InvalidReceiptPreservesQuarantine:" + name);
            Assert.Equal(w, await f.VersionAsync()); Assert.Equal(g, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Equal(JsonSerializer.Serialize(actual), JsonSerializer.Serialize((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R06-malformed-variant-rejected", name, W = w.Value, G = g, actual, shown }));
        }
        pools.Rewrite = null;
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
    }

    private static async Task ConfirmationNoAuthorityAsync(Fixture f, IDurableResourceLeaseRecovery recovery,
        ConfirmationEventView events, LeaseProtectionToken token, StopConfirmationId confirmation)
    {
        Assert.Empty((await f.CheckpointAsync()).RuntimeState.ActiveResourceTickets);
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
            f.Lease.HolderKey!, token, confirmation, f.Clock.Now), f.Ct));
        var native = await f.HistoryAsync(); var w = await f.VersionAsync();
        var acquisition = Assert.Single(native.OfType<WorkflowResourcePoolAcquiredEvent>(), row => row.HolderKey == f.Lease.HolderKey);
        WorkflowExecutionPositionChangedEvent Empty(WorkflowEvent row) => new()
        { EventId = row.EventId, InstanceId = row.InstanceId, CommandId = row.CommandId, CausationId = row.CausationId, OccurredAt = row.OccurredAt };
        foreach (var variant in new[] { "Missing", "Ambiguous", "MalformedCompeting", "OnlyAfterObservedW" })
        {
            events.History = rows =>
            {
                var view = rows.Select((row, index) => variant is "Missing" or "OnlyAfterObservedW" && row.EventId.Equals(acquisition.EventId)
                    ? Empty(row) : variant is "Ambiguous" or "MalformedCompeting" && index == rows.Count - 1
                        ? acquisition with { EventId = row.EventId, Tickets = variant == "MalformedCompeting" ? [] : acquisition.Tickets } : row).ToArray();
                return variant == "OnlyAfterObservedW" ? [.. view, acquisition] : view;
            };
            var reads = events.FullReads.Count;
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await recovery.ConfirmProtectedWorkStoppedAsync(token, StopConfirmationId.Create(variant + f.Partition.Value), f.Ct));
            var lease = ConfirmationLease(await f.CheckpointAsync(), token);
            Assert.True(lease.LeasePhase == "Quarantined" && lease.AcceptedConfirmationId is null,
                "R06.IndependentAuthorityRequired:" + variant);
            Assert.Equal(w, await f.VersionAsync()); Assert.True(events.FullReads.Count > reads);
            Assert.All(events.FullReads, id => Assert.Equal(f.Owner, id));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R06-no-authority-variant", variant, W = w.Value,
                nativeAcquisition = acquisition, observedHistory = events.History(native) }));
        }
        // Isolated resolver proof data: this does not claim a native generation-1
        // rollover or rewrite the stored checkpoint/obligation. Both sides retain
        // a valid lifecycle prefix; only acquisition placement relative to it differs.
        var generationOne = DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload) with { ContinueAsNewGeneration = 1 };
        var boundary = new WorkflowContinuedAsNewEvent
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = f.Owner, CommandId = CommandId.New(),
            CausationId = CausationId.New(), OccurredAt = f.Clock.Now, PreviousStreamVersion = new(native.Count - 1), Generation = 1
        };
        var olderOnly = native.Take(native.Count - 1).Append<WorkflowEvent>(boundary).ToArray();
        events.History = _ => olderOnly;
        Assert.True((await DurableLeaseGrantAuthority.ResolveAsync(events, f.Owner, new(olderOnly.Length), generationOne,
            ConfirmationLease(await f.CheckpointAsync(), token), [], f.Ct)).Length == 0,
            "R06.OlderGenerationCannotSupplyOriginal: isolated proof data cannot borrow the matching group from a prior generation");
        var currentAcquisition = acquisition with { EventId = EventId.Create(Guid.CreateVersion7().ToString()), Tickets = acquisition.Tickets
            .Select(row => row with { TicketId = Guid.CreateVersion7(), ProviderGeneration = row.ProviderGeneration + 1 }).ToArray() };
        var currentOnly = olderOnly.Append(currentAcquisition).ToArray();
        events.History = _ => currentOnly;
        var resolved = await DurableLeaseGrantAuthority.ResolveAsync(events, f.Owner, new(currentOnly.Length), generationOne,
            ConfirmationLease(await f.CheckpointAsync(), token), [], f.Ct);
        Assert.True(currentAcquisition.Tickets.OrderBy(row => row.PoolName).Select(ConfirmationTicket).SequenceEqual(resolved.Select(ConfirmationTicket)),
            "R06.CurrentGenerationAcquisitionRequired: isolated proof data must select the unique acquisition in its observed generation");
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R06-isolated-generation-proof-data",
            nativeW = w.Value, proofGeneration = 1, olderOnlyW = olderOnly.Length, currentOnlyW = currentOnly.Length, rejectedOlderGroup = true,
            olderOnly, currentOnly, resolved }));
        var fault = new IOException("R06-native-history-read-fault"); events.History = _ => throw fault;
        Assert.Same(fault, await Assert.ThrowsAsync<IOException>(async () =>
            await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct)));
        Assert.Equal(w, await f.VersionAsync());
        // A competing acquisition outside the captured W prefix cannot veto its valid original.
        events.History = rows => [.. rows, acquisition with { EventId = EventId.Create(Guid.CreateVersion7().ToString()), Tickets = [] }];
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        events.History = null;
        Assert.Equal(native.Select(row => row.EventId), (await f.HistoryAsync()).Take(native.Count).Select(row => row.EventId));
    }

    private sealed class ConfirmationGovernanceGate(ICheckpointGuardedResourceGovernanceStore inner) : ICheckpointGuardedResourceGovernanceStore
    {
        internal Func<long, ResourceGovernanceRecord, Task>? Before;
        internal Func<ResourceGovernanceAppendResult, Task>? After;
        public async ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(ResourceGovernancePartitionId id, long expected,
            IReadOnlyList<ResourceGovernanceRecord> records, IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken ct = default)
        {
            if (Before is { } before) await before(expected, Assert.Single(records));
            var result = await inner.AppendIfCurrentAsync(id, expected, records, checkpoints, ct);
            if (After is { } after) await after(result); return result;
        }
        public async ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
            ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records,
            InstanceId instance, long workflowVersion, CancellationToken ct)
        {
            if (Before is { } before) await before(expected, Assert.Single(records));
            var result = await inner.AppendIfWorkflowHeadCurrentAsync(partition, expected, records, instance, workflowVersion, ct);
            if (After is { } after) await after(result);
            return result;
        }

        public async ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId id, long expected,
            IReadOnlyList<ResourceGovernanceRecord> records, CancellationToken ct = default)
        {
            if (Before is { } before) await before(expected, Assert.Single(records));
            var result = await inner.AppendAsync(id, expected, records, ct);
            if (After is { } after) await after(result); return result;
        }
        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId id, CancellationToken ct = default) => inner.LoadAsync(id, ct);
        public ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId id, CancellationToken ct = default) => inner.LoadLatestAsync(id, ct);
    }

    private static async Task ConfirmationRaceAsync(Fixture f, Func<IServiceCollection> services,
        LeaseProtectionToken token, StopConfirmationId winnerId, bool inMemory)
    {
        var winnerPrepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contenderPrepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var winnerCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wPrepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWinner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowContender = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWinnerReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowW = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Finally.Add(() => { allowWinner.TrySetResult(); allowContender.TrySetResult(); allowWinnerReturn.TrySetResult(); allowW.TrySetResult(); });
        var native = (ICheckpointGuardedResourceGovernanceStore)f.Governance;
        var a = new ConfirmationGovernanceGate(native); var b = new ConfirmationGovernanceGate(native);
        long expectedA = -1, expectedB = -2, winnerG = -1, sentinelW = -1; var gConflicts = 0; var wConflicts = 0;
        string? nativeLoss = null;
        a.Before = async (expected, _) => { expectedA = expected; winnerPrepared.TrySetResult(); await allowWinner.Task.WaitAsync(f.Ct); };
        b.Before = async (expected, _) => { expectedB = expected; contenderPrepared.TrySetResult(); await allowContender.Task.WaitAsync(f.Ct); };
        a.After = async result => { winnerG = Assert.IsType<ResourceGovernanceAppendResult.Committed>(result).Version; winnerCommitted.TrySetResult(); await allowWinnerReturn.Task.WaitAsync(f.Ct); };
        b.After = result => { Assert.Equal(winnerG, Assert.IsType<ResourceGovernanceAppendResult.Conflict>(result).ActualVersion); Interlocked.Increment(ref gConflicts); return Task.CompletedTask; };
        var aEvents = new ConfirmationEventView { Inner = f.EventStore }; var bEvents = new ConfirmationEventView { Inner = f.EventStore };
        ProviderCommitBatch? stale = null; var appends = new List<ProviderCommitBatch>();
        bEvents.Before = async (batch, ct) =>
        {
            appends.Add(batch);
            if (stale is null) { stale = batch; wPrepared.TrySetResult(); await allowW.Task.WaitAsync(ct); }
        };
        bEvents.After = (batch, result) =>
        {
            if (ReferenceEquals(batch, stale))
            {
                Assert.True(result.IsFailure, "R06.NativeStaleConfirmation: stale materialized append must lose at provider");
                var expected = inMemory
                    ? EventStoreConflict.ExpectedVersionMismatch(stale!.ExpectedVersion, new(sentinelW)).Error
                    : InstanceAuthority.Conflict().Error;
                Assert.Equal(expected.Code, result.Error.Code); Assert.Equal(expected.Message, result.Error.Message);
                nativeLoss = result.Error.Message; Interlocked.Increment(ref wConflicts);
            }
        };
        await using var aRoot = ConfirmationRoot(f, services, null, aEvents, a);
        await using var bRoot = ConfirmationRoot(f, services, null, bEvents, b);
        var loserId = StopConfirmationId.Create("losing-" + f.Partition.Value);
        var winner = aRoot.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(token, winnerId, f.Ct).AsTask(); f.Tasks.Add(winner);
        var contender = bRoot.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(token, loserId, f.Ct).AsTask(); f.Tasks.Add(contender);
        try
        {
            await Task.WhenAll(winnerPrepared.Task, contenderPrepared.Task).WaitAsync(f.Ct); Assert.Equal(expectedA, expectedB);
            allowWinner.TrySetResult(); await winnerCommitted.Task.WaitAsync(f.Ct);
            Assert.False(winner.IsCompleted); allowContender.TrySetResult(); await wPrepared.Task.WaitAsync(f.Ct);
            var checkpoint = await f.CheckpointAsync(); var sentinel = EventId.Create(Guid.CreateVersion7().ToString());
            var before = await f.VersionAsync(); Assert.Equal(before, stale!.ExpectedVersion);
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            var state = JsonSerializer.Deserialize<State>(envelope.StatePayload)!; state.Value = 314159;
            await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Owner, f.Ct);
            var independent = envelope with { StatePayload = JsonSerializer.SerializeToUtf8Bytes(state) };
            Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
            {
                StreamId = new(f.Owner), ExpectedVersion = before,
                Events = [new WorkflowExecutionPositionChangedEvent { EventId = sentinel, InstanceId = f.Owner, CommandId = CommandId.New(),
                    CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
                Checkpoint = checkpoint with { Payload = independent.Serialize(), StreamVersion = new(before.Value + 1) }
            }, f.Ct)).IsSuccess);
            sentinelW = (await f.VersionAsync()).Value; Assert.Equal(before.Value + 1, sentinelW);
            // The original owner and its expected version have both changed.
            // Isolate each predicate before allowing the real contender to retry.
            Assert.NotNull(stale.Owner);
            var versionOnly = await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, stale, f.Ct);
            Assert.True(versionOnly.IsFailure, "R06.ActualNativeWConflict: stale materialized append must lose at provider");
            var nativeWConflict = versionOnly.Error.Message;
            Assert.Equal(EventStoreConflict.ExpectedVersionMismatch(stale.ExpectedVersion, new(sentinelW)).Error.Message, nativeWConflict);
            var expired = await f.EventStore.AppendAsync(new ProviderCommitBatch
            {
                StreamId = stale.StreamId, Owner = stale.Owner, ExpectedVersion = new(sentinelW)
            }, f.Ct);
            Assert.True(expired.IsFailure);
            Assert.Equal(InstanceAuthority.Conflict().Error.Message, expired.Error.Message);
            Assert.Equal(sentinelW, (await f.VersionAsync()).Value);
            allowW.TrySetResult(); Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await contender.WaitAsync(f.Ct));
            Assert.Equal(ResourcePoolStopConfirmationStatus.AlreadyConfirmed,
                ((ConfirmationPoolView)bRoot.GetRequiredService<IResourcePoolStore>()).LastConfirmationStatus);
            Assert.Equal(1, gConflicts); Assert.Equal(1, wConflicts); Assert.True(appends.Count >= 2);
            Assert.True(appends[^1].ExpectedVersion.Value > stale.ExpectedVersion.Value);
            Assert.Contains(await f.HistoryAsync(), row => row.EventId.Equals(sentinel));
            Assert.True(JsonSerializer.Deserialize<State>(DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload).StatePayload)!.Value == 314159,
                "R06.RetryPreservesIndependentCheckpoint: native W retry must reload unrelated committed state, not rebind a stale envelope");
            Assert.True(winnerId.Value == ConfirmationLease(await f.CheckpointAsync(), token).AcceptedConfirmationId,
                "R06.WinnerReceiptOwnsTombstone: native losing confirmer must publish only the actual governance winning ID");
            Assert.False((await f.Pools.GetConfirmationBindingAsync(loserId, f.Ct)).HasValue);
            Assert.False(winner.IsCompleted); allowWinnerReturn.TrySetResult();
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await winner.WaitAsync(f.Ct));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R06-native-G-and-W-conflicts", expectedA, expectedB,
                gConflicts, wConflicts, winnerG, sentinelW, nativeLoss, nativeWConflict, sentinel = sentinel.Value, checkpointSentinel = 314159,
                expectedW = appends.Select(row => row.ExpectedVersion.Value), winnerId = winnerId.Value, loserId = loserId.Value }));
        }
        finally { allowWinner.TrySetResult(); allowContender.TrySetResult(); allowWinnerReturn.TrySetResult(); allowW.TrySetResult(); }
    }
}
