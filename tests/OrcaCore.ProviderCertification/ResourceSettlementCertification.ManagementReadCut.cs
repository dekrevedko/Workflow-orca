using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Hosting.Tests;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;
using ProjectionSnapshot = OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private sealed record ManagementPoolRead(long Order, IReadOnlyList<ResourcePoolSnapshot> Pools);
    private sealed record ManagementCheckpointRead(long Order, InstanceId Instance, long? W, string? Hash, string? Phase);
    private sealed class ManagementReadTrace(string label, Func<long> next, bool pause)
    {
        internal readonly ConcurrentQueue<object> Observations = new();
        internal readonly ConcurrentQueue<ManagementPoolRead> Pools = new();
        internal readonly ConcurrentQueue<ManagementCheckpointRead> Checkpoints = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int WriteAttempts, HistoryReads;
        internal void Record(string kind, object? value) => Observations.Enqueue(new { query = label, order = next(), kind, value });
        internal void Checkpoint(InstanceId instance, Option<CheckpointWrite> result, string ownerToken)
        {
            var sample = new ManagementCheckpointRead(next(), instance, result.HasValue ? result.Value.StreamVersion.Value : null,
                result.HasValue ? Convert.ToHexStringLower(SHA256.HashData(result.Value.Payload)) : null,
                result.HasValue ? DurableExecutionEnvelopeV2.Deserialize(result.Value.Payload).OwnedObligations.SingleOrDefault(row => row.ProtectionToken == ownerToken)?.LeasePhase : null);
            Checkpoints.Enqueue(sample); Observations.Enqueue(new { query = label, kind = "checkpoint", sample });
        }
        internal async Task PoolAsync(IReadOnlyList<ResourcePoolSnapshot> result, CancellationToken ct)
        {
            var sample = new ManagementPoolRead(next(), result); Pools.Enqueue(sample);
            Observations.Enqueue(new { query = label, kind = "pools", sample });
            if (pause && Pools.Count == 1) { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
        }
    }
    private sealed class ManagementCutEvents(ManagementReadTrace trace, string ownerToken) : DagEventStoreProbe, IWorkflowEventStore
    {
        public new async Task<Option<CheckpointWrite>> LoadCheckpointAsync(InstanceId instance, CancellationToken ct)
        { var result = await Inner.LoadCheckpointAsync(instance, ct); trace.Checkpoint(instance, result, ownerToken); return result; }
        public new Task<IReadOnlyList<WorkflowEvent>> LoadTailAsync(WorkflowStreamId stream, StreamVersion after, CancellationToken ct)
        { trace.HistoryReads++; return Inner.LoadTailAsync(stream, after, ct); }
        public override Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken ct)
        { trace.WriteAttempts++; return base.AppendAsync(batch, ct); }
    }
    private sealed class ManagementCutProjection(IWorkflowProjectionStore inner, ManagementReadTrace trace) : IWorkflowProjectionStore
    {
        public Task ApplyAsync(IReadOnlyList<ProjectionWrite> operations, CancellationToken ct)
        { trace.WriteAttempts++; return inner.ApplyAsync(operations, ct); }
        public Task<Option<ProjectionSnapshot>> GetAsync(InstanceId instance, CancellationToken ct) => inner.GetAsync(instance, ct);
        public Task<IReadOnlyList<ProjectionSnapshot>> FindActiveWaitsAsync(DefinitionId? definition, EventName name, CorrelationId correlation, CancellationToken ct) => inner.FindActiveWaitsAsync(definition, name, correlation, ct);
        public async Task<IReadOnlyList<ProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(CancellationToken ct)
        { var result = await inner.ListLeaseRecoveryCandidatesAsync(ct); trace.Record("discovery", result); return result; }
    }

    private static async Task ManagementReadCutAsync(Fixture f, Actor actor, Func<IServiceCollection> services)
    {
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var rivalBefore = (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value;
        var rivalLease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(rivalBefore.Payload).OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        var rivalToken = LeaseProtectionToken.Parse(rivalLease.ProtectionToken!); Assert.Equal("Queued", rivalLease.LeasePhase);
        f.Clock.Advance(TimeSpan.FromHours(1)); await f.Pools.ExpireTicketsAsync(f.Clock.Now, f.Ct);
        var marked = await f.TicketsAsync(f.Owner); Assert.True(marked.Single(row => row.PoolName == "X").ReviewMarked);
        Assert.False(marked.Single(row => row.PoolName == "Y").ReviewMarked);
        var original = await f.CheckpointAsync(); Assert.All(ConfirmationLease(original, token).LeaseTickets, row => Assert.False(row.ReviewMarked));
        var preG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var preAHistory = await f.HistoryAsync();
        var emittedFrames = new HashSet<string>(StringComparer.Ordinal);
        var preFrame = await CaptureFrameAsync("pre-query");
        long sequence = 0;
        var getTrace = new ManagementReadTrace("get-A", () => Interlocked.Increment(ref sequence), true);
        var listTrace = new ManagementReadTrace("outstanding", () => Interlocked.Increment(ref sequence), true);
        await using var getRoot = Root(getTrace, out var getPools); await using var listRoot = Root(listTrace, out var listPools);
        var getTask = getRoot.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(token, f.Ct).AsTask();
        var listTask = CollectAsync(listRoot.GetRequiredService<IDurableResourceLeaseDiagnostics>());
        try
        {
            await Task.WhenAll(getTrace.Entered.Task, listTrace.Entered.Task).WaitAsync(f.Ct);
            Assert.Empty(getTrace.Checkpoints); Assert.Empty(listTrace.Checkpoints);
            var retainedSamples = new[] { Assert.Single(getTrace.Pools).Pools, Assert.Single(listTrace.Pools).Pools };
            var sampleBytes = retainedSamples.Select(sample => JsonSerializer.Serialize(sample)).ToArray();
            foreach (var sample in retainedSamples)
                Assert.Equal(marked, sample.SelectMany(pool => pool.HeldTickets).Where(row => row.HolderInstanceId.Equals(f.Owner)).OrderBy(row => row.PoolName));
            Assert.Equal(preFrame, await CaptureFrameAsync("both-gates"));
            var release = await InstanceOwnerTests.UnderGrantAsync(f.EventStore, f.Owner,
                () => f.Pools.ReleaseAsync(new(f.Owner, f.Lease.HolderKey!, f.Clock.Now), f.Ct), f.Ct);
            Assert.Equal(marked, release.ReleasedTickets.OrderBy(row => row.PoolName)); Assert.Equal(f.Rival, Assert.Single(release.GrantedWaiters).HolderInstanceId);
            var promoted = await f.TicketsAsync(f.Rival); Assert.Equal(2, promoted.Length);
            Assert.Equal(new[] { "X", "Y" }, promoted.Select(row => row.PoolName)); Assert.Equal(2, promoted.Select(row => row.TicketId).Distinct().Count());
            foreach (var ticket in promoted)
            {
                var prior = f.Original.Single(row => row.PoolName == ticket.PoolName);
                Assert.Equal(prior.Count, ticket.Count); Assert.Equal(prior.ProviderGeneration + 1, ticket.ProviderGeneration);
                Assert.DoesNotContain(f.Original, row => row.TicketId == ticket.TicketId);
                Assert.Equal(f.Rival, ticket.HolderInstanceId); Assert.Equal(rivalLease.HolderKey, ticket.HolderKey);
                Assert.Equal(rivalLease.FiberId, ticket.FiberId?.Value); Assert.Equal(rivalLease.ScopeId, ticket.ScopeId?.Value);
            }
            _ = await actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
            var after = await f.CheckpointAsync(); Assert.Equal("LeaseLost", ConfirmationLease(after, token).LeasePhase);
            var afterAHistory = await f.HistoryAsync(); var loss = Assert.Single(afterAHistory.Skip(preAHistory.Count).OfType<WorkflowStepFailedEvent>());
            Assert.StartsWith("WF-LEASE-LOST:", loss.ErrorSummary, StringComparison.Ordinal);
            var afterB = (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value;
            Assert.Equal("Queued", ConfirmationLease(afterB, rivalToken).LeasePhase);
            var postG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); Assert.Equal(preG.Version + 1, postG.Version);
            Assert.Equal(rivalBefore.StreamVersion, afterB.StreamVersion); Assert.Equal(rivalBefore.Payload, afterB.Payload);
            var postFrame = await CaptureFrameAsync("postwriter");
            var writerEnd = Interlocked.Increment(ref sequence);
            getTrace.Release.TrySetResult(); listTrace.Release.TrySetResult();
            var get = Assert.IsType<DurableResourceLeaseObligationSnapshot>(await getTask); var list = await listTask;
            var listed = Assert.Single(list, row => row.ProtectionToken.Equals(token));
            AssertLost(get, getTrace); AssertLost(listed, listTrace); Assert.Equal(Identity(get), Identity(listed));
            var oldB = Assert.Single(list, row => row.ProtectionToken.Equals(rivalToken));
            AssertB(oldB, listTrace, listPools, afterB, postG, false);
            foreach (var trace in new[] { getTrace, listTrace })
            {
                var reads = trace.Checkpoints.Where(row => row.Instance.Equals(f.Owner)).ToArray(); Assert.NotEmpty(reads);
                Assert.All(reads, cp =>
                {
                    Assert.True(cp.Order > writerEnd); Assert.Equal(after.StreamVersion.Value, cp.W); Assert.Equal("LeaseLost", cp.Phase);
                    Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(after.Payload)), cp.Hash);
                });
                Assert.Equal(0, trace.WriteAttempts); Assert.Equal(0, trace.HistoryReads);
            }
            Assert.Equal(0, getPools.WriteAttempts); Assert.Equal(0, listPools.WriteAttempts);
            var frozenGet = JsonSerializer.Serialize(get); var frozenList = JsonSerializer.Serialize(list);
            var freshTrace = new ManagementReadTrace("fresh-after-writers", () => Interlocked.Increment(ref sequence), false);
            await using var fresh = Root(freshTrace, out var freshPools);
            var freshA = await ReadManagementAsync(f, fresh, token, "R07-read-cut-fresh-A-independent-header"); AssertLost(freshA, freshTrace);
            AssertManagementGroup(freshA, f.Original, "R07.ReadCutFreshAIndependentUnmarkedGroup:");
            Assert.Equal(Identity(freshA), Identity(get));
            var bTrace = new ManagementReadTrace("fresh-B-direct-only", () => Interlocked.Increment(ref sequence), false);
            await using var bRoot = Root(bTrace, out var bPools); var proofStart = bPools.Reservations.Count;
            var freshB = Assert.IsType<DurableResourceLeaseObligationSnapshot>(await bRoot.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(rivalToken, f.Ct));
            AssertB(freshB, bTrace, bPools, afterB, postG, true, proofStart);
            Assert.Equal(0, freshPools.WriteAttempts); Assert.Equal(0, freshTrace.WriteAttempts);
            Assert.Equal(frozenGet, JsonSerializer.Serialize(get)); Assert.Equal(frozenList, JsonSerializer.Serialize(list));
            for (var index = 0; index < retainedSamples.Length; index++) Assert.Equal(sampleBytes[index], JsonSerializer.Serialize(retainedSamples[index]));
            Assert.Equal(postFrame, await CaptureFrameAsync("queries-complete"));
            Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls); Assert.Empty(f.Physical);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-read-cut-complete", preG = preG.Version, postG = postG.Version,
                beforeW = original.StreamVersion.Value, afterW = after.StreamVersion.Value, writerEnd, get, listed,
                oldB, freshA, freshB,
                getObservations = getTrace.Observations, listObservations = listTrace.Observations, freshObservations = freshTrace.Observations, bObservations = bTrace.Observations,
                queryWrites = new[] { getPools.WriteAttempts, listPools.WriteAttempts, freshPools.WriteAttempts, bPools.WriteAttempts, getTrace.WriteAttempts, listTrace.WriteAttempts, freshTrace.WriteAttempts, bTrace.WriteAttempts } }));
        }
        finally { getTrace.Release.TrySetResult(); listTrace.Release.TrySetResult(); await Task.WhenAll(getTask, listTask); }

        ServiceProvider Root(ManagementReadTrace trace, out ManagementReceiptView pools)
        {
            pools = new(f.Pools, token) { AfterPoolRead = trace.PoolAsync, ObserveOwnership = trace.Record };
            var events = new ManagementCutEvents(trace, token.Value) { Inner = f.EventStore };
            return ManagementRoot(f, services, events, queryPools: pools, queryProjections: new ManagementCutProjection(f.ProjectionStore, trace));
        }
        async Task<List<DurableResourceLeaseObligationSnapshot>> CollectAsync(IDurableResourceLeaseDiagnostics api)
        { var result = new List<DurableResourceLeaseObligationSnapshot>(); await foreach (var row in api.EnumerateOutstandingAsync(f.Ct)) result.Add(row); return result; }
        static string Identity(DurableResourceLeaseObligationSnapshot snapshot)
        {
            var node = JsonSerializer.SerializeToNode(snapshot)!;
            foreach (var ticket in node["Tickets"]!.AsArray()) ticket!["ReviewMarked"] = false;
            return node.ToJsonString();
        }
        void AssertLost(DurableResourceLeaseObligationSnapshot snapshot, ManagementReadTrace trace)
        {
            Assert.True(snapshot.Status == DurableResourceLeaseObligationStatus.LeaseLost, "R07.ReadCutUsesObservedWPhase:");
            Assert.Equal(f.Owner, snapshot.InstanceId); Assert.Equal(f.Lease.ObligationId, snapshot.ObligationId); Assert.Null(snapshot.AcceptedConfirmationId);
            Assert.Equal(f.Original.Length, snapshot.Tickets.Count);
            foreach (var expected in f.Original)
            {
                var actual = Assert.Single(snapshot.Tickets, row => row.Pool.Value == expected.PoolName);
                var immutable = new DurableResourceLeaseTicketSnapshot(expected.TicketId.ToString("N"), ResourcePoolName.Create(expected.PoolName),
                    expected.Count, expected.ProviderGeneration, expected.ReviewDeadline ?? throw new InvalidOperationException("Fixture requires a review deadline."), false);
                Assert.True(immutable == (actual with { ReviewMarked = false }), "R07.ReadCutRetainsOriginalGroup:");
                var supported = trace.Pools.SelectMany(sample => sample.Pools).SelectMany(pool => pool.HeldTickets)
                    .Any(row => row.ReviewMarked && (row with { ReviewMarked = false }) == (expected with { ReviewMarked = false }));
                Assert.True(!actual.ReviewMarked || expected.ReviewMarked || supported, "R07.ReadCutMarkHasOwnObservedEvidence:");
            }
        }
        void AssertB(DurableResourceLeaseObligationSnapshot snapshot, ManagementReadTrace trace, ManagementReceiptView pools,
            CheckpointWrite b, ResourceGovernanceHead g, bool requirePending, int proofStart = 0)
        {
            Assert.Equal(f.Rival, snapshot.InstanceId); Assert.Equal(rivalToken, snapshot.ProtectionToken);
            Assert.Equal(rivalLease.ObligationId, snapshot.ObligationId); Assert.Equal(rivalLease.FiberId, snapshot.FiberOccurrence);
            Assert.Equal(rivalLease.ScopeId ?? "root", snapshot.ScopeOccurrence); Assert.Equal(0, snapshot.Generation);
            Assert.Equal(f.RivalDefinition.DefinitionId, snapshot.DefinitionId); Assert.Equal(f.RivalDefinition.DefinitionVersion, snapshot.DefinitionVersion);
            Assert.Null(snapshot.AcceptedConfirmationId); Assert.Null(snapshot.QuarantinedAt);
            var reads = trace.Checkpoints.Where(row => row.Instance.Equals(f.Rival)).ToArray(); Assert.NotEmpty(reads);
            Assert.All(reads, row => { Assert.Equal(b.StreamVersion.Value, row.W); Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(b.Payload)), row.Hash); });
            var samples = trace.Pools.Select(sample => sample.Pools.SelectMany(pool => pool.HeldTickets).Where(row => row.HolderInstanceId.Equals(f.Rival)).OrderBy(row => row.PoolName).ToArray()).ToArray();
            if (!requirePending && snapshot.Status == DurableResourceLeaseObligationStatus.Queued)
            { Assert.Contains(samples, sample => sample.Length == 0); Assert.Empty(snapshot.Tickets); }
            else
            {
                Assert.True(snapshot.Status == DurableResourceLeaseObligationStatus.PendingCommit, "R07.ReadCutBPhaseSupported:");
                var actual = samples.FirstOrDefault(sample => sample.Length == 2); Assert.NotNull(actual);
                AssertManagementGroup(snapshot, actual, "R07.ReadCutFreshBFullProof:");
                var owner = new DurableResourceLeaseOwner(f.Rival, 0, rivalLease.ObligationId, rivalLease.FiberId,
                    rivalLease.ScopeId ?? "root", rivalLease.HolderKey!, rivalToken.Value);
                var proofs = pools.Reservations.Skip(proofStart).Where(row => row.Owner == owner && row.Proof is not null).ToArray();
                Assert.True(proofs.Length > 0, "R07.ReadCutFreshBIndependentProof:");
                using var native = JsonDocument.Parse(g.Record!.Payload);
                var bound = Assert.Single(native.RootElement.GetProperty("State").GetProperty("ReservationProvenance").EnumerateArray(), row => row.GetProperty("ProtectionToken").GetString() == rivalToken.Value);
                Assert.All(proofs, row =>
                {
                    Assert.Equal(b.StreamVersion.Value, row.ExpectedW); Assert.Equal(owner, row.Proof!.Owner);
                    Assert.Equal(bound.GetProperty("WorkflowVersion").GetInt64(), row.Proof.WorkflowVersion);
                    Assert.Equal(f.Partition, row.Proof.Position.PartitionId); Assert.Equal(bound.GetProperty("GovernanceVersion").GetInt64(), row.Proof.Position.Version);
                    Assert.Equal(actual, row.Candidate.OrderBy(ticket => ticket.PoolName)); Assert.Equal(actual, row.Proof.Tickets.OrderBy(ticket => ticket.PoolName));
                });
            }
            Assert.Equal(0, pools.WriteAttempts); Assert.Equal(0, trace.WriteAttempts);
        }
        async Task<string> CaptureFrameAsync(string label)
        {
            var a = await f.CheckpointAsync(); var b = (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value;
            var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var ah = await f.HistoryAsync(); var bh = await f.EventStore.LoadTailAsync(new(f.Rival), StreamVersion.Empty, f.Ct);
            var frame = new
            {
                A = a, B = b,
                G = new { g.PartitionId, g.Version, g.Record!.Sequence, g.Record.FormatId, g.Record.Checksum, payload = Convert.ToBase64String(g.Record.Payload.Span) },
                historyA = ah.Select(row => new { type = row.GetType().FullName, data = JsonSerializer.SerializeToElement(row, row.GetType()) }),
                historyB = bh.Select(row => new { type = row.GetType().FullName, data = JsonSerializer.SerializeToElement(row, row.GetType()) })
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame); var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (emittedFrames.Add(hash)) TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-read-cut-native-frame", label, hash, frame }));
            else TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-read-cut-native-frame", label, hash, frameRef = hash }));
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
    }
}
