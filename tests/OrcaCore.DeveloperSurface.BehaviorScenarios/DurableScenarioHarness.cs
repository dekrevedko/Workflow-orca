using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Providers.Dag;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using DurableWorkflowEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.DeveloperSurface.BehaviorScenarios;

internal sealed class DurableScenarioProvider :
    IWorkflowEventStore,
    IWorkflowInboxStore,
    IWorkflowStartIdempotencyStore,
    IWorkflowOutboxStore,
    IWorkflowProjectionStore,
    IWorkflowOperationalStore,
    ITimerScheduler,
    IMessageDispatcher,
    IResourcePoolStore,
    ICheckpointGuardedResourceGovernanceStore,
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
    private readonly Type[] nativeEventPorts;
    private readonly IWorkflowInboxStore inboxStore;
    private readonly IWorkflowStartIdempotencyStore startStore;
    private readonly IWorkflowOutboxStore outboxStore;
    private readonly IWorkflowProjectionStore projectionStore;
    private readonly IWorkflowOperationalStore operationalStore;
    private readonly ITimerScheduler timerScheduler;
    private readonly IMessageDispatcher dispatcher;
    private readonly IResourcePoolStore resourcePoolStore;
    private readonly IDurableResourceGovernanceStore governanceStore;

    // Independent providers are isolated. Replacement hosts over the same
    // provider must address the same persisted governance partition.
    internal string Partition { get; } = $"scenario-{Guid.NewGuid():N}";
    internal IWorkflowEventStore NativeEvents => eventStore;
    internal Action<ProviderCommitBatch>? AfterSuccessfulAppend { get; set; }
    internal Action? AfterContinuationClaim { get; set; }
    internal TimeSpan? ContinuationClaimLease { get; init; }

    internal DurableScenarioProvider(TimeProvider? timeProvider = null)
    {
        var registrations = new ServiceCollection();
        if (timeProvider is not null)
        {
            registrations.AddSingleton(timeProvider);
        }

        registrations.AddOrcaCoreInMemoryDurableProvider();
        services = registrations.BuildServiceProvider();
        eventStore = services.GetRequiredService<IWorkflowEventStore>();
        nativeEventPorts = registrations
            .Where(port => port.Lifetime == ServiceLifetime.Singleton && port.ServiceType.IsInterface &&
                !port.ServiceType.IsVisible && ReferenceEquals(eventStore, services.GetRequiredService(port.ServiceType)))
            .Select(port => port.ServiceType)
            .ToArray();
        inboxStore = services.GetRequiredService<IWorkflowInboxStore>();
        startStore = services.GetRequiredService<IWorkflowStartIdempotencyStore>();
        outboxStore = services.GetRequiredService<IWorkflowOutboxStore>();
        projectionStore = services.GetRequiredService<IWorkflowProjectionStore>();
        operationalStore = services.GetRequiredService<IWorkflowOperationalStore>();
        timerScheduler = services.GetRequiredService<ITimerScheduler>();
        dispatcher = services.GetRequiredService<IMessageDispatcher>();
        resourcePoolStore = services.GetRequiredService<IResourcePoolStore>();
        governanceStore = services.GetRequiredService<IDurableResourceGovernanceStore>();
    }

    internal void AddRoleTo(IServiceCollection target)
    {
        target.AddSingleton<IWorkflowEventStore>(this);
        // Inbox selection and execution authority are native companion interfaces.
        // Keep the event and outbox decorators that own the scenario barriers.
        target.AddSingleton(inboxStore);
        target.AddSingleton(startStore);
        target.AddSingleton<IWorkflowOutboxStore>(this);
        target.AddSingleton<IWorkflowProjectionStore>(this);
        target.AddSingleton<IWorkflowOperationalStore>(this);
        target.AddSingleton<ITimerScheduler>(this);
        target.AddSingleton<IMessageDispatcher>(this);
        target.AddSingleton<IResourcePoolStore>(this);
        target.AddSingleton<IDurableResourceGovernanceStore>(this);
        target.AddSingleton<IDurableProviderRole>(ScenarioProviderRole.Instance);

        // The contract catalog is an internal companion port of the shared event store.
        // Keep the scenario decorators above and forward only missing native ports.
        foreach (var port in nativeEventPorts)
            target.TryAdd(ServiceDescriptor.Singleton(port, eventStore));
    }

    public Task RefreshStuckStateAsync(
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken) =>
        operationalStore.RefreshStuckStateAsync(request, cancellationToken);

    public Task<WorkflowOperatorStatistics> GetOperatorStatisticsAsync(CancellationToken cancellationToken) =>
        operationalStore.GetOperatorStatisticsAsync(cancellationToken);

    public Task<Option<CheckpointWrite>> LoadCheckpointAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        eventStore.LoadCheckpointAsync(instanceId, cancellationToken);

    public async Task<Result<AppendEventsResult>> AppendAsync(
        ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        var result = await eventStore.AppendAsync(batch, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            AfterSuccessfulAppend?.Invoke(batch);
        }

        return result;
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

    public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        startStore.GetStartedAsync(idempotencyKey, cancellationToken);

    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        int maxCount,
        CancellationToken cancellationToken) =>
        outboxStore.ClaimAsync(maxCount, cancellationToken);

    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        OutboxClaimRequest request,
        CancellationToken cancellationToken)
    {
        if (ContinuationClaimLease is { } lease && request.KindSelector?.Include?.SetEquals([OutboxKinds.Continue]) == true)
            request = request with { LeaseDuration = lease };
        var records = await outboxStore.ClaimAsync(request, cancellationToken).ConfigureAwait(false);
        if (AfterContinuationClaim is { } onClaim &&
            records.Any(record => string.Equals(record.Kind, OutboxKinds.Continue, StringComparison.Ordinal)))
        {
            onClaim();
        }

        return records;
    }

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

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        projectionStore.FindActiveWaitsAsync(
            definitionId,
            eventName,
            correlationId,
            cancellationToken);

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

    public Task UpsertPoolAsync(
        ResourcePoolDefinition definition,
        CancellationToken cancellationToken) =>
        resourcePoolStore.UpsertPoolAsync(definition, cancellationToken);

    public Task<ResourcePoolAcquireResult> AcquireAsync(
        ResourcePoolAcquireRequest request,
        CancellationToken cancellationToken) =>
        resourcePoolStore.AcquireAsync(request, cancellationToken);

    public Task<ResourcePoolReleaseResult> ReleaseAsync(
        ResourcePoolReleaseRequest request,
        CancellationToken cancellationToken) =>
        resourcePoolStore.ReleaseAsync(request, cancellationToken);

    public Task<Option<ResourcePoolSnapshot>> GetPoolAsync(
        string poolName,
        CancellationToken cancellationToken) =>
        resourcePoolStore.GetPoolAsync(poolName, cancellationToken);

    public Task<IReadOnlyList<ResourcePoolSnapshot>> ListPoolsAsync(
        CancellationToken cancellationToken) =>
        resourcePoolStore.ListPoolsAsync(cancellationToken);

    public Task<ResourcePoolExpiryResult> ExpireTicketsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        resourcePoolStore.ExpireTicketsAsync(now, cancellationToken);

    public Task<Option<ResourcePoolReleaseEvidence>> GetReleaseEvidenceAsync(
        LeaseProtectionToken protectionToken,
        CancellationToken cancellationToken = default) =>
        resourcePoolStore.GetReleaseEvidenceAsync(protectionToken, cancellationToken);

    public Task<Option<LeaseProtectionToken>> GetConfirmationBindingAsync(
        StopConfirmationId confirmationId,
        CancellationToken cancellationToken = default) =>
        resourcePoolStore.GetConfirmationBindingAsync(confirmationId, cancellationToken);

    public Task<ResourcePoolStopConfirmationStatus> ConfirmAndReleaseAsync(
        ResourcePoolStopConfirmationRequest request,
        CancellationToken cancellationToken = default) =>
        resourcePoolStore.ConfirmAndReleaseAsync(request, cancellationToken);

    public Task PurgeReleaseEvidenceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default) =>
        resourcePoolStore.PurgeReleaseEvidenceAsync(instanceId, cancellationToken);

    public ValueTask<ResourceGovernanceHead> LoadLatestAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default) =>
        governanceStore.LoadLatestAsync(partitionId, cancellationToken);

    public ValueTask<ResourceGovernanceStream> LoadAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default) =>
        governanceStore.LoadAsync(partitionId, cancellationToken);

    public ValueTask<ResourceGovernanceAppendResult> AppendAsync(
        ResourceGovernancePartitionId partitionId,
        long expectedVersion,
        IReadOnlyList<ResourceGovernanceRecord> records,
        CancellationToken cancellationToken = default) =>
        governanceStore.AppendAsync(partitionId, expectedVersion, records, cancellationToken);

    public ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken cancellationToken = default) =>
        ((ICheckpointGuardedResourceGovernanceStore)governanceStore).AppendIfCurrentAsync(partitionId, expectedVersion, records, checkpoints, cancellationToken);

    public ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
        ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records,
        InstanceId instance, long workflowVersion, CancellationToken ct) =>
        ((ICheckpointGuardedResourceGovernanceStore)governanceStore).AppendIfWorkflowHeadCurrentAsync(partition, expected, records, instance, workflowVersion, ct);

    public void Dispose() => services.Dispose();

    private sealed record ScenarioProviderRole : IDurableProviderRole
    {
        internal static ScenarioProviderRole Instance { get; } = new();
        public string Name => "scenario-in-memory";
        public bool IsDevelopmentOnly => true;
    }
}

internal sealed class DurableScenarioRuntime : IDisposable
{
    private readonly ServiceProvider services;
    private readonly IWorkflowDefinitionRegistry registry;
    private readonly ProcessLocalEventRouter events;
    private readonly Dictionary<DefinitionId, object> handles = [];
    private readonly Dictionary<InstanceId, WorkflowInstanceHandle> instances = [];
    private readonly string eventSourceId = Guid.NewGuid().ToString("N");
    private long eventSequence;

    private DurableScenarioRuntime(ServiceProvider services)
    {
        this.services = services;
        registry = services.GetRequiredService<IWorkflowDefinitionRegistry>();
        events = services.GetRequiredService<ProcessLocalEventRouter>();
    }

    internal IServiceProvider Services => services;

    internal IResourcePoolStore ResourcePools => services.GetRequiredService<IResourcePoolStore>();

    internal IDurableResourcePoolManagement ResourceManagement =>
        services.GetRequiredService<IDurableResourcePoolManagement>();

    internal IDurableResourceLeaseRecovery LeaseRecovery =>
        services.GetRequiredService<IDurableResourceLeaseRecovery>();

    internal IDurableResourceLeaseDiagnostics LeaseDiagnostics =>
        services.GetRequiredService<IDurableResourceLeaseDiagnostics>();

    internal static DurableScenarioRuntime Create(
        DurableScenarioProvider provider,
        TimeProvider? timeProvider = null,
        int maxConcurrentExecutionPaths = 4,
        IEnumerable<DurableResourcePoolDefinition>? resourcePools = null,
        Action<IServiceCollection>? configureServices = null,
        string? partition = null,
        Func<IResourcePoolStore, IResourcePoolStore>? decorateResourcePools = null)
    {
        var registrations = new ServiceCollection();
        provider.AddRoleTo(registrations);
        registrations.AddSingleton(timeProvider ?? TimeProvider.System);
        configureServices?.Invoke(registrations);
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
            {
                MaxConcurrentExecutionPathsPerInstance = maxConcurrentExecutionPaths,
                StepThrottles = []
            },
            ResourcePools = new DurableResourcePoolOptions
            {
                PartitionId = ResourceGovernancePartitionId.Create(
                    partition ?? provider.Partition),
                Pools = resourcePools?.ToArray() ?? []
            }
        });
        registrations.AddSingleton<ProcessLocalEventRouter>();
        if (decorateResourcePools is not null)
        {
            var original = registrations.Last(descriptor =>
                descriptor.ServiceType == typeof(IResourcePoolStore));
            registrations.Remove(original);
            registrations.AddSingleton<IResourcePoolStore>(provider =>
                decorateResourcePools(ResolveResourcePoolStore(provider, original)));
        }

        return new DurableScenarioRuntime(registrations.BuildServiceProvider());
    }

    private static IResourcePoolStore ResolveResourcePoolStore(
        IServiceProvider provider,
        ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is IResourcePoolStore instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (IResourcePoolStore)descriptor.ImplementationFactory(provider);
        }

        return (IResourcePoolStore)ActivatorUtilities.CreateInstance(
            provider,
            descriptor.ImplementationType!);
    }

    internal DurableDefinitionHandle<TInput> Register<TInput>(
        DurableWorkflowDefinition<TInput> definition)
    {
        var handle = registry.Register(definition).GetHandleOrThrow();
        handles[definition.DefinitionId] = handle;
        return handle;
    }

    internal DurableDefinitionHandle<TInput, TOutput> Register<TInput, TOutput>(
        DurableWorkflowDefinition<TInput, TOutput> definition)
    {
        var handle = registry.Register(definition).GetHandleOrThrow();
        handles[definition.DefinitionId] = handle;
        return handle;
    }

    internal async ValueTask<DurableScenarioStartResult> StartOrGetAsync<TInput, TState>(
        string idempotencyKey,
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        TInput input,
        CancellationToken cancellationToken)
    {
        _ = definitionVersion;
        var handle = (DurableDefinitionHandle<TInput>)handles[definitionId];
        var started = await handle.StartOrGetAsync(
            input,
            StartIdempotencyKey.Create(idempotencyKey),
            cancellationToken).ConfigureAwait(false);
        var instance = started.GetHandleOrThrow();
        instances[instance.InstanceId] = instance;
        return new DurableScenarioStartResult(instance.InstanceId, instance);
    }

    // StartOrGet can yield at a protected exit. Run the real hosted scheduler
    // over committed continuations before checking the final lease evidence.
    internal async Task CompleteScheduledVisitsAsync(DurableScenarioProvider provider, WorkflowInstanceHandle instance)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static bool IsTerminal(WorkflowInstanceStatus status) => status is
            WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Failed or
            WorkflowInstanceStatus.Cancelled or WorkflowInstanceStatus.Terminated or
            WorkflowInstanceStatus.TimedOut;

        void ObserveCommit(ProviderCommitBatch batch)
        {
            if (batch.StreamId.InstanceId.Equals(instance.InstanceId) &&
                batch.ProjectionOperations.Any(operation => operation.InstanceSnapshot is { } snapshot && IsTerminal(snapshot.Status)))
            {
                terminal.TrySetResult();
            }
        }

        if (!IsTerminal((await instance.GetSnapshotAsync(deadline.Token)).Status))
        {
            var hosted = services.GetServices<IHostedService>().ToArray();
            provider.AfterSuccessfulAppend += ObserveCommit;
            try
            {
                await Task.WhenAll(hosted.Select(service => service.StartAsync(deadline.Token)));
                if (!IsTerminal((await instance.GetSnapshotAsync(deadline.Token)).Status))
                    await terminal.Task.WaitAsync(deadline.Token);
            }
            finally
            {
                provider.AfterSuccessfulAppend -= ObserveCommit;
                await Task.WhenAll(hosted.Reverse().Select(service => service.StopAsync(CancellationToken.None)));
            }
        }

        var snapshot = await instance.GetSnapshotAsync(deadline.Token);
        if (snapshot.Status != WorkflowInstanceStatus.Completed)
        {
            throw new InvalidOperationException($"Expected lease workflow completion, got {snapshot.Status}.");
        }
    }

    internal async ValueTask<ProcessLocalEventRouteResult> RaiseEventAsync(
        InstanceId instanceId,
        string eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken = default)
    {
        var sequence = Interlocked.Increment(ref eventSequence);
        return await events.RouteToInstanceAsync(
            instanceId,
            ProcessLocalInboundEvent.Create(
                EventId.Create($"scenario-event-{eventSourceId}-{sequence}"),
                EventName.Create(eventName),
                correlationId,
                DateTimeOffset.UtcNow),
            cancellationToken).ConfigureAwait(false);
    }

    internal ValueTask<WorkflowInstanceSnapshot> GetSnapshotAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default) =>
        instances[instanceId].GetSnapshotAsync(cancellationToken);

    public void Dispose() => services.Dispose();
}

internal sealed record DurableScenarioStartResult(
    InstanceId InstanceId,
    WorkflowInstanceHandle Handle);
