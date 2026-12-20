using Xunit;
using System.Collections.Concurrent;
using System.Text;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.Tests;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceWakeCertification
{
    private sealed class AcceptedCut : Exception;
    private sealed class Port(Fixture fixture) : DagEventStoreProbe, IWorkflowInboxStore, IWorkflowStartIdempotencyStore, IWorkerInboxSelection
    {
        internal readonly ConcurrentQueue<ProviderCommitBatch> Candidates = new();
        internal readonly ConcurrentQueue<(ProviderCommitBatch Batch, Result<AppendEventsResult> Result)> Returned = new();
        internal readonly ConcurrentQueue<(ProviderCommitBatch Batch, long W, long G, string Governance)> CommittedCuts = new();
        internal readonly ConcurrentQueue<(ProviderCommitBatch Batch, long W, long G, string Governance)> BeforeCompensations = new();
        internal readonly ConcurrentQueue<(ProviderCommitBatch Batch, InboxMatchSnapshot Snapshot)> MatchCuts = new();
        internal Func<ProviderCommitBatch, CancellationToken, Task>? BeforeNative;
        internal Action<ProviderCommitBatch, Result<AppendEventsResult>>? AfterNative;
        internal Func<InboxAcceptance, InboxAcceptanceCommitResult, CancellationToken, Task>? AfterAcceptance;
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            Candidates.Enqueue(batch);
            if (batch.Events.OfType<WorkflowWaitMatchedEvent>().Any())
            {
                var match = await fixture.MatchSnapshotAsync(); MatchCuts.Enqueue((batch, match));
                Xunit.Assert.Equal(batch.InboxRouteMutations.Select(row => (row.Route, row.ExpectedRevision)), match.RouteRevisions.Select(row => (row.Route, row.Revision)));
            }
            if (batch.Events.OfType<WorkflowResourcePoolReleasedEvent>().Any() && (await fixture.CheckpointAsync()).Status == WorkflowInstanceStatus.TimedOut)
            {
                var w = await fixture.VersionAsync(); var g = await fixture.Governance.LoadLatestAsync(fixture.Partition, token);
                var payload = Encoding.UTF8.GetString(g.Record!.Payload.Span);
                var receipt = await fixture.Pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(fixture.Lease.ProtectionToken!), token);
                Xunit.Assert.True(receipt.HasValue, "R04.GReleaseBeforeCompensatedW: actual governance evidence precedes the released workflow append");
                Xunit.Assert.Equal(fixture.Original, receipt.Value.ReleasedTickets.OrderBy(ticket => ticket.PoolName));
                BeforeCompensations.Enqueue((batch, w.Value, g.Version, payload));
                TestContext.Current.TestOutputHelper!.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { phase = "G-released-before-compensated-W",
                    W = w.Value, G = g.Version, expectedW = batch.ExpectedVersion.Value, receipt = receipt.Value, governance = payload }));
            }
            if (BeforeNative is { } before) await before(batch, token);
            var result = await fixture.EventStore.AppendAsync(batch, token);
            Returned.Enqueue((batch, result));
            if (result.IsSuccess)
            {
                var governance = await fixture.Governance.LoadLatestAsync(fixture.Partition, token);
                var payload = Encoding.UTF8.GetString(governance.Record!.Payload.Span);
                CommittedCuts.Enqueue((batch, result.Value.NewVersion.Value, governance.Version, payload));
                TestContext.Current.TestOutputHelper!.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                {
                    phase = "actual-provider-append-return", W = result.Value.NewVersion.Value, G = governance.Version,
                    expectedW = batch.ExpectedVersion.Value, governance = payload,
                    events = batch.Events.Select(row => new { type = row.GetType().Name, id = row.EventId.ToString(), command = row.CommandId.ToString() }),
                    inbox = batch.InboxOperations, routes = batch.InboxRouteMutations,
                    continues = batch.OutboxRecords.Where(row => row.Kind == OutboxKinds.Continue).Select(row => row.OutboxRecordId.ToString())
                }));
            }
            else TestContext.Current.TestOutputHelper!.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { phase = "actual-provider-append-rejection",
                expectedW = batch.ExpectedVersion.Value, actualW = (await fixture.VersionAsync()).Value,
                errorType = result.Error.GetType().FullName, error = result.Error.Message,
                inbox = batch.InboxOperations, routes = batch.InboxRouteMutations,
                losingSignals = batch.OutboxRecords.Select(row => row.OutboxRecordId.ToString()) }));
            AfterNative?.Invoke(batch, result);
            return result;
        }
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) => fixture.StartIdempotencyStore.GetStartedAsync(key, token);
        public async Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token)
        {
            var result = await fixture.InboxStore.AcceptAsync(value, token);
            if (AfterAcceptance is { } after) await after(value, result, token);
            return result;
        }
        public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance value, CancellationToken token) => fixture.InboxStore.AcceptDefinitionFanoutAsync(value, token);
        public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance value, CancellationToken token) => fixture.InboxStore.AcceptStartOrDeliverAsync(value, token);
        public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) => fixture.InboxStore.GetStartIntentAsync(key, token);
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) => fixture.InboxStore.GetByEventIdAsync(id, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) => fixture.InboxStore.GetAsync(instance, id, token);
        public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) => fixture.InboxStore.ListDefinitionFanoutTargetsAsync(id, token);
        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) => fixture.InboxStore.GetMatchSnapshotAsync(request, token);
        public Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
            long after, int limit, DateTimeOffset? retryAt, CancellationToken token) =>
            ((IWorkerInboxSelection)fixture.InboxStore).ListEligibleAsync(capabilities, after, limit, retryAt, token);
        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) => fixture.InboxStore.ListReceivedAsync(after, max, token);
        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) => fixture.InboxStore.ListHandoffRetriesAsync(at, max, token);
        public Task MarkPoisonedAsync(EventId id, InboxRecordState state, string code, string? detail, CancellationToken token) => fixture.InboxStore.MarkPoisonedAsync(id, state, code, detail, token);
        public Task RecordHandoffFailureAsync(EventId id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) => fixture.InboxStore.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
        public Task MarkPoisonedAsync(InboxRecordIdentity id, InboxRecordState state, string code, string? detail, CancellationToken token) => fixture.InboxStore.MarkPoisonedAsync(id, state, code, detail, token);
        public Task RecordHandoffFailureAsync(InboxRecordIdentity id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) => fixture.InboxStore.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
    }

    private sealed class OutboxProbe(IWorkflowOutboxStore inner) : IWorkflowOutboxStore
    {
        internal readonly ConcurrentQueue<OutboxWrite> Claims = new();
        internal readonly ConcurrentQueue<(OutboxRecordId Id, int Attempt, OutboxRecordState State, bool Applied)> Marks = new();
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int max, CancellationToken token) => ClaimAsync(new OutboxClaimRequest(max, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token);
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            var rows = await inner.ClaimAsync(request, token);
            foreach (var row in rows) Claims.Enqueue(row);
            return rows;
        }
        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            var applied = await inner.MarkAsync(id, attempt, state, token); Marks.Enqueue((id, attempt, state, applied)); return applied;
        }
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
    }
}
