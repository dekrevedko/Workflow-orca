using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Serialization;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed class DagTransactionClock
{
    internal Func<DateTimeOffset>? TestUtcNow { get; set; }
}

internal interface IDagRunWorkflowTransaction
{
    Task<bool> WorkflowExistsAsync(Guid id, CancellationToken cancellationToken);
    Task AddOutboxAsync(DagRunStoredState run, CancellationToken cancellationToken);
    Task<bool> PruneObserverAsync(DagRunObserverRow observer, DateTimeOffset now, CancellationToken cancellationToken);
}

internal sealed partial class DagRunSqlStore(
    Func<DbConnection> createConnection,
    bool sqlServer,
    string tablePrefix,
    DagTransactionClock clock,
    Func<DbException, bool> uniqueViolation,
    Func<CancellationToken, Task>? initialize = null,
    Func<DbConnection, DbTransaction, CancellationToken, Task<IDagRunWorkflowTransaction>>? workflowFactory = null)
{
    private readonly SemaphoreSlim observerPageGate = new(1);
    private Guid? lastObserverScanned;

    private string Table(string name) => tablePrefix + (sqlServer ? "[" + name + "]" : name);
    private string Limit(int count) => sqlServer ? "top (" + count.ToString(CultureInfo.InvariantCulture) + ") " : "";
    private string TailLimit(int count) => sqlServer ? "" : " limit " + count.ToString(CultureInfo.InvariantCulture);

    internal async Task<WorkflowOperationalPressure> ReadPressureAsync(DbConnection connection,
        DbTransaction transaction,
        WorkflowOperationalPressure workflow, CancellationToken cancellationToken,
        WorkflowOperatorStatisticsRequest? observation = null)
    {
        var now = clock.TestUtcNow?.Invoke() ??
                  await DatabaseTimeAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var stuck = observation is null ? $"is_stuck={(sqlServer ? "1" : "true")}" : InactivePredicate;
        await using var command = Command(connection, transaction,
            $"select (select count(*) from {Table("dag_runs")} where state in ('Running','CancellationRequested','IntegrityFault'))," +
            $"(select count(*) from {Table("dag_runs")} where {stuck})," +
            $"(select coalesce(sum(version),0) from {Table("dag_runs")})," +
            $"(select count(*) from {Table("dag_runs")})," +
            $"(select count(*) from {Table("dag_run_subscriptions")} where lease_expires_at>@expiresAt)," +
            $"(select count(*) from {Table("dag_run_subscriptions")} where lease_expires_at<=@expiresAt)",
            observation is null
                ? [("expiresAt", now)]
                : [("expiresAt", now), ("cutoff", observation.ObservedAt.Subtract(observation.StuckThreshold))]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Missing DAG pressure projection.");
        long Number(int index) => Convert.ToInt64(reader.GetValue(index), CultureInfo.InvariantCulture);
        var events = Number(2);
        var checkpoints = Number(3);
        var result = workflow with
        {
            ActiveDagRunCount = Number(0), StuckDagRunCount = Number(1), DagRunStreamEventCount = events,
            DagRunCheckpointCount = checkpoints, DagRunCheckpointLag = 0,
            ActiveDagObserverCount = Number(4), ExpiredDagObserverCount = Number(5),
            StreamEventCount = checked(workflow.StreamEventCount + events),
            CheckpointCount = checked(workflow.CheckpointCount + checkpoints)
        };
        await reader.DisposeAsync().ConfigureAwait(false);
        if (sqlServer) return result;
        var counts = new Dictionary<(bool Observer, string State), long>();
        await using var outbox = Command(connection, transaction,
            "select (kind='dag-run-ready-v1' and recipient_host_id is not null),state,count(*) from orcacore_outbox " +
            "where kind in ('dag-child-start-v1','dag-child-join-v1','dag-child-cancel-v1','dag-run-ready-v1') " +
            // Only these four states contribute to a gauge. Let PostgreSQL use
            // its state index instead of grouping all settled dispatch history.
            "and state in ('Pending','Retryable','Claimed','Poisoned') " +
            "group by (kind='dag-run-ready-v1' and recipient_host_id is not null),state");
        await using var rows = await outbox.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            counts[(rows.GetBoolean(0), rows.GetString(1))] = rows.GetInt64(2);
        long Count(bool observer, string state) => counts.GetValueOrDefault((observer, state));
        return result with
        {
            InternalDagPendingCount = Count(false, "Pending"), InternalDagRetryableCount = Count(false, "Retryable"),
            InternalDagClaimedCount = Count(false, "Claimed"), InternalDagPoisonedCount = Count(false, "Poisoned"),
            DagObserverPendingCount = Count(true, "Pending"), DagObserverRetryableCount = Count(true, "Retryable"),
            DagObserverClaimedCount = Count(true, "Claimed"), DagObserverPoisonedCount = Count(true, "Poisoned")
        };
    }

    private string InactivePredicate =>
        "state in ('Running','CancellationRequested','IntegrityFault') and last_progress_at<=@cutoff " +
        $"and exists (select 1 from {Table("dag_run_nodes")} n where n.run_id={Table("dag_runs")}.run_id and n.state='Ready')";

    internal async Task RefreshStuckAsync(WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        // A PostgreSQL UPDATE creates a new row version even when the value
        // stays the same. Compare in the statement so both setting and clearing
        // a flag remain atomic with the original eligibility check.
        var flag = $"case when {InactivePredicate} then {(sqlServer ? "1" : "true")} else {(sqlServer ? "0" : "false")} end";
        var filter = sqlServer ? "" : $" where is_stuck <> ({flag})";
        await ExecuteAsync(connection, transaction,
            $"update {Table("dag_runs")} set is_stuck={flag}{filter}",
            cancellationToken, ("cutoff", request.ObservedAt.Subtract(request.StuckThreshold))).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        try
        {
            DagRunStoreRules.ValidateBatch(batch);
        }
        catch (InvalidDataException exception)
        {
            return DagRunStoreRules.Failure("DAG_PROTOCOL_INVALID", exception.Message);
        }

        try
        {
            return await ChangeAsync(batch.StreamId.DagRunId!.Value, batch.DagRun!.Fence?.RequestId,
                batch.DagRun.OperationId,
                async (state, now, workflow) =>
                {
                    if (state is null && await workflow
                            .WorkflowExistsAsync(batch.StreamId.DagRunId.Value, cancellationToken)
                            .ConfigureAwait(false))
                        return (
                            DagRunStoreRules.Failure("DAG_INTEGRITY_CONFLICT", "workflow owns this aggregate identity"),
                            state);
                    var result = DagRunStoreRules.Append(state, batch, now, 0, out var updated);
                    return (result, result.IsSuccess ? updated : null);
                }, cancellationToken, includeObservers: true).ConfigureAwait(false);
        }
        catch (DbException exception) when (uniqueViolation(exception))
        {
            var creation = batch.DagRun!.Records[0].CreationSnapshot;
            if (creation is not null &&
                (await GetByStartKeyAsync(creation.StartKey, cancellationToken).ConfigureAwait(false)).HasValue)
                return DagRunStoreRules.Failure("DAG_START_KEY_CONFLICT", "caller key is already bound");
            return DagRunStoreRules.Failure("DAG_INTEGRITY_CONFLICT", "persistent record identity collision");
        }
        catch (InvalidDataException exception)
        {
            return DagRunStoreRules.Failure(
                exception.Message.StartsWith("DAG_INTEGRITY_CONFLICT:", StringComparison.Ordinal)
                    ? "DAG_INTEGRITY_CONFLICT"
                    : "DAG_PROTOCOL_INVALID", exception.Message);
        }
    }

    internal Task<DagRunLeaseResultV1> AcquireAsync(DagRunLeaseRequestV1 request, CancellationToken cancellationToken)
    {
        DagRunStoreRules.ValidateLeaseRequest(request);
        return ChangeAsync(request.RunId, request.RequestId, null, (state, now, _) =>
                Task.FromResult((DagRunStoreRules.Acquire(state, request, now, () => long.MaxValue), state)),
            cancellationToken);
    }

    internal Task<DagRunLeaseResultV1> RenewAsync(DagRunLeaseRequestV1 request, CancellationToken cancellationToken)
    {
        DagRunStoreRules.ValidateLeaseRequest(request);
        return ChangeAsync(request.RunId, request.RequestId, null, (state, now, _) =>
            Task.FromResult((DagRunStoreRules.Renew(state, request, now), state)), cancellationToken);
    }

    internal Task<DagRunLeaseResultV1> ReleaseAsync(DagRunFenceV1 fence, CancellationToken cancellationToken)
    {
        DagRunStoreRules.ValidateFence(fence);
        return ChangeAsync(fence.RunId, fence.RequestId, null, (state, now, _) =>
            Task.FromResult((DagRunStoreRules.Release(state, fence, now), state)), cancellationToken);
    }

    internal async Task CancelRequestAsync(Guid runId, Guid ownerId, Guid requestId,
        CancellationToken cancellationToken)
    {
        DagRunStoreRules.ValidateRequestCoordinates(runId, ownerId, requestId);
        await ChangeAsync(runId, requestId, null, (state, now, _) =>
        {
            DagRunStoreRules.CancelRequest(state, ownerId, requestId, now);
            return Task.FromResult((true, state));
        }, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<DagRunSubscribeResultV1> SubscribeAsync(DagRunSubscriptionV1 subscription,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        // Validate even when the run is absent, before any connection is opened.
        _ = DagRunStoreRules.Subscribe(null, subscription, default);
        try
        {
            return await ChangeAsync(subscription.RunId, null, null, (state, now, _) =>
                Task.FromResult((DagRunStoreRules.Subscribe(state, subscription, now), state)),
                cancellationToken, includeObservers: true, registration: subscription).ConfigureAwait(false);
        }
        catch (DbException exception) when (uniqueViolation(exception))
        {
            throw new InvalidDataException("DAG_INTEGRITY_CONFLICT: subscription identity changed.", exception);
        }
    }

    internal async Task<Option<DagRunCheckpointV1>> LoadCheckpointAsync(WorkflowStreamId streamId,
        CancellationToken cancellationToken)
    {
        var id = DagRunStoreRules.RequireDagStream(streamId);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null,
            $"select version, checkpoint_payload, checkpoint_sha256 from {Table("dag_runs")} where run_id=@runId",
            ("runId", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return Option<DagRunCheckpointV1>.None;
        var checkpoint = new DagRunCheckpointV1(1, id, new StreamVersion(reader.GetInt64(0)),
            DagRunStoreRules.CheckpointContentType, reader.GetFieldValue<byte[]>(1), reader.GetString(2));
        _ = DagRunStoreRules.ReadCheckpoint(checkpoint);
        return Option<DagRunCheckpointV1>.Some(checkpoint);
    }

    internal async Task<Option<DagRunDiscoveryV1>> GetByStartKeyAsync(DagRunStartKeyV1 key,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        _ = new DagRunStartKeyV1(key.Value);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null,
            $"select creation_sequence,run_id,version,definition_id,definition_version,definition_fingerprint,state,start_key_text " +
            $"from {Table("dag_runs")} where start_key_digest=@keyDigest",
            ("keyDigest", DagRunStoreRules.Hash(Encoding.UTF8.GetBytes(key.Value))));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return Option<DagRunDiscoveryV1>.None;
        if (!string.Equals(reader.GetString(7), key.Value, StringComparison.Ordinal))
            throw new InvalidDataException("DAG_INTEGRITY_CONFLICT: start-key digest collision.");
        return Option<DagRunDiscoveryV1>.Some(Discovery(reader));
    }

    internal async Task<IReadOnlyList<DagRunDiscoveryV1>> DiscoverAsync(DagRunDiscoveryRequestV1 request,
        CancellationToken cancellationToken)
    {
        DagRunStoreRules.ValidateDiscovery(request);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null,
            $"select {Limit(request.MaxCount)}creation_sequence,run_id,version,definition_id,definition_version,definition_fingerprint,state " +
            $"from {Table("dag_runs")} where creation_sequence>@afterSequence and state in ('Running','CancellationRequested','IntegrityFault') " +
            $"order by creation_sequence{TailLimit(request.MaxCount)}",
            ("afterSequence", request.AfterCreationSequence));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<DagRunDiscoveryV1>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(Discovery(reader));
        return result;
    }

    internal async Task<IReadOnlyList<DagRunRecordV1>> LoadTailAsync(WorkflowStreamId streamId,
        StreamVersion afterVersion, CancellationToken cancellationToken)
    {
        var id = DagRunStoreRules.RequireDagStream(streamId);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null,
            $"select stream_version,operation_id,payload,checksum from {Table("dag_run_events")} " +
            "where run_id=@runId and stream_version>@afterVersion order by stream_version",
            ("runId", id), ("afterVersion", afterVersion.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<DagRunRecordV1>();
        var version = afterVersion.Value;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var bytes = reader.GetFieldValue<byte[]>(2);
            if (DagRunStoreRules.Hash(bytes) != reader.GetString(3))
                throw new InvalidDataException("DAG_PROTOCOL_INVALID: event checksum.");
            var record = DagRunRecordCodecV1.Deserialize(bytes);
            if (record.RunId != id || record.OperationId != reader.GetGuid(1) ||
                record.StreamVersion.Value != reader.GetInt64(0) ||
                record.StreamVersion.Value != ++version)
                throw new InvalidDataException("DAG_PROTOCOL_INVALID: tail coordinates/gap.");
            result.Add(record);
        }

        return result;
    }

    private async Task<T> ChangeAsync<T>(Guid runId, Guid? requestId, Guid? operationId,
        Func<DagRunStoredState?, DateTimeOffset, IDagRunWorkflowTransaction, Task<(T Result, DagRunStoredState? State)>>
            operation,
        CancellationToken cancellationToken, bool includeObservers = false, DagRunSubscriptionV1? registration = null)
    {
        if (runId == Guid.Empty) throw new ArgumentException("DAG run identity is empty.", nameof(runId));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
                sqlServer ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var workflow = await OpenWorkflowTransactionAsync(connection, transaction, runId, cancellationToken)
            .ConfigureAwait(false);

        var state = await ReadStateAsync(connection, transaction, runId, requestId, operationId, cancellationToken)
            .ConfigureAwait(false);
        // Read the transaction clock only AFTER ownership locks, including the absent-run advisory lock.
        var now = clock.TestUtcNow?.Invoke() ??
                  await DatabaseTimeAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var beforeOperationalAt = state?.LastOperationalAt;
        if (includeObservers && state is not null)
            await ReadObserversAsync(connection, transaction, state, EffectiveNow(now, state.LastOperationalAt),
                registration?.SubscriptionId, cancellationToken).ConfigureAwait(false);
        var beforeVersion = state?.Snapshot.StreamVersion.Value;
        var knownRequests = state?.Requests.ToDictionary(p => p.Key, p => p.Value) ?? [];
        var knownOperations = state?.Operations.Keys.ToHashSet() ?? [];
#if ORCACORE_POSTGRESQL_DAG_STORE
        // A command can replace rows in the loaded dictionary before returning the same state.
        var persistedObservers = state?.Observers.Count > 0
            ? new Dictionary<Guid, DagRunObserverRow>(state.Observers)
            : null;
#endif
        var (result, updated) = await operation(state, now, workflow).ConfigureAwait(false);
        if (registration is not null && result is DagRunSubscribeResultV1 { Outcome: not DagRunSubscribeOutcomeV1.Subscribed })
        {
            // Accepted registrations are checked by the global primary key during the write.
            // Rejected registrations may return without writing and still must verify their identity.
            if (state?.Observers.ContainsKey(registration.SubscriptionId) != true)
            {
                await using var owner = Command(connection, transaction,
                    $"select 1 from {Table("dag_run_subscriptions")} where subscription_id=@subscriptionId and run_id<>@runId",
                    ("subscriptionId", registration.SubscriptionId), ("runId", runId));
                if (await owner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                    throw new InvalidDataException("DAG_INTEGRITY_CONFLICT: subscription identity changed.");
            }
            if (updated is not null && updated.LastOperationalAt > beforeOperationalAt)
                await SaveOperationalAtAsync(connection, transaction, runId, updated.LastOperationalAt, cancellationToken)
                    .ConfigureAwait(false);
        }
        else if (updated is not null)
        {
            await SaveStateAsync(connection, transaction, updated, beforeVersion, knownRequests, knownOperations,
#if ORCACORE_POSTGRESQL_DAG_STORE
                persistedObservers,
#endif
                cancellationToken).ConfigureAwait(false);
            if (updated.NewOutbox.Count != 0)
                await workflow.AddOutboxAsync(updated, cancellationToken).ConfigureAwait(false);
            if (result is DagRunLeaseResultV1 { QueueSequence: long.MaxValue } lease)
                result = (T)(object)(lease with { QueueSequence = updated.Requests[requestId!.Value].QueueSequence });
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<IDagRunWorkflowTransaction> OpenWorkflowTransactionAsync(DbConnection connection,
        DbTransaction transaction, Guid runId, CancellationToken cancellationToken)
    {
        if (workflowFactory is not null)
            return await workflowFactory(connection, transaction, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "select pg_advisory_xact_lock(hashtextextended(@lockKey,0))",
            cancellationToken, ("lockKey", "orcacore:aggregate:" + runId.ToString("D"))).ConfigureAwait(false);
        return new PostgreSqlOutboxTransaction(connection, transaction);
    }

    private static DateTimeOffset EffectiveNow(DateTimeOffset now, DateTimeOffset lastOperationalAt) =>
        now > lastOperationalAt ? now : lastOperationalAt;

    private Task<int> SaveOperationalAtAsync(DbConnection connection, DbTransaction transaction,
        Guid runId, DateTimeOffset now, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction,
            $"update {Table("dag_runs")} set last_operational_at=@operationalAt where run_id=@runId",
            cancellationToken, ("operationalAt", now), ("runId", runId));

    private async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (initialize is not null) await initialize(cancellationToken).ConfigureAwait(false);
        var connection = createConnection();
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<DateTimeOffset> DatabaseTimeAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            sqlServer ? "select SYSUTCDATETIME()" : "select clock_timestamp()");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value switch
        {
            DateTimeOffset timestamp => timestamp.ToUniversalTime(),
            DateTime timestamp => new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)),
            _ => throw new InvalidDataException("Provider returned no transaction clock.")
        };
    }

    private async Task<DagRunStoredState?> ReadStateAsync(DbConnection connection, DbTransaction transaction,
        Guid runId,
        Guid? requestId, Guid? operationId, CancellationToken cancellationToken)
    {
        DagRunStoredState state;
        await using (var command = Command(connection, transaction,
                         $"select creation_sequence,version,owner_fence,lease_request_id,last_operational_at,is_stuck,checkpoint_payload,checkpoint_sha256 " +
                         $"from {Table("dag_runs")}{(sqlServer ? " with (updlock,holdlock)" : "")} where run_id=@runId{(sqlServer ? "" : " for update")}",
                         ("runId", runId)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            var checkpoint = new DagRunCheckpointV1(1, runId, new StreamVersion(reader.GetInt64(1)),
                DagRunStoreRules.CheckpointContentType, reader.GetFieldValue<byte[]>(6), reader.GetString(7));
            state = new DagRunStoredState
            {
                Snapshot = DagRunStoreRules.ReadCheckpoint(checkpoint), Checkpoint = checkpoint,
                CreationSequence = reader.GetInt64(0), Fence = reader.GetInt64(2),
                ActiveRequest = reader.IsDBNull(3) ? null : reader.GetGuid(3),
                LastOperationalAt = Timestamp(reader, 4), IsStuck = reader.GetBoolean(5)
            };
        }

        await using (var command = Command(connection, transaction,
                         $"select request_id,owner_id,purpose,queue_sequence,state,wait_expires_at,granted_at,lease_expires_at,hard_deadline,granted_token,append_committed " +
                         $"from {Table("dag_run_lease_requests")} where run_id=@runId and (state in ('Waiting','Granted')" +
                         (requestId is null ? ")" : " or request_id=@requestId)"),
                         requestId is null ? [("runId", runId)] : [("runId", runId), ("requestId", requestId.Value)]))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new DagRunLeaseRow(reader.GetGuid(0), reader.GetGuid(1),
                    Enum.Parse<DagRunLeasePurposeV1>(reader.GetString(2)), reader.GetInt64(3), reader.GetString(4),
                    Timestamp(reader, 5),
                    NullableTimestamp(reader, 6), NullableTimestamp(reader, 7), NullableTimestamp(reader, 8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.GetBoolean(10));
                state.Requests.Add(row.RequestId, row);
            }

        if (operationId is not null)
        {
            await using var command = Command(connection, transaction,
                $"select operation_fingerprint,result_version,receipt_payload from {Table("dag_run_operations")} where run_id=@runId and operation_id=@operationId",
                ("runId", runId), ("operationId", operationId.Value));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var bytes = reader.GetFieldValue<byte[]>(2);
                var receipt = JsonSerializer.Deserialize(bytes, DagRunStoreJsonContext.Default.DagRunOperationReceipt)
                              ?? throw new InvalidDataException("DAG_PROTOCOL_INVALID: operation receipt.");
                if (receipt.OperationId != operationId.Value || receipt.OperationFingerprint != reader.GetString(0) ||
                    receipt.ResultVersion != reader.GetInt64(1) || receipt.ResultVersion < 1 || receipt.ResultVersion > state.Snapshot.StreamVersion.Value ||
                    receipt.Outcome != "Committed" || !JsonSerializer.SerializeToUtf8Bytes(receipt,DagRunStoreJsonContext.Default.DagRunOperationReceipt).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("DAG_PROTOCOL_INVALID: operation receipt coordinates/framing.");
                if (receipt.Ordinal is { } ordinal)
                {
                    if (ordinal < 0 || ordinal >= state.Snapshot.Nodes.Count || receipt.ChildInstanceId != state.Snapshot.Nodes[ordinal].ChildInstanceId?.Value ||
                        receipt.MappedInputFingerprint != state.Snapshot.Nodes[ordinal].Input?.Fingerprint)
                        throw new InvalidDataException("DAG_PROTOCOL_INVALID: operation receipt admitted value.");
                }
                else if (receipt.ChildInstanceId is not null || receipt.MappedInputFingerprint is not null)
                    throw new InvalidDataException("DAG_PROTOCOL_INVALID: operation receipt absent admission.");
                state.Operations.Add(receipt.OperationId, receipt);
            }
        }

        return state;
    }

    private async Task ReadObserversAsync(DbConnection connection, DbTransaction transaction, DagRunStoredState state,
        DateTimeOffset now, Guid? subscriptionId, CancellationToken cancellationToken)
    {
        var runId = state.Snapshot.RunId;
        await using (var command = Command(connection, transaction,
                         $"select subscription_id,recipient_host_id,after_version,lease_expires_at from {Table("dag_run_subscriptions")} " +
                         "where run_id=@runId and (lease_expires_at>@expiresAt" +
                         (subscriptionId is null ? ")" : " or subscription_id=@subscriptionId)"),
                         subscriptionId is null ? [("runId", runId), ("expiresAt", now)] :
                             [("runId", runId), ("expiresAt", now), ("subscriptionId", subscriptionId.Value)]))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var subscription = new DagRunSubscriptionV1(reader.GetGuid(0), reader.GetGuid(1), runId,
                    new StreamVersion(reader.GetInt64(2)), TimeSpan.FromSeconds(30));
                state.Observers.Add(subscription.SubscriptionId, new(subscription, Timestamp(reader, 3)));
            }

    }

    private static DagRunDiscoveryV1 Discovery(DbDataReader reader) => new(reader.GetInt64(0), reader.GetGuid(1),
        new StreamVersion(reader.GetInt64(2)), new DagRunBindingV1(DefinitionId.Parse(reader.GetString(3)),
            new DefinitionVersion(checked((int)reader.GetInt64(4))), reader.GetString(5)),
        Enum.Parse<DagRunStateV1>(reader.GetString(6)));

    private static DateTimeOffset Timestamp(DbDataReader reader, int ordinal) => reader.GetValue(ordinal) switch
    {
        DateTimeOffset value => value.ToUniversalTime(),
        DateTime value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)),
        _ => throw new InvalidDataException("DAG_PROTOCOL_INVALID: stored UTC time.")
    };

    private static DateTimeOffset? NullableTimestamp(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Timestamp(reader, ordinal);

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string text,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@" + name;
            if (value is null)
                parameter.DbType = name is "ownerId" or "requestId" or "childId" or "recipientId" or "subscriptionId"
                    ? DbType.Guid
                    : name is "grantedAt" or "expiresAt" or "hardDeadline" or "completedAt" or "readyAt" or "startedAt"
                        ? DbType.DateTimeOffset
                        : name is "grantedToken" or "observerVersion"
                            ? DbType.Int64
                            : name.EndsWith("Bytes", StringComparison.Ordinal)
                                ? DbType.Binary
                                : DbType.String;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private static async Task<int> ExecuteAsync(DbConnection connection, DbTransaction transaction, string text,
        CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, text, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static byte[] GraphPayload(DagRunSnapshotV1 snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(snapshot.Graph, DagRunStoreJsonContext.Default.DagRunGraphV1);

    private static byte[] RunInputPayload(DagRunSnapshotV1 snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(snapshot.RunInput, DagRunStoreJsonContext.Default.DagRunValueV1);

    private async Task SaveStateAsync(DbConnection connection, DbTransaction transaction, DagRunStoredState state,
        long? beforeVersion, IReadOnlyDictionary<Guid, DagRunLeaseRow> knownRequests,
        IReadOnlySet<Guid> knownOperations,
#if ORCACORE_POSTGRESQL_DAG_STORE
        IReadOnlyDictionary<Guid, DagRunObserverRow>? persistedObservers,
#endif
        CancellationToken cancellationToken)
    {
        var snapshot = state.Snapshot;
        var active = state.ActiveRequest is { } id ? state.Requests.GetValueOrDefault(id) : null;
        var parameters = new (string, object?)[]
        {
            ("runId", snapshot.RunId), ("version", snapshot.StreamVersion.Value), ("fence", state.Fence),
            ("ownerId", active?.OwnerId), ("requestId", active?.RequestId), ("grantedAt", active?.GrantedAt),
            ("expiresAt", active?.ExpiresAt), ("hardDeadline", active?.HardDeadline),
            ("operationalAt", state.LastOperationalAt), ("isStuck", state.IsStuck),
            ("state", snapshot.State.ToString()), ("updatedAt", snapshot.UpdatedAt),
            ("completedAt", snapshot.CompletedAt),
            ("checkpointBytes", state.Checkpoint.Payload), ("checkpointHash", state.Checkpoint.Sha256),
            ("definitionId", snapshot.Graph.Definition.DefinitionId.ToString()),
            ("definitionVersion", (long)snapshot.Graph.Definition.DefinitionVersion.Value),
            ("definitionFingerprint", snapshot.Graph.Definition.Fingerprint),
            ("startKey", snapshot.StartKey.Value),
            ("keyDigest", DagRunStoreRules.Hash(Encoding.UTF8.GetBytes(snapshot.StartKey.Value))),
            ("graphBytes", GraphPayload(snapshot)), ("inputBytes", RunInputPayload(snapshot)),
            ("createdAt", snapshot.CreatedAt)
        };
        if (beforeVersion is null)
        {
            var output = sqlServer ? " output inserted.creation_sequence" : "";
            var returning = sqlServer ? "" : " returning creation_sequence";
            await using var command = Command(connection, transaction,
                $"insert into {Table("dag_runs")} (run_id,start_key_digest,start_key_text,version,definition_id,definition_version," +
                "definition_fingerprint,state,last_operational_at,is_stuck,last_progress_at,graph_payload,input_payload,checkpoint_payload," +
                "checkpoint_sha256,created_at,updated_at,completed_at,owner_id,owner_fence,lease_request_id,lease_granted_at,lease_expires_at,lease_hard_deadline)" +
                output +
                " values (@runId,@keyDigest,@startKey,@version,@definitionId,@definitionVersion,@definitionFingerprint,@state," +
                "@operationalAt,@isStuck,@updatedAt,@graphBytes,@inputBytes,@checkpointBytes,@checkpointHash,@createdAt,@updatedAt,@completedAt," +
                "@ownerId,@fence,@requestId,@grantedAt,@expiresAt,@hardDeadline)" + returning, parameters);
            state.CreationSequence =
                Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
        }
        else
        {
            var business = beforeVersion.Value != snapshot.StreamVersion.Value
                ? ",version=@version,state=@state,last_progress_at=@updatedAt,updated_at=@updatedAt,completed_at=@completedAt," +
                  "checkpoint_payload=@checkpointBytes,checkpoint_sha256=@checkpointHash"
                : "";
            await ExecuteAsync(connection, transaction,
                $"update {Table("dag_runs")} set owner_id=@ownerId,owner_fence=@fence,lease_request_id=@requestId," +
                "lease_granted_at=@grantedAt,lease_expires_at=@expiresAt,lease_hard_deadline=@hardDeadline," +
                "last_operational_at=@operationalAt,is_stuck=@isStuck" + business + " where run_id=@runId",
                cancellationToken, parameters).ConfigureAwait(false);
        }

        foreach (var record in state.NewRecords)
        {
            var bytes = DagRunRecordCodecV1.Serialize(record);
            using var document = JsonDocument.Parse(bytes);
            await ExecuteAsync(connection, transaction,
                $"insert into {Table("dag_run_events")} (run_id,stream_version,operation_id,record_kind,record_version,payload,checksum,created_at) " +
                "values (@runId,@version,@operationId,@kind,1,@recordBytes,@checksum,@createdAt)", cancellationToken,
                ("runId", snapshot.RunId), ("version", record.StreamVersion.Value), ("operationId", record.OperationId),
                ("kind", document.RootElement.GetProperty("kind").GetString()), ("recordBytes", bytes),
                ("checksum", DagRunStoreRules.Hash(bytes)), ("createdAt", record.UpdatedAt)).ConfigureAwait(false);
        }

        foreach (var operation in state.Operations.Values.Where(o => !knownOperations.Contains(o.OperationId)))
            await ExecuteAsync(connection, transaction,
                $"insert into {Table("dag_run_operations")} (run_id,operation_id,operation_fingerprint,result_version,receipt_payload) " +
                "values (@runId,@operationId,@fingerprint,@version,@receiptBytes)", cancellationToken,
                ("runId", snapshot.RunId), ("operationId", operation.OperationId),
                ("fingerprint", operation.OperationFingerprint),
                ("version", operation.ResultVersion),
                ("receiptBytes",
                    JsonSerializer.SerializeToUtf8Bytes(operation,
                        DagRunStoreJsonContext.Default.DagRunOperationReceipt))).ConfigureAwait(false);
        var ordinals = beforeVersion is null
            ? snapshot.Nodes.Select(n => n.Ordinal)
            : state.NewRecords.SelectMany(r => r.ChangedNodes.Select(n => n.Ordinal)).Distinct();
#if !ORCACORE_POSTGRESQL_DAG_STORE
        // An admitted root may wake thousands of dependants. SQL Server serializes
        // both this transaction and its turn renewal on the workflow lock. Avoid
        // one round trip per pending-to-ready transition under that lock.
        if (beforeVersion.HasValue && state.NewRecords is [{ Kind: DagRunRecordKindV1.ChildJoined } join])
        {
            var ready = join.ChangedNodes
                .Select(change => snapshot.Nodes[change.Ordinal])
                .Where(node => node.State == DagNodeStateV1.Ready && node.ReadyAt == join.UpdatedAt &&
                    node.FailureCode is null)
                .Select(node => node.Ordinal).ToArray();
            if (ready.Length > 1)
            {
                foreach (var chunk in ready.Chunk(512))
                {
                    var keys = Enumerable.Range(0, chunk.Length).Select(i => "n" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
                    var count = await ExecuteAsync(connection, transaction,
                        $"update {Table("dag_run_nodes")} set state='Ready', ready_at=@readyAt, failure_code=NULL " +
                        $"where run_id=@runId and state='Pending' and ordinal in (@{string.Join(",@", keys)})",
                        cancellationToken, [("runId", snapshot.RunId), ("readyAt", join.UpdatedAt),
                            .. keys.Select((name, index) => (name, (object?)chunk[index]))]).ConfigureAwait(false);
                    if (count == chunk.Length) continue;
                    // Preserve the normal full upsert if an index row is missing.
                    foreach (var ordinal in chunk)
                        await SaveNodeAsync(connection, transaction, state.Snapshot, ordinal, cancellationToken).ConfigureAwait(false);
                }
                ordinals = ordinals.Except(ready);
            }
        }
#endif
        foreach (var ordinal in ordinals)
            await SaveNodeAsync(connection, transaction, state.Snapshot, ordinal, cancellationToken).ConfigureAwait(false);
        foreach (var row in state.Requests.Values.ToArray())
        {
            if (knownRequests.TryGetValue(row.RequestId, out var original) && original == row) continue;
            var args = new (string, object?)[]
            {
                ("runId", snapshot.RunId), ("requestId", row.RequestId), ("ownerId", row.OwnerId),
                ("purpose", row.Purpose.ToString()), ("state", row.State), ("waitExpiresAt", row.WaitExpiresAt),
                ("grantedAt", row.GrantedAt), ("expiresAt", row.ExpiresAt), ("hardDeadline", row.HardDeadline),
                ("grantedToken", row.GrantedToken), ("appendCommitted", row.AppendCommitted)
            };
            if (!knownRequests.ContainsKey(row.RequestId))
            {
                var output = sqlServer ? " output inserted.queue_sequence" : "";
                var returning = sqlServer ? "" : " returning queue_sequence";
                await using var command = Command(connection, transaction,
                    $"insert into {Table("dag_run_lease_requests")} (run_id,request_id,owner_id,purpose,state,wait_expires_at,granted_at," +
                    "lease_expires_at,hard_deadline,granted_token,append_committed)" + output +
                    " values (@runId,@requestId,@ownerId,@purpose,@state,@waitExpiresAt,@grantedAt,@expiresAt,@hardDeadline,@grantedToken,@appendCommitted)" +
                    returning, args);
                var sequence =
                    Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                state.Requests[row.RequestId] = row with { QueueSequence = sequence };
            }
            else
                await ExecuteAsync(connection, transaction,
                    $"update {Table("dag_run_lease_requests")} set state=@state,wait_expires_at=@waitExpiresAt,granted_at=@grantedAt," +
                    "lease_expires_at=@expiresAt,hard_deadline=@hardDeadline,granted_token=@grantedToken,append_committed=@appendCommitted " +
                    "where run_id=@runId and request_id=@requestId", cancellationToken, args).ConfigureAwait(false);
        }

        foreach (var observer in state.Observers.Values)
        {
            var sub = observer.Subscription;
#if ORCACORE_POSTGRESQL_DAG_STORE
            if (persistedObservers is not null && persistedObservers.TryGetValue(sub.SubscriptionId, out var stored) &&
                stored.Subscription.RunId == sub.RunId && stored.Subscription.RecipientHostId == sub.RecipientHostId &&
                stored.Subscription.AfterVersion == sub.AfterVersion && stored.ExpiresAt == observer.ExpiresAt)
                continue;
#endif
            var args = new (string, object?)[]
            {
                ("runId", snapshot.RunId), ("subscriptionId", sub.SubscriptionId),
                ("recipientId", sub.RecipientHostId), ("afterVersion", sub.AfterVersion.Value),
                ("expiresAt", observer.ExpiresAt)
            };
            var count = await ExecuteAsync(connection, transaction,
                $"update {Table("dag_run_subscriptions")} set after_version=@afterVersion,lease_expires_at=@expiresAt " +
                "where subscription_id=@subscriptionId and run_id=@runId and recipient_host_id=@recipientId",
                cancellationToken, args).ConfigureAwait(false);
            if (count == 0)
                await ExecuteAsync(connection, transaction,
                        $"insert into {Table("dag_run_subscriptions")} (subscription_id,recipient_host_id,run_id,after_version,lease_expires_at) " +
                        "values (@subscriptionId,@recipientId,@runId,@afterVersion,@expiresAt)", cancellationToken,
                        args)
                    .ConfigureAwait(false);
        }
    }

    private const string NodeColumns =
        "node_id,binding_payload,dependencies_payload,state,child_id,input_present,input_bytes,input_contract,input_codec,input_fingerprint," +
        "output_present,output_bytes,output_contract,output_codec,output_fingerprint,failure_code,ready_at,started_at,completed_at";

    private static (string Name, object? Value)[] NodeParameters(DagRunSnapshotV1 snapshot, int ordinal)
    {
        var node = snapshot.Nodes[ordinal];
        var definition = snapshot.Graph.Nodes[ordinal];
        return new (string, object?)[]
        {
            ("runId", snapshot.RunId), ("ordinal", ordinal), ("nodeId", definition.NodeId),
            ("bindingBytes",
                JsonSerializer.SerializeToUtf8Bytes(definition.Workflow,
                    DagRunStoreJsonContext.Default.DagRunBindingV1)),
            ("dependenciesBytes",
                JsonSerializer.SerializeToUtf8Bytes(definition.DirectDependencies.ToArray(),
                    DagRunStoreJsonContext.Default.Int32Array)),
            ("state", node.State.ToString()), ("childId", node.ChildInstanceId?.Value),
            ("inputPresent", node.Input is not null), ("inputBytes", node.Input?.Bytes),
            ("inputContract", node.Input?.ContractKey),
            ("inputCodec", node.Input?.CodecFormat), ("inputFingerprint", node.Input?.Fingerprint),
            ("outputPresent", node.Output is not null), ("outputBytes", node.Output?.Bytes),
            ("outputContract", node.Output?.ContractKey),
            ("outputCodec", node.Output?.CodecFormat), ("outputFingerprint", node.Output?.Fingerprint),
            ("failureCode", node.FailureCode), ("readyAt", node.ReadyAt), ("startedAt", node.StartedAt),
            ("completedAt", node.CompletedAt)
        };
    }

    private async Task SaveNodeAsync(DbConnection connection, DbTransaction transaction, DagRunSnapshotV1 snapshot,
        int ordinal,
        CancellationToken cancellationToken)
    {
        var args = NodeParameters(snapshot, ordinal);
        const string columns = NodeColumns;
        var values =
            "@nodeId,@bindingBytes,@dependenciesBytes,@state,@childId,@inputPresent,@inputBytes,@inputContract,@inputCodec,@inputFingerprint," +
            "@outputPresent,@outputBytes,@outputContract,@outputCodec,@outputFingerprint,@failureCode,@readyAt,@startedAt,@completedAt";
        var assignments = string.Join(",",
            columns.Split(',').Zip(values.Split(','), (column, value) => column + "=" + value));
        var count = await ExecuteAsync(connection, transaction,
            $"update {Table("dag_run_nodes")} set {assignments} where run_id=@runId and ordinal=@ordinal",
            cancellationToken, args).ConfigureAwait(false);
        if (count == 0)
            await ExecuteAsync(connection, transaction,
                $"insert into {Table("dag_run_nodes")} (run_id,ordinal,{columns}) values (@runId,@ordinal,{values})",
                cancellationToken, args).ConfigureAwait(false);
    }

    internal async Task UnsubscribeAsync(Guid subscriptionId, Guid recipientHostId, CancellationToken cancellationToken)
    {
        Guid? runId;
        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = Command(connection, null,
                         $"select run_id from {Table("dag_run_subscriptions")} where subscription_id=@subscriptionId and recipient_host_id=@recipientId",
                         ("subscriptionId", subscriptionId), ("recipientId", recipientHostId)))
        {
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            runId = value is Guid foundRunId ? foundRunId : null;
        }

        if (runId is { } id)
            await PruneRunAsync(id, [new(id, subscriptionId, recipientHostId)], expire: true, cancellationToken)
                .ConfigureAwait(false);
    }

    internal async Task<int> PruneObserversAsync(int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        if (maxCount > 1000) throw new ArgumentOutOfRangeException(nameof(maxCount));
        var observers = await ReadExpiredObserverPageAsync(maxCount, cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var run in observers.GroupBy(observer => observer.RunId))
            removed += await PruneRunAsync(run.Key, run, expire: false, cancellationToken).ConfigureAwait(false);

        return removed;
    }

    private async Task<List<ObserverIdentity>> ReadExpiredObserverPageAsync(int maxCount, CancellationToken cancellationToken)
    {
        await observerPageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var now = clock.TestUtcNow?.Invoke();
            var sqlNow = now is not null ? "@expiresAt" : sqlServer ? "SYSUTCDATETIME()" : "clock_timestamp()";
            var parameters = new List<(string, object?)>();
            if (now is { } sample) parameters.Add(("expiresAt", sample));
            var after = "";
            if (lastObserverScanned is { } cursor)
            {
                parameters.Add(("cursor", cursor));
                after = " and s.subscription_id>@cursor";
            }
            var rows = new List<ObserverIdentity>(maxCount);
            await using var command = Command(connection, null,
                $"select {Limit(maxCount)}s.run_id,s.subscription_id,s.recipient_host_id " +
                $"from {Table("dag_run_subscriptions")} s join {Table("dag_runs")} r on r.run_id=s.run_id " +
                $"where (s.lease_expires_at<={sqlNow} or s.lease_expires_at<=r.last_operational_at){after} " +
                $"order by s.subscription_id{TailLimit(maxCount)}", parameters.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
            // Advance even when every row is protected by a live claim or poison evidence.
            lastObserverScanned = rows.Count == maxCount ? rows[^1].SubscriptionId : null;
            return rows;
        }
        finally { observerPageGate.Release(); }
    }

    private async Task<int> PruneRunAsync(Guid runId, IEnumerable<ObserverIdentity> observers, bool expire,
        CancellationToken cancellationToken)
    {
        // Cleanup needs the same ownership lock, clock sample and shared outbox transaction.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
                sqlServer ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var workflow = await OpenWorkflowTransactionAsync(connection, transaction, runId, cancellationToken)
            .ConfigureAwait(false);
        await using var head = Command(connection, transaction,
            $"select last_operational_at from {Table("dag_runs")}{(sqlServer ? " with (updlock,holdlock)" : "")} " +
            $"where run_id=@runId{(sqlServer ? "" : " for update")}", ("runId", runId));
        DateTimeOffset last;
        await using (var reader = await head.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
            last = Timestamp(reader, 0);
        }
        var now = EffectiveNow(clock.TestUtcNow?.Invoke() ??
            await DatabaseTimeAsync(connection, transaction, cancellationToken).ConfigureAwait(false), last);
        var count = 0;
        foreach (var identity in observers)
        {
            const string coordinates = "run_id=@runId and subscription_id=@subscriptionId and recipient_host_id=@recipientId";
            var args = new (string, object?)[] { ("runId", runId), ("subscriptionId", identity.SubscriptionId),
                ("recipientId", identity.RecipientHostId), ("expiresAt", now) };
            if (expire)
                await ExecuteAsync(connection, transaction,
                    $"update {Table("dag_run_subscriptions")} set lease_expires_at=@expiresAt where {coordinates} and lease_expires_at>@expiresAt",
                    cancellationToken, args).ConfigureAwait(false);
            var observer = await ReadExpiredObserverAsync(connection, transaction, identity, coordinates, args, cancellationToken)
                .ConfigureAwait(false);
            if (observer is null || !await workflow.PruneObserverAsync(observer, now, cancellationToken).ConfigureAwait(false))
                continue;
            count += await ExecuteAsync(connection, transaction,
                $"delete from {Table("dag_run_subscriptions")} where {coordinates} and lease_expires_at<=@expiresAt",
                cancellationToken, args).ConfigureAwait(false);
        }

        if (now > last)
            await SaveOperationalAtAsync(connection, transaction, runId, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return count;
    }

    private async Task<DagRunObserverRow?> ReadExpiredObserverAsync(DbConnection connection, DbTransaction transaction,
        ObserverIdentity identity, string coordinates, (string, object?)[] args, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            $"select after_version,lease_expires_at from {Table("dag_run_subscriptions")} where {coordinates} and lease_expires_at<=@expiresAt",
            args);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new(new(identity.SubscriptionId, identity.RecipientHostId, identity.RunId,
            new StreamVersion(reader.GetInt64(0)), TimeSpan.FromSeconds(30)), Timestamp(reader, 1));
    }

    private readonly record struct ObserverIdentity(Guid RunId, Guid SubscriptionId, Guid RecipientHostId);

    private sealed class PostgreSqlOutboxTransaction(DbConnection connection, DbTransaction transaction)
        : IDagRunWorkflowTransaction
    {
        public async Task<bool> WorkflowExistsAsync(Guid id, CancellationToken cancellationToken)
        {
            await using var command = Command(connection, transaction,
                "select 1 from orcacore_stream_heads where instance_id=@runId", ("runId", id));
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }

        public async Task AddOutboxAsync(DagRunStoredState run, CancellationToken cancellationToken)
        {
            var slots = await LockObserverNoticesAsync(run, cancellationToken).ConfigureAwait(false);
            foreach (var intent in run.NewOutbox)
            {
                var write = intent.Write;
                if (intent.ObserverCursor is long cursor &&
                    slots.TryGetValue((write.RecipientHostId!.Value, write.DagRunSubscriptionId!.Value), out var slot))
                {
                    if (slot.Version <= cursor)
                        await ExecuteAsync(connection, transaction, """
                            update orcacore_outbox
                            set payload=@payload, observer_version=@version, state='Pending', claimed_until=null
                            where outbox_record_id=@slotId
                            """, cancellationToken, ("payload", write.Payload), ("version", run.Snapshot.StreamVersion.Value),
                            ("slotId", slot.Id)).ConfigureAwait(false);
                    continue;
                }

                var args = new (string, object?)[]
                {
                    ("outboxId", write.OutboxRecordId.Value), ("runId", run.Snapshot.RunId),
                    ("kind", write.Kind), ("recordBytes", write.Payload), ("recipientId", write.RecipientHostId),
                    ("subscriptionId", write.DagRunSubscriptionId),
                    ("observerVersion", intent.ObserverCursor.HasValue ? run.Snapshot.StreamVersion.Value : (long?)null)
                };
                var count = await ExecuteAsync(connection, transaction, """
                    insert into orcacore_outbox
                        (outbox_record_id,instance_id,kind,payload,state,dag_run_owner,recipient_host_id,dag_run_subscription_id,observer_version)
                    values (@outboxId,@runId,@kind,@recordBytes,'Pending',@runId,@recipientId,@subscriptionId,@observerVersion)
                    on conflict (outbox_record_id) do nothing
                    """, cancellationToken, args).ConfigureAwait(false);
                if (count != 0) continue;
                if (intent.ObserverCursor.HasValue)
                    throw new InvalidDataException("DAG_INTEGRITY_CONFLICT: outbox identity collision.");
                await using var command = Command(connection, transaction, """
                    select 1 from orcacore_outbox where outbox_record_id=@outboxId and dag_run_owner=@runId
                      and observer_version is null and kind=@kind and payload=@recordBytes
                      and recipient_host_id is not distinct from @recipientId
                      and dag_run_subscription_id is not distinct from @subscriptionId
                    """, args);
                if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    throw new InvalidDataException("DAG_INTEGRITY_CONFLICT: outbox identity collision.");
            }
        }

        private async Task<Dictionary<(Guid Host, Guid Subscription), (Guid Id, long Version)>> LockObserverNoticesAsync(
            DagRunStoredState run, CancellationToken cancellationToken)
        {
            var slots = new Dictionary<(Guid, Guid), (Guid, long)>();
            var candidates = run.NewOutbox.Where(intent => intent.ObserverCursor.HasValue)
                .Select(intent => intent.Write.OutboxRecordId.Value).ToHashSet();
            if (candidates.Count == 0) return slots;

            // Settlement locks the outbox independently of the run. Observe the winning state
            // and hold it until commit, including when preserving an existing claim unchanged.
            await using var command = Command(connection, transaction, """
                select outbox_record_id,recipient_host_id,dag_run_subscription_id,observer_version
                from orcacore_outbox
                where (dag_run_owner=@runId and observer_version is not null and state in ('Pending','Retryable','Claimed'))
                   or outbox_record_id=any(@ids)
                order by outbox_record_id for update
                """, ("runId", run.Snapshot.RunId), ("ids", candidates.ToArray()));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetGuid(0);
                if (candidates.Contains(id))
                    throw new InvalidDataException("DAG_INTEGRITY_CONFLICT: outbox identity collision.");
                slots.Add((reader.GetGuid(1), reader.GetGuid(2)), (id, reader.GetInt64(3)));
            }
            return slots;
        }

        public async Task<bool> PruneObserverAsync(DagRunObserverRow observer, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var args = new (string, object?)[]
            {
                ("runId", observer.Subscription.RunId), ("subscriptionId", observer.Subscription.SubscriptionId),
                ("recipientId", observer.Subscription.RecipientHostId), ("expiresAt", now)
            };
            await using (var command = Command(connection, transaction,
                             "select state,claimed_until from orcacore_outbox where dag_run_owner=@runId and dag_run_subscription_id=@subscriptionId " +
                             "and recipient_host_id=@recipientId and kind='dag-run-ready-v1' for update", args))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                // Lock every notice, not just notices that were already claimed at query
                // start. A claimant cannot slip between the eligibility test and delete.
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    if (reader.GetString(0) == "Poisoned" || (reader.GetString(0) == "Claimed" &&
                                                              (reader.IsDBNull(1) || Timestamp(reader, 1) > now)))
                        return false;
            }

            await ExecuteAsync(connection, transaction,
                "delete from orcacore_outbox where dag_run_owner=@runId and dag_run_subscription_id=@subscriptionId " +
                "and recipient_host_id=@recipientId and kind='dag-run-ready-v1' and state<>'Poisoned' and (state<>'Claimed' or claimed_until<=@expiresAt)",
                cancellationToken, args).ConfigureAwait(false);
            return true;
        }
    }
}
