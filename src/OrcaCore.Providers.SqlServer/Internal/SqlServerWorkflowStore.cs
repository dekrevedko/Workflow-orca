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
        ObserveAsync(engine => engine.LoadCheckpointAsync(instanceId, cancellationToken), cancellationToken, "checkpoint", instanceId.Value.ToString("D"));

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
        return TailAsync(streamId.InstanceId.Value, afterVersion.Value, cancellationToken);
    }

    public Task<InboxAcceptanceCommitResult> AcceptAsync(
        InboxAcceptance acceptance,
        CancellationToken cancellationToken) =>
        AdmitAsync(acceptance, null, engine => engine.AcceptAsync(acceptance, cancellationToken), cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptSubscriptionsAsync(
        InboxAcceptance acceptance, int maximumTargetCount, CancellationToken token) =>
        AdmitAsync(acceptance, null, engine => engine.AcceptSubscriptionsAsync(acceptance, maximumTargetCount, token), token);

    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(
        InboxDefinitionFanoutAcceptance acceptance,
        CancellationToken cancellationToken) =>
        AdmitAsync(acceptance.Acceptance, null,
            engine => engine.AcceptDefinitionFanoutAsync(acceptance, cancellationToken), cancellationToken);

    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(
        InboxStartOrDeliverAcceptance acceptance,
        CancellationToken cancellationToken) =>
        AdmitAsync(acceptance.Acceptance, acceptance.StartIdempotencyKey,
            engine => engine.AcceptStartOrDeliverAsync(acceptance, cancellationToken), cancellationToken);

    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        string startIdempotencyKey,
        CancellationToken cancellationToken) =>
        ObserveAsync(engine => engine.GetStartIntentAsync(startIdempotencyKey, cancellationToken), cancellationToken, "intent", startIdempotencyKey);

    public Task<Option<InboxRecord>> GetByEventIdAsync(
        EventId eventId,
        CancellationToken cancellationToken) =>
        ObserveAsync(engine => engine.GetByEventIdAsync(eventId, cancellationToken), cancellationToken, "inbox", eventId.Value);

    public Task<Option<InboxRecord>> GetAsync(
        InstanceId instanceId,
        EventId eventId,
        CancellationToken cancellationToken) =>
        ChangeAsync(engine => engine.GetAsync(instanceId, eventId, cancellationToken), cancellationToken,
            exclusive: false, shouldSave: _ => false, load: (records, ct) => records.KeysAsync([("inbox", eventId.Value), ("target", WorkflowRecord.Target(eventId.Value, instanceId.Value))], ct));

    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(
        EventId eventId,
        CancellationToken cancellationToken) =>
        ChangeAsync(engine => engine.ListDefinitionFanoutTargetsAsync(eventId, cancellationToken), cancellationToken,
            exclusive: false, shouldSave: _ => false, load: (records, ct) => records.LoadCopiesAsync(eventId, ct));

    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
        InboxMatchRequest request,
        CancellationToken cancellationToken) =>
        ChangeAsync(engine => engine.GetMatchSnapshotAsync(request, cancellationToken), cancellationToken,
            exclusive: false, shouldSave: _ => false, load: (records, ct) => records.LoadMatchAsync(request, ct));

    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
        long afterAcceptanceSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        ObserveAsync(
            engine => engine.ListReceivedAsync(afterAcceptanceSequence, maxCount, cancellationToken),
            cancellationToken, "family in ('inbox','target') and state=0");

    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
        DateTimeOffset eligibleAt,
        int maxCount,
        CancellationToken cancellationToken) =>
        ObserveAsync(engine => engine.ListHandoffRetriesAsync(eligibleAt, maxCount, cancellationToken),
            cancellationToken, "family in ('inbox','target') and state=0 and due_at is not null");

    public Task MarkPoisonedAsync(
        EventId eventId,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteInboxFailureAsync(new InboxRecordIdentity(eventId),
            engine => engine.MarkPoisonedAsync(eventId, expectedState, code, detail, cancellationToken),
            cancellationToken);

    public Task MarkPoisonedAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteInboxFailureAsync(recordIdentity,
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
        ExecuteInboxFailureAsync(new InboxRecordIdentity(eventId),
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
        ExecuteInboxFailureAsync(recordIdentity,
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
        ObserveAsync(engine => engine.GetStartedAsync(idempotencyKey, cancellationToken), cancellationToken, "start", idempotencyKey);

    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        int maxCount,
        CancellationToken cancellationToken) =>
        ClaimAsync(new OutboxClaimRequest(maxCount, default, OutboxClaimRequest.DirectLeaseDuration), cancellationToken);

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
        ObserveAsync(engine => engine.GetStateAsync(outboxRecordId, cancellationToken), cancellationToken, "outbox", outboxRecordId.Value.ToString("D"));

    public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken) =>
        ObserveAsync(engine => engine.GetDispatchSnapshotAsync(outboxRecordId, cancellationToken), cancellationToken, "outbox", outboxRecordId.Value.ToString("D"));

    public Task<bool> MarkAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        OutboxRecordState state,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.MarkAsync(outboxRecordId, dispatchAttempt, state, cancellationToken), cancellationToken, work: outboxRecordId.Value);

    public Task<bool> MarkPoisonedAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        string code,
        string? detail,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.MarkPoisonedAsync(outboxRecordId, dispatchAttempt, code, detail, cancellationToken), cancellationToken, work: outboxRecordId.Value);

    public Task<bool> ReleaseAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        CancellationToken cancellationToken) =>
        ExecuteClaimAsync(engine => engine.ReleaseAsync(outboxRecordId, dispatchAttempt, cancellationToken), cancellationToken, work: outboxRecordId.Value);

    public Task ApplyAsync(
        IReadOnlyList<ProjectionWrite> operations,
        CancellationToken cancellationToken)
    {
        var captured = WorkflowWriteSet.CaptureProjections(operations);
        return ChangeAsync(
            async engine =>
            {
                await engine.ApplyAsync(captured, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken, beforeLock: (connection, transaction) =>
                Authority.LockProjectionImportAsync(connection, transaction, captured, cancellationToken),
            load: (records, ct) => records.KeysAsync(captured.Select(p => ("summary", p.InstanceId.Value.ToString("D"))), ct));
    }

    public Task<Option<WorkflowProjectionSnapshot>> GetAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        ObserveAsync(engine => engine.GetAsync(instanceId, cancellationToken), cancellationToken, "summary", instanceId.Value.ToString("D"));

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        ObserveAsync(
            engine => engine.FindActiveWaitsAsync(definitionId, eventName, correlationId, cancellationToken),
            cancellationToken, "family='summary'");

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        EventContractVersion eventContractVersion,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        ObserveAsync(
            engine => engine.FindActiveWaitsAsync(
                definitionId,
                eventName,
                eventContractVersion,
                correlationId,
                cancellationToken),
            cancellationToken, "family='summary'");

    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(
        CancellationToken cancellationToken) =>
        ObserveAsync(engine => engine.ListLeaseRecoveryCandidatesAsync(cancellationToken), cancellationToken, "family='summary'");

    public InstanceAuthorityClock InstanceAuthorityClock { get; } = new();

    public Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(
        int maxCount, TimeSpan leaseDuration, CancellationToken token) =>
        ExecuteClaimAsync(engine => engine.ClaimTimersAsync(maxCount, leaseDuration, token), token, timerLimit: maxCount);

    public Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token) =>
        ExecuteClaimAsync(engine => engine.SettleTimerAsync(claim, complete, token), token, timer: claim.Command.TimerId.Value);

    // Sample provider time after the claim rows and exclusions have been acquired.
    private Task<TResult> ExecuteClaimAsync<TResult>(
        Func<SqlServerWorkflowStateEngine, Task<TResult>> operation, CancellationToken token,
        OutboxClaimRequest? request = null, Func<TResult, bool>? shouldSave = null, Guid? work = null, Guid? timer = null, int timerLimit = 0)
    {
        Func<Task<DateTimeOffset>> readClock = null!;
        Func<SqlServerWorkflowStateEngine, Task>? loadTargets = null;
        return ChangeAsync(
            async engine =>
            {
                if (loadTargets is not null) await loadTargets(engine).ConfigureAwait(false);
                engine.ClaimTime = InstanceAuthorityClock.TestUtcNow?.Invoke() ?? await readClock().ConfigureAwait(false);
                return await operation(engine).ConfigureAwait(false);
            }, token,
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
            }, shouldSave: shouldSave, exclusive: false, load: (records, ct) =>
                records.LoadWorkAsync(request, work, timer, timerLimit, InstanceAuthorityClock.TestUtcNow, ct));
    }

    public async Task RefreshStuckStateAsync(
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken)
    {
        await ChangeAsync(async engine =>
        {
            await engine.RefreshStuckStateAsync(request, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken, load: (records, ct) => records.LoadAsync("family='summary'", ct)).ConfigureAwait(false);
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
        ChangeAsync(engine => engine.InspectForMaintenanceAsync(instanceId, cancellationToken), cancellationToken,
            load: (records, ct) => records.LoadMaintenanceAsync(instanceId.Value, ct), shouldSave: _ => false);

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
        return ChangeAsync(
            engine => !allowed
                ? Task.FromResult(new WorkflowProviderMaintenanceResult(WorkflowProviderMaintenanceDisposition.Rejected,
                    WorkflowProviderMaintenanceBlocker.ActiveInstance))
                : purge ? engine.PurgeForMaintenanceAsync(request, token) : engine.ArchiveForMaintenanceAsync(request, token),
            token, load: (records, ct) => records.LoadMaintenanceAsync(request.InstanceId.Value, ct),
            validate: async (connection, transaction) =>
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

    internal static SqlServerWorkflowStateEngine.StateSnapshot ReadSnapshot(string payload) =>
        WorkflowRecord.Parse<SqlServerWorkflowStateEngine.StateSnapshot>(payload);
}
