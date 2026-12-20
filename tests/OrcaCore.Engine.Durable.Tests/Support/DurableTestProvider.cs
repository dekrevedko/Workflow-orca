using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Providers.Dag;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using DurableWorkflowEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Engine.Durable.Tests.Support;

/// <summary>
/// Test-local view over the public in-memory provider registration. The product implementation
/// remains internal; durable-engine tests consume only the provider ports they own.
/// </summary>
internal sealed class DurableTestStore :
    IWorkflowEventStore,
    IWorkflowInboxStore,
    IWorkflowStartIdempotencyStore,
    IWorkflowOutboxStore,
    IWorkflowProjectionStore,
    ITimerScheduler,
    IMessageDispatcher,
    IDisposable
{
    public Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(
        WorkflowStreamId streamId, CancellationToken cancellationToken) =>
        eventStore.LoadDagRunCheckpointAsync(streamId, cancellationToken);

    public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(
        DagRunStartKeyV1 startKey, CancellationToken cancellationToken) =>
        eventStore.GetDagRunByStartKeyAsync(startKey, cancellationToken);

    public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(
        WorkflowStreamId streamId, StreamVersion afterVersion, CancellationToken cancellationToken) =>
        eventStore.LoadDagRunTailAsync(streamId, afterVersion, cancellationToken);

    public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(
        DagRunLeaseRequestV1 request, CancellationToken cancellationToken) =>
        eventStore.AcquireDagRunLeaseAsync(request, cancellationToken);

    public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(
        DagRunLeaseRequestV1 request, CancellationToken cancellationToken) =>
        eventStore.RenewDagRunLeaseAsync(request, cancellationToken);

    public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(
        DagRunFenceV1 fence, CancellationToken cancellationToken) =>
        eventStore.ReleaseDagRunLeaseAsync(fence, cancellationToken);

    public Task CancelDagRunLeaseRequestAsync(
        Guid runId, Guid ownerId, Guid requestId, CancellationToken cancellationToken) =>
        eventStore.CancelDagRunLeaseRequestAsync(runId, ownerId, requestId, cancellationToken);

    public Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(
        DagRunDiscoveryRequestV1 request, CancellationToken cancellationToken) =>
        eventStore.ListRecoverableDagRunsAsync(request, cancellationToken);

    public Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(
        DagRunSubscriptionV1 subscription, CancellationToken cancellationToken) =>
        eventStore.SubscribeDagRunAsync(subscription, cancellationToken);

    public Task UnsubscribeDagRunAsync(Guid subscriptionId, Guid recipientHostId,
        CancellationToken cancellationToken) =>
        eventStore.UnsubscribeDagRunAsync(subscriptionId, recipientHostId, cancellationToken);

    public Task<int> PruneExpiredDagRunObserversAsync(
        int maxCount, CancellationToken cancellationToken) =>
        eventStore.PruneExpiredDagRunObserversAsync(maxCount, cancellationToken);

    private readonly ServiceProvider services;
    private readonly IWorkflowEventStore eventStore;
    internal IWorkflowContractCatalog ContractCatalog => services.GetRequiredService<IWorkflowContractCatalog>();
    internal IWorkflowEventStore Events => eventStore;
    internal IWorkflowInboxStore Inbox => inboxStore;
    private readonly IWorkflowInboxStore inboxStore;
    private readonly IWorkflowStartIdempotencyStore startStore;
    private readonly IWorkflowOutboxStore outboxStore;
    private readonly IWorkflowProjectionStore projectionStore;
    private readonly ITimerScheduler timerScheduler;
    internal ITimerScheduler TimerScheduler => timerScheduler;
    private readonly IMessageDispatcher dispatcher;

    internal DurableTestStore(TimeProvider? timeProvider = null)
    {
        var registrations = new ServiceCollection();
        if (timeProvider is not null)
        {
            registrations.AddSingleton(timeProvider);
        }

        registrations.AddOrcaCoreInMemoryDurableProvider();
        services = registrations.BuildServiceProvider();
        eventStore = services.GetRequiredService<IWorkflowEventStore>();
        inboxStore = services.GetRequiredService<IWorkflowInboxStore>();
        startStore = services.GetRequiredService<IWorkflowStartIdempotencyStore>();
        outboxStore = services.GetRequiredService<IWorkflowOutboxStore>();
        projectionStore = services.GetRequiredService<IWorkflowProjectionStore>();
        timerScheduler = services.GetRequiredService<ITimerScheduler>();
        dispatcher = services.GetRequiredService<IMessageDispatcher>();
    }

    public Task<Option<CheckpointWrite>> LoadCheckpointAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        eventStore.LoadCheckpointAsync(instanceId, cancellationToken);

    internal Func<ProviderCommitBatch, CancellationToken, Task>? BeforeAppend { get; set; }

    public Task<Result<AppendEventsResult>> AppendAsync(
        ProviderCommitBatch batch,
        CancellationToken cancellationToken) =>
        BeforeAppend is { } before
            ? AppendAfterGateAsync(batch, before, cancellationToken)
            : eventStore.AppendAsync(batch, cancellationToken);

    private async Task<Result<AppendEventsResult>> AppendAfterGateAsync(
        ProviderCommitBatch batch,
        Func<ProviderCommitBatch, CancellationToken, Task> before,
        CancellationToken cancellationToken)
    {
        await before(batch, cancellationToken);
        return await eventStore.AppendAsync(batch, cancellationToken);
    }

    public Task<IReadOnlyList<DurableWorkflowEvent>> LoadTailAsync(
        WorkflowStreamId streamId,
        StreamVersion afterVersion,
        CancellationToken cancellationToken) =>
        eventStore.LoadTailAsync(streamId, afterVersion, cancellationToken);

    public Task<Option<InboxRecord>> GetAsync(
        InstanceId instanceId,
        EventId eventId,
        CancellationToken cancellationToken) =>
        inboxStore.GetAsync(instanceId, eventId, cancellationToken);

    public Task<Option<InboxRecord>> GetByEventIdAsync(
        EventId eventId,
        CancellationToken cancellationToken) =>
        inboxStore.GetByEventIdAsync(eventId, cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptAsync(
        InboxAcceptance acceptance,
        CancellationToken cancellationToken) =>
        inboxStore.AcceptAsync(acceptance, cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(
        InboxDefinitionFanoutAcceptance acceptance,
        CancellationToken cancellationToken) =>
        inboxStore.AcceptDefinitionFanoutAsync(acceptance, cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(
        InboxStartOrDeliverAcceptance acceptance,
        CancellationToken cancellationToken) =>
        inboxStore.AcceptStartOrDeliverAsync(acceptance, cancellationToken);

    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        string startIdempotencyKey,
        CancellationToken cancellationToken) =>
        inboxStore.GetStartIntentAsync(startIdempotencyKey, cancellationToken);

    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(
        EventId eventId,
        CancellationToken cancellationToken) =>
        inboxStore.ListDefinitionFanoutTargetsAsync(eventId, cancellationToken);

    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
        InboxMatchRequest request,
        CancellationToken cancellationToken) =>
        inboxStore.GetMatchSnapshotAsync(request, cancellationToken);

    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
        long afterAcceptanceSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        inboxStore.ListReceivedAsync(afterAcceptanceSequence, maxCount, cancellationToken);

    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
        DateTimeOffset eligibleAt,
        int maxCount,
        CancellationToken cancellationToken) =>
        inboxStore.ListHandoffRetriesAsync(eligibleAt, maxCount, cancellationToken);

    public Task MarkPoisonedAsync(
        EventId eventId,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        inboxStore.MarkPoisonedAsync(eventId, expectedState, code, detail, cancellationToken);

    public Task MarkPoisonedAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        inboxStore.MarkPoisonedAsync(recordIdentity, expectedState, code, detail, cancellationToken);

    public Task RecordHandoffFailureAsync(
        EventId eventId,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        inboxStore.RecordHandoffFailureAsync(
            eventId,
            expectedState,
            expectedFailureCount,
            maxFailureCount,
            retryNotBefore,
            code,
            detail,
            cancellationToken);

    public Task RecordHandoffFailureAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        inboxStore.RecordHandoffFailureAsync(
            recordIdentity,
            expectedState,
            expectedFailureCount,
            maxFailureCount,
            retryNotBefore,
            code,
            detail,
            cancellationToken);

    public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        startStore.GetStartedAsync(idempotencyKey, cancellationToken);

    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        int maxCount,
        CancellationToken cancellationToken) =>
        outboxStore.ClaimAsync(maxCount, cancellationToken);

    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        OutboxClaimRequest request,
        CancellationToken cancellationToken) =>
        outboxStore.ClaimAsync(request, cancellationToken);

    public Task<Option<OutboxRecordState>> GetStateAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken) =>
        outboxStore.GetStateAsync(outboxRecordId, cancellationToken);

    public Task<bool> MarkAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        OutboxRecordState state,
        CancellationToken cancellationToken) =>
        outboxStore.MarkAsync(outboxRecordId, dispatchAttempt, state, cancellationToken);

    public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) =>
        outboxStore.GetDispatchSnapshotAsync(id, token);

    public Task<bool> MarkPoisonedAsync(
        OutboxRecordId outboxRecordId, int dispatchAttempt, string code, string? detail, CancellationToken cancellationToken) =>
        outboxStore.MarkPoisonedAsync(outboxRecordId, dispatchAttempt, code, detail, cancellationToken);

    public Task<bool> ReleaseAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        CancellationToken cancellationToken) =>
        outboxStore.ReleaseAsync(outboxRecordId, dispatchAttempt, cancellationToken);

    public Task ApplyAsync(
        IReadOnlyList<ProjectionWrite> operations,
        CancellationToken cancellationToken) =>
        projectionStore.ApplyAsync(operations, cancellationToken);

    public Task<Option<WorkflowProjectionSnapshot>> GetAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        projectionStore.GetAsync(instanceId, cancellationToken);

    internal Func<Task>? AfterWaitRead { get; set; }

    public async Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken)
    {
        var observed = await projectionStore.FindActiveWaitsAsync(
            definitionId, eventName, correlationId, cancellationToken);
        if (AfterWaitRead is { } intercept) await intercept();
        return observed;
    }

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(
        CancellationToken cancellationToken) =>
        projectionStore.ListLeaseRecoveryCandidatesAsync(cancellationToken);

    public Task ScheduleAsync(
        TimerScheduleRequest request,
        CancellationToken cancellationToken) =>
        timerScheduler.ScheduleAsync(request, cancellationToken);

    public Task<IReadOnlyList<FireTimerCommand>> ClaimDueAsync(
        DateTimeOffset dueAtOrBefore,
        int maxCount,
        CancellationToken cancellationToken) =>
        timerScheduler.ClaimDueAsync(dueAtOrBefore, maxCount, cancellationToken);

    public Task<IReadOnlyList<FireTimerCommand>> ClaimDueAsync(
        TimerClaimRequest request,
        CancellationToken cancellationToken) =>
        timerScheduler.ClaimDueAsync(request, cancellationToken);

    public Task CompleteAsync(TimerId timerId, CancellationToken cancellationToken) =>
        timerScheduler.CompleteAsync(timerId, cancellationToken);

    public Task ReleaseAsync(TimerId timerId, CancellationToken cancellationToken) =>
        timerScheduler.ReleaseAsync(timerId, cancellationToken);

    public Task<DispatchResult> DispatchAsync(
        OutboxWrite record,
        CancellationToken cancellationToken) =>
        dispatcher.DispatchAsync(record, cancellationToken);

    public void Dispose() => services.Dispose();
}

/// <summary>Test-local view over the public in-memory resource-pool provider port.</summary>
internal sealed class DurableTestResourcePoolStore : IResourcePoolStore, IDisposable
{
    private readonly ServiceProvider services;
    private readonly IResourcePoolStore inner;

    internal DurableTestResourcePoolStore()
    {
        var registrations = new ServiceCollection();
        registrations.AddOrcaCoreInMemoryDurableProvider();
        services = registrations.BuildServiceProvider();
        inner = services.GetRequiredService<IResourcePoolStore>();
    }

    public Task UpsertPoolAsync(
        ResourcePoolDefinition definition,
        CancellationToken cancellationToken) =>
        inner.UpsertPoolAsync(definition, cancellationToken);

    public Task<ResourcePoolAcquireResult> AcquireAsync(
        ResourcePoolAcquireRequest request,
        CancellationToken cancellationToken) =>
        inner.AcquireAsync(request, cancellationToken);

    public Task<ResourcePoolReleaseResult> ReleaseAsync(
        ResourcePoolReleaseRequest request,
        CancellationToken cancellationToken) =>
        inner.ReleaseAsync(request, cancellationToken);

    public Task<Option<ResourcePoolSnapshot>> GetPoolAsync(
        string poolName,
        CancellationToken cancellationToken) =>
        inner.GetPoolAsync(poolName, cancellationToken);

    public Task<IReadOnlyList<ResourcePoolSnapshot>> ListPoolsAsync(
        CancellationToken cancellationToken) =>
        inner.ListPoolsAsync(cancellationToken);

    public Task<ResourcePoolExpiryResult> ExpireTicketsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        inner.ExpireTicketsAsync(now, cancellationToken);

    public void Dispose() => services.Dispose();
}
