using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using DurableWorkflowEvent = global::OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore(SqlServerStateDocumentStore documents, TimeProvider timeProvider) :
    IWorkflowEventStore,
    IWorkflowInboxStore,
    ISubscriptionInbox,
    IWorkflowStartIdempotencyStore,
    IWorkflowOutboxStore,
    IGroupedContinuationClaims,
    IWorkflowProjectionStore,
    IWorkflowOperationalStore,
    IHostedOperatorStatistics,
    IWorkflowProviderMaintenanceStore,
    IFencedTimerScheduler
{
    public Task<Option<CheckpointWrite>> LoadCheckpointAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.LoadCheckpointAsync(instanceId, cancellationToken), cancellationToken);

    public Task<Result<AppendEventsResult>> AppendAsync(
        ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.StreamId.AggregateKind == DurableAggregateKind.DagRun && batch.DagRun is not null)
            return DagStore.AppendAsync(batch, cancellationToken);
        _ = batch.StreamId.InstanceId;
        if (batch.DagRun is not null) throw new InvalidOperationException("Workflow append cannot contain a DAG append.");
        batch = WorkflowWriteSet.Capture(batch);
        if (!WorkflowWriteSet.TargetsOnlyStream(batch))
            return Task.FromResult(InstanceAuthority.Conflict());
        return AppendWorkflowAsync(batch, cancellationToken);
    }

    public Task<IReadOnlyList<DurableWorkflowEvent>> LoadTailAsync(
        WorkflowStreamId streamId,
        StreamVersion afterVersion,
        CancellationToken cancellationToken)
    {
        _ = streamId.InstanceId;
        return ReadAsync(engine => engine.LoadTailAsync(streamId, afterVersion, cancellationToken), cancellationToken);
    }

    public Task<InboxAcceptanceCommitResult> AcceptAsync(
        InboxAcceptance acceptance,
        CancellationToken cancellationToken) =>
        ExecuteAsync(engine => engine.AcceptAsync(acceptance, cancellationToken), cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptSubscriptionsAsync(
        InboxAcceptance acceptance, int maximumTargetCount, CancellationToken token) =>
        ExecuteAsync(engine => engine.AcceptSubscriptionsAsync(acceptance, maximumTargetCount, token), token);

    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(
        InboxDefinitionFanoutAcceptance acceptance,
        CancellationToken cancellationToken) =>
        ExecuteAsync(engine => engine.AcceptDefinitionFanoutAsync(acceptance, cancellationToken), cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(
        InboxStartOrDeliverAcceptance acceptance,
        CancellationToken cancellationToken) =>
        ExecuteAsync(engine => engine.AcceptStartOrDeliverAsync(acceptance, cancellationToken), cancellationToken);

    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        string startIdempotencyKey,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetStartIntentAsync(startIdempotencyKey, cancellationToken), cancellationToken);

    public Task<Option<InboxRecord>> GetByEventIdAsync(
        EventId eventId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetByEventIdAsync(eventId, cancellationToken), cancellationToken);

    public Task<Option<InboxRecord>> GetAsync(
        InstanceId instanceId,
        EventId eventId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetAsync(instanceId, eventId, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(
        EventId eventId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.ListDefinitionFanoutTargetsAsync(eventId, cancellationToken), cancellationToken);

    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
        InboxMatchRequest request,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetMatchSnapshotAsync(request, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
        long afterAcceptanceSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        ReadAsync(
            engine => engine.ListReceivedAsync(afterAcceptanceSequence, maxCount, cancellationToken),
            cancellationToken);

    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
        DateTimeOffset eligibleAt,
        int maxCount,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.ListHandoffRetriesAsync(eligibleAt, maxCount, cancellationToken), cancellationToken);

    public Task MarkPoisonedAsync(
        EventId eventId,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteInboxFailureAsync(
            engine => engine.MarkPoisonedAsync(eventId, expectedState, code, detail, cancellationToken),
            cancellationToken);

    public Task MarkPoisonedAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteInboxFailureAsync(
            engine => engine.MarkPoisonedAsync(recordIdentity, expectedState, code, detail, cancellationToken),
            cancellationToken);

    public Task RecordHandoffFailureAsync(
        EventId eventId,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteInboxFailureAsync(
            engine => engine.RecordHandoffFailureAsync(
                eventId,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken),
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
        ExecuteInboxFailureAsync(
            engine => engine.RecordHandoffFailureAsync(
                recordIdentity,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken),
            cancellationToken);

    public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetStartedAsync(idempotencyKey, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        int maxCount,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.ClaimAsync(maxCount, cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        OutboxClaimRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Grouping?.Validate(request);
        // Never let a successful claim wait on an unrelated repair transaction.
        // Give one missing binding a turn even under sustained eligible traffic.
        if (request.Capabilities is { } worker && request.KindSelector?.Matches(OutboxKinds.Continue) != false)
        {
            Guid? deferred;
            lock (repairGate) { deferred = pendingRepair; pendingRepair = null; }
            if (deferred is { } id) await RepairAsync(id, worker, cancellationToken).ConfigureAwait(false);
        }
        List<Guid>? missing = null;
        SqlServerWorkflowStateEngine? transactionState = null;
        var result = await ExecuteClaimAsync(engine =>
        {
            transactionState = engine;
            missing = engine.MissingActivations;
            return engine.ClaimAsync(request, cancellationToken);
        }, cancellationToken, request, rows => rows.Count != 0 || transactionState!.RecordedRefusal).ConfigureAwait(false);
        if (request.Capabilities is { } capabilities && missing is { Count: > 0 })
        {
            var next = ChooseRepair(missing);
            if (result.Count == 0) await RepairAsync(next, capabilities, cancellationToken).ConfigureAwait(false);
            else lock (repairGate) pendingRepair = next;
        }
        return result;
    }

    public Task<Option<OutboxRecordState>> GetStateAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetStateAsync(outboxRecordId, cancellationToken), cancellationToken);

    public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetDispatchSnapshotAsync(outboxRecordId, cancellationToken), cancellationToken);

    public Task<bool> MarkAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        OutboxRecordState state,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.MarkAsync(outboxRecordId, dispatchAttempt, state, cancellationToken), cancellationToken);

    public Task<bool> MarkPoisonedAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.MarkPoisonedAsync(outboxRecordId, dispatchAttempt, code, detail, cancellationToken), cancellationToken);

    public Task<bool> ReleaseAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.ReleaseAsync(outboxRecordId, dispatchAttempt, cancellationToken), cancellationToken);

    public Task ApplyAsync(
        IReadOnlyList<ProjectionWrite> operations,
        CancellationToken cancellationToken)
    {
        var captured = WorkflowWriteSet.CaptureProjections(operations);
        return documents.ExecuteAsync(SqlServerStateDocumentStore.WorkflowStateKey, Restore,
            async engine =>
            {
                await engine.ApplyAsync(captured, cancellationToken).ConfigureAwait(false);
                return true;
            }, Capture, cancellationToken, beforeLock: (connection, transaction) =>
                Authority.LockProjectionImportAsync(connection, transaction, captured, cancellationToken));
    }

    public Task<Option<WorkflowProjectionSnapshot>> GetAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.GetAsync(instanceId, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        ReadAsync(
            engine => engine.FindActiveWaitsAsync(definitionId, eventName, correlationId, cancellationToken),
            cancellationToken);

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        EventContractVersion eventContractVersion,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        ReadAsync(
            engine => engine.FindActiveWaitsAsync(
                definitionId,
                eventName,
                eventContractVersion,
                correlationId,
                cancellationToken),
            cancellationToken);

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.ListLeaseRecoveryCandidatesAsync(cancellationToken), cancellationToken);

    public InstanceAuthorityClock InstanceAuthorityClock { get; } = new();

    public Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(
        int maxCount, TimeSpan leaseDuration, CancellationToken token) =>
        ExecuteClaimAsync(engine => engine.ClaimTimersAsync(maxCount, leaseDuration, token), token);

    public Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token) =>
        ExecuteClaimAsync(engine => engine.SettleTimerAsync(claim, complete, token), token);

    // Capture the transaction after the workflow lock, sample time after loading
    // the document, and apply the claim before releasing the same exclusion.
    private Task<TResult> ExecuteClaimAsync<TResult>(
        Func<SqlServerWorkflowStateEngine, Task<TResult>> operation, CancellationToken token,
        OutboxClaimRequest? request = null, Func<TResult, bool>? shouldSave = null)
    {
        Func<Task<DateTimeOffset>> readClock = null!;
        Func<SqlServerWorkflowStateEngine, Task>? loadTargets = null;
        // External claims can close a redrive whose proof expired since scheduling.
        // Such a claim must save its episode and audit even when it returns no rows.
        var outboxOnly = request?.Capabilities is not null &&
            request.KindSelector?.Matches(OutboxKinds.WorkflowEvent) == false;
        return documents.ExecuteAsync<SqlServerWorkflowStateEngine, TResult>(
            SqlServerStateDocumentStore.WorkflowStateKey, outboxOnly ? RestoreOutbox : Restore,
            async engine =>
            {
                if (loadTargets is not null) await loadTargets(engine).ConfigureAwait(false);
                engine.ClaimTime = InstanceAuthorityClock.TestUtcNow?.Invoke() ?? await readClock().ConfigureAwait(false);
                return await operation(engine).ConfigureAwait(false);
            }, outboxOnly ? CaptureOutbox : Capture, token,
            async (connection, transaction) =>
            {
                if (request is null && WorkerSettlement.Current is { } grant)
                    await CheckIncarnationAsync(connection, transaction, grant, token).ConfigureAwait(false);
                if (request?.Capabilities is { } capabilities)
                {
                    await CheckIncarnationAsync(connection, transaction, capabilities, token).ConfigureAwait(false);
                    if (request.KindSelector?.Matches(OutboxKinds.Continue) != false)
                        loadTargets = engine => LoadTargetsAsync(connection, transaction, engine, capabilities, token);
                }
                readClock = async () =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "select todatetimeoffset(sysutcdatetime(), '+00:00')";
                    return (DateTimeOffset)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
                };
            }, shouldSave: shouldSave, outboxOnly: outboxOnly);
    }

    public async Task RefreshStuckStateAsync(
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken)
    {
        await ExecuteAsync(engine => engine.RefreshStuckStateAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
        await DagStore.RefreshStuckAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public Task<WorkflowOperatorStatistics> GetOperatorStatisticsAsync(CancellationToken cancellationToken) =>
        ReadDagAndWorkflowStatisticsAsync(null, cancellationToken);

    Task<WorkflowOperatorStatistics> IHostedOperatorStatistics.ObserveAsync(
        WorkflowOperatorStatisticsRequest request, CancellationToken cancellationToken) =>
        ReadDagAndWorkflowStatisticsAsync(request, cancellationToken);

    public Task<WorkflowProviderMaintenanceInspection> InspectForMaintenanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        ReadAsync(engine => engine.InspectForMaintenanceAsync(instanceId, cancellationToken), cancellationToken);

    public Task<WorkflowProviderMaintenanceResult> ArchiveForMaintenanceAsync(
        WorkflowProviderMaintenanceRequest request,
        CancellationToken cancellationToken) =>
        MaintainAsync(request, false, cancellationToken);

    public Task<WorkflowProviderMaintenanceResult> PurgeForMaintenanceAsync(
        WorkflowProviderMaintenanceRequest request,
        CancellationToken cancellationToken) =>
        MaintainAsync(request, true, cancellationToken);

    private Task<WorkflowProviderMaintenanceResult> MaintainAsync(WorkflowProviderMaintenanceRequest request,
        bool purge, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        InstanceAuthority? row = null;
        var allowed = false;
        return documents.ExecuteAsync(SqlServerStateDocumentStore.WorkflowStateKey, Restore,
            engine => !allowed
                ? Task.FromResult(new WorkflowProviderMaintenanceResult(WorkflowProviderMaintenanceDisposition.Rejected,
                    WorkflowProviderMaintenanceBlocker.ActiveInstance))
                : purge ? engine.PurgeForMaintenanceAsync(request, token) : engine.ArchiveForMaintenanceAsync(request, token),
            Capture, token, validate: async (connection, transaction) =>
            {
                var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
                allowed = row!.CanMaintain(now);
            }, beforeLock: async (connection, transaction) =>
            {
                (row, _) = await Authority.LockAsync(connection, transaction, request.InstanceId.Value, token)
                    .ConfigureAwait(false);
            }, beforeCommit: async (connection, transaction, result) =>
            {
                if (result.Disposition is not (WorkflowProviderMaintenanceDisposition.Archived or
                    WorkflowProviderMaintenanceDisposition.Purged)) return;
                if (result.Disposition == WorkflowProviderMaintenanceDisposition.Purged) row!.Retire();
                await Authority.SaveAsync(connection, transaction, row!, token).ConfigureAwait(false);
            });
    }

    private Task<TResult> ExecuteAsync<TResult>(
        Func<SqlServerWorkflowStateEngine, Task<TResult>> operation,
        CancellationToken cancellationToken) =>
        documents.ExecuteAsync(
            SqlServerStateDocumentStore.WorkflowStateKey,
            Restore,
            operation,
            Capture,
            cancellationToken);

    private Task<TResult> ReadAsync<TResult>(
        Func<SqlServerWorkflowStateEngine, Task<TResult>> operation,
        CancellationToken cancellationToken) =>
        documents.ReadAsync(
            SqlServerStateDocumentStore.WorkflowStateKey,
            Restore,
            operation,
            cancellationToken);

    private Task ExecuteAsync(
        Func<SqlServerWorkflowStateEngine, Task> operation,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            async engine =>
            {
                await operation(engine).ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    private SqlServerWorkflowStateEngine Restore(string? payload) =>
        payload is null
            ? new SqlServerWorkflowStateEngine(timeProvider)
            : new SqlServerWorkflowStateEngine(
                ReadSnapshot(payload),
                timeProvider);

    private SqlServerWorkflowStateEngine RestoreOutbox(string? payload) =>
        payload is null
            ? new SqlServerWorkflowStateEngine(timeProvider)
            : new SqlServerWorkflowStateEngine(ReadDocument<StoredOutboxRecord[]>(payload), timeProvider);

    internal static SqlServerWorkflowStateEngine.StateSnapshot ReadSnapshot(string payload) =>
        ReadDocument<SqlServerWorkflowStateEngine.StateSnapshot>(payload);

    private static string Capture(SqlServerWorkflowStateEngine engine) => WriteDocument(engine.Capture());

    private static string CaptureOutbox(SqlServerWorkflowStateEngine engine) => WriteDocument(engine.Capture().Outbox);

    private static T ReadDocument<T>(string payload) where T : class =>
        JsonSerializer.Deserialize<T>(payload, SqlServerStateDocumentStore.JsonOptions)
        ?? throw new InvalidOperationException("The SQL Server workflow state document was empty.");

    private static string WriteDocument<T>(T document) => JsonSerializer.Serialize(document, SqlServerStateDocumentStore.JsonOptions);
}
