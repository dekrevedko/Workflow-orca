using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.Tests;

namespace OrcaCore.ProviderCertification;

// Stops a caller outside the provider transaction; each owner has a separate runtime lane.
internal sealed class DurableHandoffPortProbe(IProviderCertificationFixture fixture)
    : DagEventStoreProbe, IWorkflowInboxStore, IWorkflowStartIdempotencyStore
{
    internal Func<ProviderCommitBatch, CancellationToken, Task<Result<AppendEventsResult>>>? Append { get; set; }
    public override Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token) =>
        Append is { } append ? append(batch, token) : fixture.EventStore.AppendAsync(batch, token);
    public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) =>
        fixture.StartIdempotencyStore.GetStartedAsync(key, token);
    public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token) =>
        fixture.InboxStore.AcceptAsync(value, token);
    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance value, CancellationToken token) =>
        fixture.InboxStore.AcceptDefinitionFanoutAsync(value, token);
    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance value, CancellationToken token) =>
        fixture.InboxStore.AcceptStartOrDeliverAsync(value, token);
    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) =>
        fixture.InboxStore.GetStartIntentAsync(key, token);
    public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) =>
        fixture.InboxStore.GetByEventIdAsync(id, token);
    public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) =>
        fixture.InboxStore.GetAsync(instance, id, token);
    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) =>
        fixture.InboxStore.ListDefinitionFanoutTargetsAsync(id, token);
    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) =>
        fixture.InboxStore.GetMatchSnapshotAsync(request, token);
    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) =>
        fixture.InboxStore.ListReceivedAsync(after, max, token);
    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) =>
        fixture.InboxStore.ListHandoffRetriesAsync(at, max, token);
    public Task MarkPoisonedAsync(EventId id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
        fixture.InboxStore.MarkPoisonedAsync(id, state, code, detail, token);
    public Task RecordHandoffFailureAsync(EventId id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) =>
        fixture.InboxStore.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
    public Task MarkPoisonedAsync(InboxRecordIdentity id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
        fixture.InboxStore.MarkPoisonedAsync(id, state, code, detail, token);
    public Task RecordHandoffFailureAsync(InboxRecordIdentity id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) =>
        fixture.InboxStore.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
}
