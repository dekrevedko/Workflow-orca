using System.Data;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Serialization;
using OrcaCore.Providers.PostgreSql.Internal;
using DurableWorkflowEvent = global::OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Providers.PostgreSql;

/// <summary>
/// Stores durable workflow events and checkpoints in PostgreSQL.
/// </summary>
internal sealed partial class PostgreSqlWorkflowStore :
    IWorkflowEventStore,
    IWorkflowInboxStore,
    IWorkflowStartIdempotencyStore,
    IWorkflowOutboxStore,
    IWorkflowProjectionStore,
    IWorkflowOperationalStore,
    IWorkflowProviderMaintenanceStore,
    IFencedTimerScheduler,
    IAsyncDisposable
{
    private const long StartIdempotencyAdvisoryLockHashSeed = 0;
    private const string DirectRouteStoragePrefix = "direct|";
    private const string CorrelationRouteStoragePrefix = "correlation|";
    private const string DefinitionFanoutTargetRouteStoragePrefix = "definition-fanout-target|";
    private const string DirectTargetStoragePrefix = "direct-target|";
    private static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly global::OrcaCore.WorkflowInstanceStatus[] TerminalStatuses =
    [
        global::OrcaCore.WorkflowInstanceStatus.Completed,
        global::OrcaCore.WorkflowInstanceStatus.Failed,
        global::OrcaCore.WorkflowInstanceStatus.TimedOut,
        global::OrcaCore.WorkflowInstanceStatus.Cancelled,
        global::OrcaCore.WorkflowInstanceStatus.Terminated
    ];

    private readonly NpgsqlDataSource dataSource;
    private readonly bool ownsDataSource;
    private readonly TimeProvider timeProvider;
    private readonly PostgreSqlProjectionStore projectionStore;
    private readonly PostgreSqlTimerScheduler timerScheduler;
    private readonly PostgreSqlWorkflowRetentionStore retentionStore;
    private readonly PostgreSqlWorkflowStoreOptions options;

    /// <summary>
    /// Initializes a PostgreSQL workflow store from a connection string.
    /// </summary>
    public PostgreSqlWorkflowStore(
        string connectionString,
        TimeProvider? timeProvider = null,
        PostgreSqlWorkflowStoreOptions? options = null)
        : this(CreateDataSource(connectionString), ownsDataSource: true, timeProvider, options)
    {
    }

    /// <summary>
    /// Initializes a PostgreSQL workflow store from an existing caller-owned data source.
    /// </summary>
    public PostgreSqlWorkflowStore(
        NpgsqlDataSource dataSource,
        TimeProvider? timeProvider = null,
        PostgreSqlWorkflowStoreOptions? options = null)
        : this(dataSource, ownsDataSource: false, timeProvider, options)
    {
    }

    private PostgreSqlWorkflowStore(
        NpgsqlDataSource dataSource,
        bool ownsDataSource,
        TimeProvider? timeProvider,
        PostgreSqlWorkflowStoreOptions? options)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        this.dataSource = dataSource;
        this.ownsDataSource = ownsDataSource;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.options = options ?? new PostgreSqlWorkflowStoreOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.StartIntentConflictRetryLimit);
        projectionStore = new PostgreSqlProjectionStore(dataSource, Authority);
        timerScheduler = new PostgreSqlTimerScheduler(dataSource, InstanceAuthorityClock);
        retentionStore = new PostgreSqlWorkflowRetentionStore(dataSource, Authority);
    }

    /// <summary>
    /// Creates the provider schema when it is not already present.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await RelationalMigrationRunner
            .ApplyAsync(
                connection,
                PostgreSqlWorkflowStoreMigrations.Journal,
                PostgreSqlWorkflowStoreMigrations.All,
                cancellationToken,
                timeProvider)
            .ConfigureAwait(false);
    }

    private const string CheckpointColumns = """
            select stream_version,
                   content_type,
                   payload,
                   definition_id,
                   definition_version,
                   status,
                   last_step_path,
                   error_summary,
                   outcome_name,
                   continue_as_new_generation,
                   runtime_state,
                   parent_instance_id,
                   root_instance_id
            """;

    internal async Task<CheckpointWrite[]> LoadCheckpointsAsync(InstanceId[] ids, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            CheckpointColumns + ", instance_id from orcacore_checkpoints where instance_id = any(@ids)", connection);
        command.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.Select(id => id.Value).ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<CheckpointWrite>(ids.Length);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(ReadCheckpoint(reader, InstanceId.Parse(reader.GetGuid(13).ToString())));
        return result.ToArray();
    }

    /// <inheritdoc />
    public async Task<Option<CheckpointWrite>> LoadCheckpointAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            CheckpointColumns + " from orcacore_checkpoints where instance_id = @instance_id;",
            connection);
        command.Parameters.AddWithValue("instance_id", instanceId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Option<CheckpointWrite>.None;
        }

        return Option<CheckpointWrite>.Some(ReadCheckpoint(reader, instanceId));
    }

    private static CheckpointWrite ReadCheckpoint(NpgsqlDataReader reader, InstanceId instanceId) =>
        new CheckpointWrite(
            instanceId,
            new StreamVersion(reader.GetInt64(0)),
            reader.GetString(1),
            reader.GetFieldValue<byte[]>(2))
        {
            DefinitionId = reader.IsDBNull(3) ? null : DefinitionId.Parse(reader.GetGuid(3).ToString()),
            DefinitionVersion = reader.IsDBNull(4) ? null : new DefinitionVersion(reader.GetInt32(4)),
            Status = reader.IsDBNull(5)
                ? null
                : Enum.Parse<global::OrcaCore.WorkflowInstanceStatus>(reader.GetString(5)),
            LastStepPath = reader.IsDBNull(6) ? null : reader.GetString(6),
            ErrorSummary = reader.IsDBNull(7) ? null : reader.GetString(7),
            OutcomeName = reader.IsDBNull(8) ? null : reader.GetString(8),
            ContinueAsNewGeneration = reader.GetInt32(9),
            RuntimeState = ReadRuntimeState(reader, 10),
            ParentInstanceId = reader.IsDBNull(11) ? null : InstanceId.Parse(reader.GetGuid(11).ToString()),
            RootInstanceId = reader.IsDBNull(12) ? null : InstanceId.Parse(reader.GetGuid(12).ToString())
        };

    private static WorkflowRuntimeCheckpointState ReadRuntimeState(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return WorkflowRuntimeCheckpointState.Empty;
        }

        return JsonSerializer.Deserialize(
            reader.GetString(ordinal),
            PostgreSqlJsonSerializerContext.Default.WorkflowRuntimeCheckpointState)
            ?? WorkflowRuntimeCheckpointState.Empty;
    }

    /// <inheritdoc />
    public async Task<Result<AppendEventsResult>> AppendAsync(
        ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.StreamId.AggregateKind == DurableAggregateKind.DagRun && batch.DagRun is not null)
            return await DagStore.AppendAsync(batch, cancellationToken).ConfigureAwait(false);
        _ = batch.StreamId.InstanceId;
        if (batch.DagRun is not null) throw new InvalidOperationException("Workflow append cannot contain a DAG append.");
        batch = WorkflowWriteSet.Capture(batch);
        if (!WorkflowWriteSet.TargetsOnlyStream(batch))
            return InstanceAuthority.Conflict();

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        cancellationToken = budget.Token;
        await using (var bounds = new NpgsqlCommand("set local lock_timeout='5s'", connection, transaction))
            await bounds.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var waitKey = batch.WaitContract is { } entry
                ? await Catalog.PrepareWaitAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false)
                : null;
            await using (var identityLock = new NpgsqlCommand(
                "select pg_advisory_xact_lock(hashtextextended(@identity,0))", connection, transaction))
            {
                identityLock.Parameters.AddWithValue("identity", "orcacore:aggregate:" + batch.StreamId.InstanceId.Value.ToString("D"));
                await identityLock.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await using (var collision = new NpgsqlCommand("select 1 from dag_runs where run_id=@id", connection, transaction))
            {
                collision.Parameters.AddWithValue("id", batch.StreamId.InstanceId.Value);
                if (await collision.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                    return global::OrcaCore.Abstractions.Providers.Dag.Internal.DagRunStoreRules.Failure(
                        "DAG_INTEGRITY_CONFLICT", "DAG run owns this aggregate identity");
            }
            await LockStartIdempotencyKeysAsync(
                connection,
                transaction,
                batch.StartIdempotencyOperations.Select(operation => operation.IdempotencyKey),
                cancellationToken).ConfigureAwait(false);

            var targetStorageKeys = batch.InboxTargetPoisonOperations
                .Select(operation => InboxTargetStorageKey(operation.InstanceId))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var lockedStorageRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var storageKey in batch.InboxRouteMutations
                         .Select(mutation => InboxRouteStorageKey(mutation.Route))
                         .Concat(targetStorageKeys)
                         .Distinct(StringComparer.Ordinal)
                         .OrderBy(key => key, StringComparer.Ordinal))
            {
                lockedStorageRevisions[storageKey] = await LockInboxStorageKeyAsync(
                    connection,
                    transaction,
                    storageKey,
                    cancellationToken).ConfigureAwait(false);
            }

            foreach (var routeMutation in batch.InboxRouteMutations)
            {
                var actualRevision = lockedStorageRevisions[InboxRouteStorageKey(routeMutation.Route)];
                if (actualRevision != routeMutation.ExpectedRevision)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return EventStoreConflict.InboxRouteChanged(routeMutation.Route);
                }
            }

            foreach (var inboxWrite in batch.InboxOperations.Where(operation =>
                         operation.EnvelopeFingerprint is not null))
            {
                var existing = await GetInboxIdentityAsync(
                    connection,
                    transaction,
                    inboxWrite.EventId,
                    cancellationToken).ConfigureAwait(false);
                if (existing is not null &&
                    (existing.InstanceId is null || !existing.InstanceId.Equals(batch.StreamId.InstanceId) ||
                     !string.Equals(
                         existing.EnvelopeFingerprint,
                         inboxWrite.EnvelopeFingerprint,
                         StringComparison.Ordinal)))
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return EventStoreConflict.EventIdAlreadyExists(inboxWrite.EventId);
                }
            }


            foreach (var startWrite in batch.StartIdempotencyOperations)
            {
                var intent = await GetStartIntentAsync(
                    connection,
                    transaction,
                    startWrite.IdempotencyKey,
                    forUpdate: true,
                    cancellationToken).ConfigureAwait(false);
                if (intent.HasValue &&
                    (intent.Value.State == InboxStartIntentState.Poisoned ||
                     !intent.Value.DefinitionId.Equals(startWrite.DefinitionId) ||
                     !intent.Value.DefinitionVersion.Equals(startWrite.DefinitionVersion) ||
                     intent.Value.WorkflowInputSchemaDigest != startWrite.InputSchemaDigest ||
                     !string.Equals(
                         intent.Value.WorkflowInputFingerprint,
                         startWrite.InputFingerprint,
                         StringComparison.Ordinal)))
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return EventStoreConflict.StartIdempotencyKeyAlreadyExists(startWrite.IdempotencyKey);
                }
            }

            var (authority, electionTime) = await Authority.LockAsync(connection, transaction,
                batch.StreamId.InstanceId.Value, cancellationToken).ConfigureAwait(false);
            if (!authority.Allows(batch, electionTime))
            {
                // Even expiry rejection must survive a subsequent clock rollback.
                await Authority.SaveAsync(connection, transaction, authority, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return InstanceAuthority.Conflict();
            }

            var actualVersion = await LoadActualVersionAsync(
                connection,
                transaction,
                batch.StreamId,
                cancellationToken).ConfigureAwait(false);
            if (actualVersion != batch.ExpectedVersion)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return EventStoreConflict.ExpectedVersionMismatch(batch.ExpectedVersion, actualVersion);
            }

            var nextVersion = batch.ExpectedVersion.Value;
            foreach (var workflowEvent in batch.Events)
            {
                nextVersion++;
                await InsertEventAsync(
                    connection,
                    transaction,
                    batch.StreamId,
                    new StreamVersion(nextVersion),
                    workflowEvent,
                    cancellationToken).ConfigureAwait(false);
            }

            if (batch.Checkpoint is { } checkpoint)
            {
                await UpsertCheckpointAsync(connection, transaction, checkpoint, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!await TryApplyInboxOperationsAsync(
                    connection,
                    transaction,
                    batch.StreamId.InstanceId,
                    batch.InboxOperations,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                var route = batch.InboxRouteMutations.FirstOrDefault()?.Route ??
                    InboxRouteKey.Direct(
                        batch.StreamId.InstanceId,
                        EventName.Create("inbox-transition"),
                        EventContractVersion.Initial,
                        CorrelationId.Create("inbox-transition"));
                return EventStoreConflict.InboxRouteChanged(route);
            }

            await AdvanceInboxRoutesAsync(
                connection,
                transaction,
                batch.InboxRouteMutations,
                cancellationToken).ConfigureAwait(false);
            await ApplyInboxTargetPoisonOperationsAsync(
                connection,
                transaction,
                batch.InboxTargetPoisonOperations,
                cancellationToken).ConfigureAwait(false);
            foreach (var targetStorageKey in targetStorageKeys)
            {
                await SetInboxStorageRevisionAsync(
                    connection,
                    transaction,
                    targetStorageKey,
                    lockedStorageRevisions[targetStorageKey] + 1,
                    cancellationToken).ConfigureAwait(false);
            }

            if (nextVersion > StreamVersion.Empty.Value)
            {
                await UpsertStreamHeadAsync(
                    connection,
                    transaction,
                    batch.StreamId,
                    new StreamVersion(nextVersion),
                    cancellationToken).ConfigureAwait(false);
            }

            await ApplyStartIdempotencyOperationsAsync(connection, transaction, batch.StartIdempotencyOperations, cancellationToken)
                .ConfigureAwait(false);
            await MaterializePendingStartsAsync(
                connection,
                transaction,
                batch.StartIdempotencyOperations,
                cancellationToken).ConfigureAwait(false);
            await InsertOutboxRecordsAsync(connection, transaction, batch.StreamId.InstanceId, batch.OutboxRecords, cancellationToken)
                .ConfigureAwait(false);
            await PostgreSqlProjectionStore.ApplyProjectionOperationsAsync(
                    connection,
                    transaction,
                    batch.ProjectionOperations,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!await PostgreSqlTimerScheduler.TryUpsertTimerSchedulesAsync(
                    connection, transaction, batch, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return InstanceAuthority.Conflict();
            }

            if (waitKey is not null)
                await Catalog.InsertWaitAsync(connection, transaction, waitKey, batch.WaitContract!.Canonical, cancellationToken)
                    .ConfigureAwait(false);
            authority.Committed(batch);
            await Authority.SaveAsync(connection, transaction, authority, cancellationToken).ConfigureAwait(false);
            // The post-write crash cut must include every transactional write.
            await options
                .InvokeBeforeCommitAsync(CreateAppendContext(batch, new StreamVersion(nextVersion)), cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return Result<AppendEventsResult>.Success(new AppendEventsResult(new StreamVersion(nextVersion)));
        }
        catch (WaitContractMismatchException)
        {
            await RollbackQuietlyAsync(transaction, cancellationToken).ConfigureAwait(false);
            return EventStoreConflict.WaitContractMismatch();
        }
        catch (ProjectionWaitConflictException)
        {
            await RollbackQuietlyAsync(transaction, cancellationToken).ConfigureAwait(false);
            return InstanceAuthority.Conflict();
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation)
        {
            await RollbackQuietlyAsync(transaction, cancellationToken).ConfigureAwait(false);
            if (exception.ConstraintName == "orcacore_outbox_pkey")
            {
                return Result<AppendEventsResult>.Failure(new WorkflowConcurrencyException("Outbox record already exists."));
            }

            if (batch.StartIdempotencyOperations.FirstOrDefault() is { } startWrite)
            {
                var existingStart = await GetStartedAsync(startWrite.IdempotencyKey, cancellationToken)
                    .ConfigureAwait(false);
                if (existingStart.HasValue)
                {
                    return EventStoreConflict.StartIdempotencyKeyAlreadyExists(startWrite.IdempotencyKey);
                }
            }

            if (batch.InboxOperations.FirstOrDefault(operation => operation.EnvelopeFingerprint is not null) is { } inboxWrite)
            {
                var existingEvent = await GetByEventIdAsync(inboxWrite.EventId, cancellationToken)
                    .ConfigureAwait(false);
                if (existingEvent.HasValue)
                {
                    return EventStoreConflict.EventIdAlreadyExists(inboxWrite.EventId);
                }
            }

            var actualVersion = await LoadActualVersionAsync(connection, null, batch.StreamId, cancellationToken)
                .ConfigureAwait(false);
            return EventStoreConflict.ExpectedVersionMismatch(batch.ExpectedVersion, actualVersion);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DurableWorkflowEvent>> LoadTailAsync(
        WorkflowStreamId streamId,
        StreamVersion afterVersion,
        CancellationToken cancellationToken)
    {
        _ = streamId.InstanceId;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select event_type, payload
            from orcacore_events
            where stream_id = @stream_id and version > @after_version
            order by version;
            """,
            connection);
        command.Parameters.AddWithValue("stream_id", streamId.InstanceId.Value);
        command.Parameters.AddWithValue("after_version", afterVersion.Value);

        var events = new List<DurableWorkflowEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(WorkflowEventCodec.Deserialize(reader.GetString(0), reader.GetString(1)));
        }

        return events;
    }

    /// <inheritdoc />
    public async Task<InboxAcceptanceCommitResult> AcceptAsync(
        InboxAcceptance acceptance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acceptance);
        var existing = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken).ConfigureAwait(false);
        if (existing.HasValue)
        {
            return ClassifyInboxAcceptance(existing.Value, acceptance.EnvelopeFingerprint);
        }

        var route = CreateInboxRoute(acceptance.Envelope);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var routeStorageKey = InboxRouteStorageKey(route);
            var targetStorageKey = route.Kind == InboxRouteKinds.Direct
                ? InboxTargetStorageKey(route.InstanceId ?? throw new InvalidOperationException(
                    "A direct inbox route requires an instance."))
                : null;
            var lockedStorageRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var storageKey in new[] { routeStorageKey, targetStorageKey }
                         .Where(key => key is not null)
                         .Cast<string>()
                         .Distinct(StringComparer.Ordinal)
                         .OrderBy(key => key, StringComparer.Ordinal))
            {
                lockedStorageRevisions[storageKey] = await LockInboxStorageKeyAsync(
                    connection,
                    transaction,
                    storageKey,
                    cancellationToken).ConfigureAwait(false);
            }

            if (route.InstanceId is { } targetInstanceId)
            {
                var targetStatus = await LoadInboxTargetStatusAsync(
                    connection,
                    transaction,
                    targetInstanceId,
                    cancellationToken).ConfigureAwait(false);
                if (targetStatus is null)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new InboxAcceptanceCommitResult(
                        InboxAcceptanceCommitDisposition.DirectInstanceNotFound,
                        null);
                }

                if (IsTerminal(targetStatus.Value))
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new InboxAcceptanceCommitResult(
                        InboxAcceptanceCommitDisposition.DirectInstanceTerminal,
                        null);
                }
            }

            await using var command = new NpgsqlCommand(
                """
                insert into orcacore_inbox (
                    instance_id, event_id, envelope_fingerprint, state, route_key, accepted_at,
                    event_name, event_contract_version, correlation_id, causation_event_id, occurred_at,
                    route_kind, route_instance_id, route_definition_id, route_definition_version,
                    start_idempotency_key, workflow_input_content_type, workflow_input_payload,
                    workflow_input_schema_digest, payload_schema_digest,
                    payload_content_type, payload)
                values (
                    @instance_id, @event_id, @envelope_fingerprint, @state, @route_key, @accepted_at,
                    @event_name, @event_contract_version, @correlation_id, @causation_event_id, @occurred_at,
                    @route_kind, @route_instance_id, @route_definition_id, @route_definition_version,
                    @start_idempotency_key, @workflow_input_content_type, @workflow_input_payload,
                    @workflow_input_schema_digest, @payload_schema_digest,
                    @payload_content_type, @payload)
                returning acceptance_sequence;
                """,
                connection,
                transaction);
            command.Parameters.Add("instance_id", NpgsqlDbType.Uuid).Value =
                (object?)acceptance.Envelope.Route.InstanceId?.Value ?? DBNull.Value;
            command.Parameters.AddWithValue("event_id", acceptance.Envelope.EventId.Value);
            command.Parameters.AddWithValue("envelope_fingerprint", acceptance.EnvelopeFingerprint);
            command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
            command.Parameters.AddWithValue("route_key", InboxRouteStorageKey(route));
            command.Parameters.AddWithValue("accepted_at", acceptance.AcceptedAt);
            AddEnvelopeParameters(command, acceptance.Envelope);
            var sequence = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("PostgreSQL did not return an inbox acceptance sequence."));
            await SetInboxStorageRevisionAsync(
                connection,
                transaction,
                routeStorageKey,
                lockedStorageRevisions[routeStorageKey] + 1,
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return new InboxAcceptanceCommitResult(
                InboxAcceptanceCommitDisposition.Accepted,
                new InboxRecord(
                    acceptance.Envelope.Route.InstanceId,
                    acceptance.Envelope.EventId,
                    acceptance.EnvelopeFingerprint,
                    InboxRecordState.Received)
                {
                    Envelope = acceptance.Envelope,
                    Route = route,
                    AcceptanceSequence = sequence,
                    AcceptedAt = acceptance.AcceptedAt
                });
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation)
        {
            await RollbackQuietlyAsync(transaction, cancellationToken).ConfigureAwait(false);
            var raced = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken).ConfigureAwait(false);
            if (!raced.HasValue)
            {
                throw;
            }

            return ClassifyInboxAcceptance(raced.Value, acceptance.EnvelopeFingerprint);
        }
    }

    /// <inheritdoc />
    public async Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(
        InboxDefinitionFanoutAcceptance request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.MaximumTargetCount);
        if (request.Acceptance.Envelope.Route.Kind != InboxRouteKinds.DefinitionFanout ||
            !Equals(request.Acceptance.Envelope.Route.DefinitionId, request.DefinitionId))
        {
            throw new ArgumentException(
                "Definition fanout requires a matching definition-fanout envelope route.",
                nameof(request));
        }
        var acceptance = request.Acceptance;
        var existing = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken).ConfigureAwait(false);
        if (existing.HasValue)
        {
            return (ClassifyInboxAcceptance(existing.Value, acceptance.EnvelopeFingerprint)) with
            {
                DefinitionFanoutTargets = await LoadDefinitionFanoutTargetIdsAsync(
                    acceptance.Envelope.EventId,
                    cancellationToken).ConfigureAwait(false)
            };
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var targetIds = new List<InstanceId>();
            await using (var targets = new NpgsqlCommand(
                """
                select instance_id
                from orcacore_instance_projections
                where definition_id = @definition_id
                  and status <> all(@terminal_statuses)
                order by instance_id;
                """,
                connection,
                transaction))
            {
                targets.Parameters.AddWithValue("definition_id", request.DefinitionId.Value);
                targets.Parameters.AddWithValue(
                    "terminal_statuses",
                    TerminalStatuses.Select(status => status.ToString()).ToArray());
                await using var reader = await targets.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    targetIds.Add(InstanceId.Parse(reader.GetGuid(0).ToString()));
                }
            }

            if (targetIds.Count > request.MaximumTargetCount)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new InboxAcceptanceCommitResult(
                    InboxAcceptanceCommitDisposition.FanoutLimitExceeded,
                    null);
            }

            long rootSequence;
            await using (var command = new NpgsqlCommand(
                """
                insert into orcacore_inbox (
                    instance_id, event_id, envelope_fingerprint, state, route_key, accepted_at,
                    event_name, event_contract_version, correlation_id, causation_event_id, occurred_at,
                    route_kind, route_instance_id, route_definition_id, route_definition_version,
                    start_idempotency_key, workflow_input_content_type, workflow_input_payload,
                    workflow_input_schema_digest, payload_schema_digest,
                    payload_content_type, payload)
                values (
                    null, @event_id, @envelope_fingerprint, @state, null, @accepted_at,
                    @event_name, @event_contract_version, @correlation_id, @causation_event_id, @occurred_at,
                    @route_kind, @route_instance_id, @route_definition_id, @route_definition_version,
                    @start_idempotency_key, @workflow_input_content_type, @workflow_input_payload,
                    @workflow_input_schema_digest, @payload_schema_digest,
                    @payload_content_type, @payload)
                returning acceptance_sequence;
                """,
                connection,
                transaction))
            {
                command.Parameters.AddWithValue("event_id", acceptance.Envelope.EventId.Value);
                command.Parameters.AddWithValue("envelope_fingerprint", acceptance.EnvelopeFingerprint);
                command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
                command.Parameters.AddWithValue("accepted_at", acceptance.AcceptedAt);
                AddEnvelopeParameters(command, acceptance.Envelope);
                rootSequence = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("PostgreSQL did not return a fanout acceptance sequence."));
            }

            foreach (var instanceId in targetIds)
            {
                var route = InboxRouteKey.DefinitionFanoutTarget(
                    instanceId,
                    request.DefinitionId,
                    EventName.Create(acceptance.Envelope.EventName),
                    new EventContractVersion(acceptance.Envelope.EventContractVersion),
                    acceptance.Envelope.CorrelationId);
                var revision = await LockInboxRouteAsync(
                    connection,
                    transaction,
                    route,
                    cancellationToken).ConfigureAwait(false);
                await using var target = new NpgsqlCommand(
                    """
                    insert into orcacore_inbox_fanout_targets (
                        event_id, root_sequence, instance_id, state, route_key)
                    values (@event_id, @root_sequence, @instance_id, @state, @route_key);
                    """,
                    connection,
                    transaction);
                target.Parameters.AddWithValue("event_id", acceptance.Envelope.EventId.Value);
                target.Parameters.AddWithValue("root_sequence", rootSequence);
                target.Parameters.AddWithValue("instance_id", instanceId.Value);
                target.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
                target.Parameters.AddWithValue("route_key", InboxRouteStorageKey(route));
                await target.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await SetInboxRouteRevisionAsync(
                    connection,
                    transaction,
                    route,
                    revision + 1,
                    cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new InboxAcceptanceCommitResult(
                InboxAcceptanceCommitDisposition.Accepted,
                new InboxRecord(
                    null,
                    acceptance.Envelope.EventId,
                    acceptance.EnvelopeFingerprint,
                    InboxRecordState.Received)
                {
                    Envelope = acceptance.Envelope,
                    AcceptanceSequence = rootSequence,
                    AcceptedAt = acceptance.AcceptedAt
                })
            {
                DefinitionFanoutTargets = targetIds
            };
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation)
        {
            await RollbackQuietlyAsync(transaction, cancellationToken).ConfigureAwait(false);
            var raced = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken).ConfigureAwait(false);
            if (!raced.HasValue)
            {
                throw;
            }

            return (ClassifyInboxAcceptance(raced.Value, acceptance.EnvelopeFingerprint)) with
            {
                DefinitionFanoutTargets = await LoadDefinitionFanoutTargetIdsAsync(
                    acceptance.Envelope.EventId,
                    cancellationToken).ConfigureAwait(false)
            };
        }
    }

    /// <inheritdoc />
    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(
        InboxStartOrDeliverAcceptance request,
        CancellationToken cancellationToken) =>
        AcceptStartOrDeliverCoreAsync(request, attempt: 1, cancellationToken);

    private async Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverCoreAsync(
        InboxStartOrDeliverAcceptance request,
        int attempt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StartIdempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkflowInputContentType);
        ArgumentNullException.ThrowIfNull(request.WorkflowInputPayload);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkflowInputFingerprint);
        ValidateStartOrDeliverRoute(request);

        var acceptance = request.Acceptance;
        var existingEvent = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken)
            .ConfigureAwait(false);
        if (existingEvent.HasValue)
        {
            if (existingEvent.Value.InstanceId is null &&
                string.Equals(
                    existingEvent.Value.EnvelopeFingerprint,
                    acceptance.EnvelopeFingerprint,
                    StringComparison.Ordinal))
            {
                await RepairCommittedStartOrDeliverAsync(request, cancellationToken).ConfigureAwait(false);
                existingEvent = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken)
                    .ConfigureAwait(false);
            }

            return ClassifyInboxAcceptance(existingEvent.Value, acceptance.EnvelopeFingerprint);
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            // The key lock serializes compatible start ownership. ReadCommitted is intentional:
            // after waiting for the prior key holder, the binding reads must observe its commit.
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await LockStartIdempotencyKeyAsync(
                connection,
                transaction,
                request.StartIdempotencyKey,
                cancellationToken).ConfigureAwait(false);

            // A prior key holder may have committed both identities while we waited.
            // Event identity takes precedence over any incompatible start binding.
            existingEvent = await ReadInboxRecordAsync(connection, transaction, acceptance.Envelope.EventId, cancellationToken)
                .ConfigureAwait(false);
            if (existingEvent.HasValue)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return ClassifyInboxAcceptance(existingEvent.Value, acceptance.EnvelopeFingerprint);
            }

            var started = await GetStartedAsync(
                connection,
                transaction,
                request.StartIdempotencyKey,
                forUpdate: true,
                cancellationToken).ConfigureAwait(false);
            var intent = await GetStartIntentAsync(
                connection,
                transaction,
                request.StartIdempotencyKey,
                forUpdate: true,
                cancellationToken).ConfigureAwait(false);
            if (CreateStartConflict(started, intent, request) is { } conflict)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new InboxAcceptanceCommitResult(
                    InboxAcceptanceCommitDisposition.StartConflict,
                    null)
                {
                    StartConflict = conflict
                };
            }

            await options.InvokeAfterStartOrDeliverBindingReadAsync(
                    new PostgreSqlStartOrDeliverReadContext(
                        request.StartIdempotencyKey,
                        started.HasValue,
                        intent.HasValue),
                    cancellationToken)
                .ConfigureAwait(false);

            if (!intent.HasValue)
            {
                await InsertStartIntentAsync(
                    connection,
                    transaction,
                    request,
                    started.HasValue ? started.Value : null,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (started.HasValue && intent.Value.State == InboxStartIntentState.Pending)
            {
                await MarkStartIntentMaterializedAsync(
                    connection,
                    transaction,
                    started.Value,
                    cancellationToken).ConfigureAwait(false);
                await AttachPendingStartEventsAsync(
                    connection,
                    transaction,
                    started.Value,
                    cancellationToken).ConfigureAwait(false);
            }

            var route = started.HasValue
                ? InboxRouteKey.Direct(
                    started.Value.InstanceId,
                    EventName.Create(acceptance.Envelope.EventName),
                    new EventContractVersion(acceptance.Envelope.EventContractVersion),
                    acceptance.Envelope.CorrelationId)
                : null;
            var routeRevision = route is null
                ? (long?)null
                : await LockInboxRouteAsync(connection, transaction, route, cancellationToken).ConfigureAwait(false);
            long sequence;
            await using (var command = new NpgsqlCommand(
                """
                insert into orcacore_inbox (
                    instance_id, event_id, envelope_fingerprint, state, route_key, accepted_at,
                    event_name, event_contract_version, correlation_id, causation_event_id, occurred_at,
                    route_kind, route_instance_id, route_definition_id, route_definition_version,
                    start_idempotency_key, workflow_input_content_type, workflow_input_payload,
                    workflow_input_schema_digest, payload_schema_digest,
                    payload_content_type, payload)
                values (
                    @instance_id, @event_id, @envelope_fingerprint, @state, @route_key, @accepted_at,
                    @event_name, @event_contract_version, @correlation_id, @causation_event_id, @occurred_at,
                    @route_kind, @route_instance_id, @route_definition_id, @route_definition_version,
                    @start_idempotency_key, @workflow_input_content_type, @workflow_input_payload,
                    @workflow_input_schema_digest, @payload_schema_digest,
                    @payload_content_type, @payload)
                returning acceptance_sequence;
                """,
                connection,
                transaction))
            {
                command.Parameters.Add("instance_id", NpgsqlDbType.Uuid).Value =
                    started.HasValue ? started.Value.InstanceId.Value : DBNull.Value;
                command.Parameters.AddWithValue("event_id", acceptance.Envelope.EventId.Value);
                command.Parameters.AddWithValue("envelope_fingerprint", acceptance.EnvelopeFingerprint);
                command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
                command.Parameters.Add("route_key", NpgsqlDbType.Text).Value =
                    route is null ? DBNull.Value : InboxRouteStorageKey(route);
                command.Parameters.AddWithValue("accepted_at", acceptance.AcceptedAt);
                AddEnvelopeParameters(command, acceptance.Envelope);
                sequence = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("PostgreSQL did not return a start-intent acceptance sequence."));
            }

            if (route is not null && routeRevision is not null)
            {
                await SetInboxRouteRevisionAsync(
                    connection,
                    transaction,
                    route,
                    routeRevision.Value + 1,
                    cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (!started.HasValue)
            {
                // The shared key lock prevents a new symmetric miss. This post-commit pass also
                // repairs a compatible binding left by an interrupted or previously deployed path;
                // a later direct start performs the symmetric attachment in AppendAsync.
                await RepairCommittedStartOrDeliverAsync(request, cancellationToken).ConfigureAwait(false);
                var repaired = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken)
                    .ConfigureAwait(false);
                if (repaired.HasValue)
                {
                    return new InboxAcceptanceCommitResult(
                        InboxAcceptanceCommitDisposition.Accepted,
                        repaired.Value);
                }
            }

            return new InboxAcceptanceCommitResult(
                InboxAcceptanceCommitDisposition.Accepted,
                new InboxRecord(
                    started.HasValue ? started.Value.InstanceId : null,
                    acceptance.Envelope.EventId,
                    acceptance.EnvelopeFingerprint,
                    InboxRecordState.Received)
                {
                    Envelope = acceptance.Envelope,
                    Route = route,
                    AcceptanceSequence = sequence,
                    AcceptedAt = acceptance.AcceptedAt
                });
        }
        catch (PostgresException exception) when (exception.SqlState is
                   PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation or PostgresErrorCodes.SerializationFailure)
        {
            await RollbackQuietlyAsync(transaction, cancellationToken).ConfigureAwait(false);
            var racedEvent = await GetByEventIdAsync(acceptance.Envelope.EventId, cancellationToken)
                .ConfigureAwait(false);
            if (racedEvent.HasValue)
            {
                return ClassifyInboxAcceptance(racedEvent.Value, acceptance.EnvelopeFingerprint);
            }

            if (attempt >= options.StartIntentConflictRetryLimit)
            {
                throw;
            }

            return await AcceptStartOrDeliverCoreAsync(request, attempt + 1, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        string startIdempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startIdempotencyKey);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetStartIntentAsync(
            connection,
            transaction: null,
            startIdempotencyKey,
            forUpdate: false,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
        InboxMatchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var revisions = new List<InboxRouteRevision>(request.Routes.Count);
        foreach (var route in request.Routes.OrderBy(InboxRouteStorageKey, StringComparer.Ordinal))
        {
            revisions.Add(new InboxRouteRevision(
                route,
                await LockInboxRouteAsync(connection, transaction, route, cancellationToken).ConfigureAwait(false)));
        }

        await using var command = new NpgsqlCommand(
            """
            select event_id, instance_id
            from (
                select event_id, instance_id, acceptance_sequence
                from orcacore_inbox
                where state = @state
                  and route_key = any(@route_keys)
                union all
                select event_id, instance_id, acceptance_sequence
                from orcacore_inbox_fanout_targets
                where state = @state
                  and route_key = any(@route_keys)
            ) pending
            order by acceptance_sequence, event_id, instance_id
            limit 1;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
        command.Parameters.AddWithValue(
            "route_keys",
            request.Routes.Select(InboxRouteStorageKey).ToArray());
        EventId? eventId = null;
        InstanceId? targetInstanceId = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                eventId = EventId.Create(reader.GetString(0));
                targetInstanceId = reader.IsDBNull(1)
                    ? null
                    : InstanceId.Parse(reader.GetGuid(1).ToString());
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        InboxRecord? pending = null;
        if (eventId is not null)
        {
            var loaded = targetInstanceId is null
                ? await GetByEventIdAsync(eventId, cancellationToken).ConfigureAwait(false)
                : await GetAsync(targetInstanceId, eventId, cancellationToken).ConfigureAwait(false);
            pending = loaded.HasValue ? loaded.Value : null;
        }

        return new InboxMatchSnapshot(pending, revisions);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
        long afterAcceptanceSequence,
        int maxCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterAcceptanceSequence);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select event_id, instance_id
            from (
                select event_id, instance_id, acceptance_sequence
                from orcacore_inbox
                where state = @state
                  and route_kind is distinct from @definition_fanout_route_kind
                  and acceptance_sequence > @after_acceptance_sequence
                union all
                select event_id, instance_id, acceptance_sequence
                from orcacore_inbox_fanout_targets
                where state = @state
                  and acceptance_sequence > @after_acceptance_sequence
            ) received
            order by acceptance_sequence, event_id, instance_id
            limit @max_count;
            """,
            connection);
        command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
        command.Parameters.AddWithValue(
            "definition_fanout_route_kind",
            InboxRouteKinds.DefinitionFanout);
        command.Parameters.AddWithValue("after_acceptance_sequence", afterAcceptanceSequence);
        command.Parameters.AddWithValue("max_count", maxCount);
        var identities = new List<InboxRecordIdentity>(maxCount);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                identities.Add(new InboxRecordIdentity(
                    EventId.Create(reader.GetString(0)),
                    reader.IsDBNull(1) ? null : InstanceId.Parse(reader.GetGuid(1).ToString())));
            }
        }

        var records = new List<InboxRecord>(identities.Count);
        foreach (var identity in identities)
        {
            var record = identity.TargetInstanceId is null
                ? await GetByEventIdAsync(identity.EventId, cancellationToken).ConfigureAwait(false)
                : await GetAsync(identity.TargetInstanceId, identity.EventId, cancellationToken).ConfigureAwait(false);
            if (record.HasValue && record.Value.State == InboxRecordState.Received)
            {
                records.Add(record.Value);
            }
        }

        return records;
    }

    Task<IReadOnlyList<InboxRecord>> IWorkflowInboxStore.ListReceivedAsync(
        long afterAcceptanceSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        ListReceivedAsync(afterAcceptanceSequence, maxCount, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
        DateTimeOffset eligibleAt,
        int maxCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select event_id, instance_id
            from (
                select event_id, instance_id, handoff_retry_not_before, acceptance_sequence
                from orcacore_inbox
                where state = @state
                  and handoff_failure_count > 0
                  and handoff_retry_not_before <= @eligible_at
                union all
                select event_id, instance_id, handoff_retry_not_before, acceptance_sequence
                from orcacore_inbox_fanout_targets
                where state = @state
                  and handoff_failure_count > 0
                  and handoff_retry_not_before <= @eligible_at
            ) retryable
            order by handoff_retry_not_before, acceptance_sequence, event_id, instance_id
            limit @max_count;
            """,
            connection);
        command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
        command.Parameters.AddWithValue("eligible_at", eligibleAt);
        command.Parameters.AddWithValue("max_count", maxCount);
        var identities = new List<InboxRecordIdentity>(maxCount);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                identities.Add(new InboxRecordIdentity(
                    EventId.Create(reader.GetString(0)),
                    reader.IsDBNull(1) ? null : InstanceId.Parse(reader.GetGuid(1).ToString())));
            }
        }

        var records = new List<InboxRecord>(identities.Count);
        foreach (var identity in identities)
        {
            var record = identity.TargetInstanceId is null
                ? await GetByEventIdAsync(identity.EventId, cancellationToken).ConfigureAwait(false)
                : await GetAsync(identity.TargetInstanceId, identity.EventId, cancellationToken).ConfigureAwait(false);
            if (record.HasValue && record.Value.State == InboxRecordState.Received)
            {
                records.Add(record.Value);
            }
        }

        return records;
    }

    /// <inheritdoc />
    public async Task MarkPoisonedAsync(
        EventId eventId,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var existing = await GetByEventIdAsync(eventId, cancellationToken).ConfigureAwait(false);
        if (!existing.HasValue)
        {
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        if (existing.Value.Envelope?.Route is
                { Kind: InboxRouteKinds.StartOrDeliver, StartIdempotencyKey: { } startKey })
        {
            var intent = await GetStartIntentAsync(
                connection,
                transaction,
                startKey,
                forUpdate: true,
                cancellationToken).ConfigureAwait(false);
            if (intent.HasValue && intent.Value.State == InboxStartIntentState.Pending)
            {
                await using (var poisonIntent = new NpgsqlCommand(
                    """
                    update orcacore_pending_start_intents
                    set state = @state,
                        poison_code = @poison_code,
                        poison_detail = @poison_detail
                    where start_idempotency_key = @start_idempotency_key
                      and state = @pending;
                    """,
                    connection,
                    transaction))
                {
                    poisonIntent.Parameters.AddWithValue("state", InboxStartIntentState.Poisoned.ToString());
                    poisonIntent.Parameters.AddWithValue("poison_code", code);
                    poisonIntent.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value =
                        (object?)detail ?? DBNull.Value;
                    poisonIntent.Parameters.AddWithValue("start_idempotency_key", startKey);
                    poisonIntent.Parameters.AddWithValue("pending", InboxStartIntentState.Pending.ToString());
                    await poisonIntent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var poisonEvents = new NpgsqlCommand(
                    """
                    update orcacore_inbox
                    set state = @state,
                        poison_code = @poison_code,
                        poison_detail = @poison_detail
                    where start_idempotency_key = @start_idempotency_key
                      and state = @expected_state;
                    """,
                    connection,
                    transaction))
                {
                    poisonEvents.Parameters.AddWithValue("state", InboxRecordState.Poisoned.ToString());
                    poisonEvents.Parameters.AddWithValue("poison_code", code);
                    poisonEvents.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value =
                        (object?)detail ?? DBNull.Value;
                    poisonEvents.Parameters.AddWithValue("start_idempotency_key", startKey);
                    poisonEvents.Parameters.AddWithValue("expected_state", expectedState.ToString());
                    await poisonEvents.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var route = existing.Value.Route;
        var revision = route is null
            ? (long?)null
            : await LockInboxRouteAsync(connection, transaction, route, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            update orcacore_inbox
            set state = @state,
                poison_code = @poison_code,
                poison_detail = @poison_detail
            where event_id = @event_id
              and state = @expected_state;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("state", InboxRecordState.Poisoned.ToString());
        command.Parameters.AddWithValue("poison_code", code);
        command.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value = (object?)detail ?? DBNull.Value;
        command.Parameters.AddWithValue("event_id", eventId.Value);
        command.Parameters.AddWithValue("expected_state", expectedState.ToString());
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (changed != 0 && route is not null && revision is not null)
        {
            await SetInboxRouteRevisionAsync(
                connection,
                transaction,
                route,
                revision.Value + 1,
                cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task MarkPoisonedAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var identity = await ResolveInboxIdentityAsync(recordIdentity, cancellationToken).ConfigureAwait(false);
        if (identity.Kind == InboxIdentityKind.Missing)
        {
            return;
        }
        if (identity.Kind == InboxIdentityKind.Root)
        {
            await MarkPoisonedAsync(
                recordIdentity.EventId,
                expectedState,
                code,
                detail,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var route = identity.Route ?? throw new InvalidOperationException(
            "A fanout-target identity resolution requires an inbox route.");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var revision = await LockInboxRouteAsync(connection, transaction, route, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            update orcacore_inbox_fanout_targets
            set state = @state,
                poison_code = @poison_code,
                poison_detail = @poison_detail
            where event_id = @event_id
              and instance_id = @instance_id
              and state = @expected_state;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("state", InboxRecordState.Poisoned.ToString());
        command.Parameters.AddWithValue("poison_code", code);
        command.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value = (object?)detail ?? DBNull.Value;
        command.Parameters.AddWithValue("event_id", recordIdentity.EventId.Value);
        command.Parameters.AddWithValue("instance_id", recordIdentity.TargetInstanceId!.Value);
        command.Parameters.AddWithValue("expected_state", expectedState.ToString());
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 0)
        {
            await SetInboxRouteRevisionAsync(
                connection,
                transaction,
                route,
                revision + 1,
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RecordHandoffFailureAsync(
        EventId eventId,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        ValidateHandoffFailureArguments(expectedFailureCount, maxFailureCount, code);

        var existing = await GetByEventIdAsync(eventId, cancellationToken).ConfigureAwait(false);
        if (!existing.HasValue)
        {
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var route = existing.Value.Route;
        var revision = route is null
            ? (long?)null
            : await LockInboxRouteAsync(connection, transaction, route, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            update orcacore_inbox
            set handoff_failure_count = handoff_failure_count + 1,
                handoff_retry_not_before = case
                    when handoff_failure_count + 1 >= @max_failure_count then null
                    else @retry_not_before
                end,
                state = case
                    when handoff_failure_count + 1 >= @max_failure_count then @poisoned_state
                    else state
                end,
                poison_code = case
                    when handoff_failure_count + 1 >= @max_failure_count then @poison_code
                    else poison_code
                end,
                poison_detail = case
                    when handoff_failure_count + 1 >= @max_failure_count then @poison_detail
                    else poison_detail
                end
            where event_id = @event_id
              and state = @expected_state
              and handoff_failure_count = @expected_failure_count
            returning state;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("max_failure_count", maxFailureCount);
        command.Parameters.AddWithValue("retry_not_before", retryNotBefore);
        command.Parameters.AddWithValue("poisoned_state", InboxRecordState.Poisoned.ToString());
        command.Parameters.AddWithValue("poison_code", code);
        command.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value = (object?)detail ?? DBNull.Value;
        command.Parameters.AddWithValue("event_id", eventId.Value);
        command.Parameters.AddWithValue("expected_state", expectedState.ToString());
        command.Parameters.AddWithValue("expected_failure_count", expectedFailureCount);
        var resultingState = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.Equals(resultingState, InboxRecordState.Poisoned.ToString(), StringComparison.Ordinal) &&
            route is not null &&
            revision is not null)
        {
            await SetInboxRouteRevisionAsync(
                connection,
                transaction,
                route,
                revision.Value + 1,
                cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RecordHandoffFailureAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordIdentity);
        ValidateHandoffFailureArguments(expectedFailureCount, maxFailureCount, code);
        var identity = await ResolveInboxIdentityAsync(recordIdentity, cancellationToken).ConfigureAwait(false);
        if (identity.Kind == InboxIdentityKind.Missing)
        {
            return;
        }
        if (identity.Kind == InboxIdentityKind.Root)
        {
            await RecordHandoffFailureAsync(
                recordIdentity.EventId,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var route = identity.Route ?? throw new InvalidOperationException(
            "A fanout-target identity resolution requires an inbox route.");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var revision = await LockInboxRouteAsync(connection, transaction, route, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            update orcacore_inbox_fanout_targets
            set handoff_failure_count = handoff_failure_count + 1,
                handoff_retry_not_before = case
                    when handoff_failure_count + 1 >= @max_failure_count then null
                    else @retry_not_before
                end,
                state = case
                    when handoff_failure_count + 1 >= @max_failure_count then @poisoned_state
                    else state
                end,
                poison_code = case
                    when handoff_failure_count + 1 >= @max_failure_count then @poison_code
                    else poison_code
                end,
                poison_detail = case
                    when handoff_failure_count + 1 >= @max_failure_count then @poison_detail
                    else poison_detail
                end
            where event_id = @event_id
              and instance_id = @instance_id
              and state = @expected_state
              and handoff_failure_count = @expected_failure_count
            returning state;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("max_failure_count", maxFailureCount);
        command.Parameters.AddWithValue("retry_not_before", retryNotBefore);
        command.Parameters.AddWithValue("poisoned_state", InboxRecordState.Poisoned.ToString());
        command.Parameters.AddWithValue("poison_code", code);
        command.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value = (object?)detail ?? DBNull.Value;
        command.Parameters.AddWithValue("event_id", recordIdentity.EventId.Value);
        command.Parameters.AddWithValue("instance_id", recordIdentity.TargetInstanceId!.Value);
        command.Parameters.AddWithValue("expected_state", expectedState.ToString());
        command.Parameters.AddWithValue("expected_failure_count", expectedFailureCount);
        var resultingState = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.Equals(resultingState, InboxRecordState.Poisoned.ToString(), StringComparison.Ordinal))
        {
            await SetInboxRouteRevisionAsync(
                connection,
                transaction,
                route,
                revision + 1,
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<InboxIdentityResolution> ResolveInboxIdentityAsync(
        InboxRecordIdentity recordIdentity,
        CancellationToken cancellationToken)
    {
        if (recordIdentity.TargetInstanceId is null)
        {
            return new InboxIdentityResolution(InboxIdentityKind.Root, Route: null);
        }

        var existing = await GetAsync(
            recordIdentity.TargetInstanceId,
            recordIdentity.EventId,
            cancellationToken).ConfigureAwait(false);
        if (!existing.HasValue || existing.Value.Route is not { } route)
        {
            return new InboxIdentityResolution(InboxIdentityKind.Missing, Route: null);
        }

        return route.Kind == InboxRouteKinds.DefinitionFanoutTarget
            ? new InboxIdentityResolution(InboxIdentityKind.FanoutTarget, route)
            : new InboxIdentityResolution(InboxIdentityKind.Root, Route: null);
    }

    private static void ValidateHandoffFailureArguments(
        int expectedFailureCount,
        int maxFailureCount,
        string code)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedFailureCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFailureCount);
        if (expectedFailureCount >= maxFailureCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedFailureCount),
                expectedFailureCount,
                "The observed failure count must be below the terminal failure count.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(code);
    }

    private sealed record InboxIdentityResolution(InboxIdentityKind Kind, InboxRouteKey? Route);

    private enum InboxIdentityKind
    {
        Missing,
        Root,
        FanoutTarget
    }

    /// <inheritdoc />
    public async Task<Option<InboxRecord>> GetAsync(
        InstanceId instanceId,
        EventId eventId,
        CancellationToken cancellationToken)
    {
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand(
            """
            select state, acceptance_sequence, poison_code, poison_detail,
                   handoff_failure_count, handoff_retry_not_before
            from orcacore_inbox_fanout_targets
            where event_id = @event_id
              and instance_id = @instance_id;
            """,
            connection))
        {
            command.Parameters.AddWithValue("event_id", eventId.Value);
            command.Parameters.AddWithValue("instance_id", instanceId.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var state = Enum.Parse<InboxRecordState>(reader.GetString(0));
                var sequence = reader.GetInt64(1);
                var poisonCode = reader.IsDBNull(2) ? null : reader.GetString(2);
                var poisonDetail = reader.IsDBNull(3) ? null : reader.GetString(3);
                var failureCount = reader.GetInt32(4);
                DateTimeOffset? retryNotBefore = reader.IsDBNull(5)
                    ? null
                    : reader.GetFieldValue<DateTimeOffset>(5);
                await reader.DisposeAsync().ConfigureAwait(false);
                var root = await GetByEventIdAsync(eventId, cancellationToken).ConfigureAwait(false);
                if (!root.HasValue || root.Value.Envelope is not { } envelope ||
                    envelope.Route.DefinitionId is not { } definitionId)
                {
                    return Option<InboxRecord>.None;
                }

                return Option<InboxRecord>.Some(new InboxRecord(
                    instanceId,
                    eventId,
                    root.Value.EnvelopeFingerprint,
                    state)
                {
                    Envelope = envelope,
                    Route = InboxRouteKey.DefinitionFanoutTarget(
                        instanceId,
                        definitionId,
                        EventName.Create(envelope.EventName),
                        new EventContractVersion(envelope.EventContractVersion),
                        envelope.CorrelationId),
                    AcceptanceSequence = sequence,
                    AcceptedAt = root.Value.AcceptedAt,
                    PoisonCode = poisonCode,
                    PoisonDetail = poisonDetail,
                    HandoffFailureCount = failureCount,
                    HandoffRetryNotBefore = retryNotBefore
                });
            }
        }

        var record = await GetByEventIdAsync(eventId, cancellationToken).ConfigureAwait(false);
        return record.HasValue && record.Value.InstanceId?.Equals(instanceId) == true
            ? record
            : Option<InboxRecord>.None;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(
        EventId eventId,
        CancellationToken cancellationToken)
    {
        var targetIds = await LoadDefinitionFanoutTargetIdsAsync(eventId, cancellationToken).ConfigureAwait(false);
        var records = new List<InboxRecord>(targetIds.Count);
        foreach (var targetId in targetIds)
        {
            var target = await GetAsync(targetId, eventId, cancellationToken).ConfigureAwait(false);
            if (target.HasValue)
            {
                records.Add(target.Value);
            }
        }

        return records;
    }

    /// <inheritdoc />
    public async Task<Option<InboxRecord>> GetByEventIdAsync(
        EventId eventId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadInboxRecordAsync(connection, null, eventId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Option<InboxRecord>> ReadInboxRecordAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, EventId eventId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select
                instance_id,
                envelope_fingerprint,
                state,
                event_name,
                event_contract_version,
                correlation_id,
                causation_event_id,
                occurred_at,
                route_kind,
                route_instance_id,
                route_definition_id,
                route_definition_version,
                start_idempotency_key,
                workflow_input_content_type,
                workflow_input_payload,
                payload_content_type,
                payload,
                acceptance_sequence,
                accepted_at,
                poison_code,
                poison_detail,
                handoff_failure_count,
                handoff_retry_not_before,
                workflow_input_schema_digest,
                payload_schema_digest
            from orcacore_inbox
            where event_id = @event_id;
            """,
            connection, transaction);
        command.Parameters.AddWithValue("event_id", eventId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Option<InboxRecord>.None;
        }

        var instanceId = reader.IsDBNull(0) ? null : InstanceId.Parse(reader.GetGuid(0).ToString());
        var envelope = reader.IsDBNull(3)
            ? null
            : new DurableEventEnvelope
            {
                EventId = eventId,
                EventName = reader.GetString(3),
                EventContractVersion = reader.GetInt32(4),
                CorrelationId = CorrelationId.Create(reader.GetString(5)),
                CausationEventId = reader.IsDBNull(6) ? null : EventId.Create(reader.GetString(6)),
                OccurredAt = reader.GetFieldValue<DateTimeOffset>(7),
                Route = new DurableEventRouteEnvelope
                {
                    Kind = reader.GetString(8),
                    InstanceId = reader.IsDBNull(9) ? null : InstanceId.Parse(reader.GetGuid(9).ToString()),
                    DefinitionId = reader.IsDBNull(10) ? null : DefinitionId.Parse(reader.GetGuid(10).ToString()),
                    DefinitionVersion = reader.IsDBNull(11) ? null : new DefinitionVersion(reader.GetInt32(11)),
                    StartIdempotencyKey = reader.IsDBNull(12) ? null : reader.GetString(12),
                    WorkflowInputSchemaDigest = reader.IsDBNull(23) ? null : reader.GetString(23),
                    WorkflowInputContentType = reader.IsDBNull(13) ? null : reader.GetString(13),
                    WorkflowInputPayload = reader.IsDBNull(14) ? null : reader.GetFieldValue<byte[]>(14)
                },
                PayloadSchemaDigest = reader.IsDBNull(24) ? null : reader.GetString(24),
                PayloadContentType = reader.IsDBNull(15) ? null : reader.GetString(15),
                Payload = reader.IsDBNull(16) ? null : reader.GetFieldValue<byte[]>(16)
            };
        return Option<InboxRecord>.Some(new InboxRecord(
            instanceId,
            eventId,
            reader.GetString(1),
            Enum.Parse<InboxRecordState>(reader.GetString(2)))
        {
            Envelope = envelope,
            Route = envelope is null ||
                envelope.Route.Kind == InboxRouteKinds.DefinitionFanout ||
                (envelope.Route.Kind == InboxRouteKinds.StartOrDeliver && instanceId is null)
                ? null
                : CreateInboxRoute(envelope, instanceId),
            AcceptanceSequence = reader.IsDBNull(17) ? 0 : reader.GetInt64(17),
            AcceptedAt = reader.GetFieldValue<DateTimeOffset>(18),
            PoisonCode = reader.IsDBNull(19) ? null : reader.GetString(19),
            PoisonDetail = reader.IsDBNull(20) ? null : reader.GetString(20),
            HandoffFailureCount = reader.GetInt32(21),
            HandoffRetryNotBefore = reader.IsDBNull(22) ? null : reader.GetFieldValue<DateTimeOffset>(22)
        });
    }

    /// <inheritdoc />
    public async Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetStartedAsync(
            connection,
            transaction: null,
            idempotencyKey,
            forUpdate: false,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string idempotencyKey,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select
                instance_id,
                definition_id,
                definition_version,
                definition_fingerprint,
                input_fingerprint,
                input_schema_digest, contract_digest
            from orcacore_start_idempotency
            where idempotency_key = @idempotency_key
            """,
            connection,
            transaction);
        if (forUpdate)
        {
            command.CommandText += " for update";
        }
        command.CommandText += ";";
        command.Parameters.AddWithValue("idempotency_key", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Option<StartedWorkflowIdempotencyRecord>.None;
        }

        return Option<StartedWorkflowIdempotencyRecord>.Some(new StartedWorkflowIdempotencyRecord(
            idempotencyKey,
            InstanceId.Parse(reader.GetGuid(0).ToString()),
            DefinitionId.Parse(reader.GetGuid(1).ToString()),
            new DefinitionVersion(reader.GetInt32(2)),
            reader.GetString(3),
            reader.GetString(4))
        {
            InputSchemaDigest = reader.IsDBNull(5) ? null : reader.GetString(5),
            ContractDigest = reader.IsDBNull(6) ? null : reader.GetString(6)
        });
    }

    private static async Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string startIdempotencyKey,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select definition_id,
                   definition_version,
                   workflow_input_content_type,
                   workflow_input_payload,
                   workflow_input_fingerprint,
                   state,
                   instance_id,
                   definition_fingerprint,
                   poison_code,
                   poison_detail,
                   workflow_input_schema_digest
            from orcacore_pending_start_intents
            where start_idempotency_key = @start_idempotency_key
            """,
            connection,
            transaction);
        if (forUpdate)
        {
            command.CommandText += " for update";
        }
        command.CommandText += ";";
        command.Parameters.AddWithValue("start_idempotency_key", startIdempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Option<InboxStartIntentRecord>.None;
        }

        return Option<InboxStartIntentRecord>.Some(new InboxStartIntentRecord(
            startIdempotencyKey,
            DefinitionId.Parse(reader.GetGuid(0).ToString()),
            new DefinitionVersion(reader.GetInt32(1)),
            reader.GetString(2),
            reader.GetFieldValue<byte[]>(3),
            reader.GetString(4),
            Enum.Parse<InboxStartIntentState>(reader.GetString(5)))
        {
            InstanceId = reader.IsDBNull(6) ? null : InstanceId.Parse(reader.GetGuid(6).ToString()),
            DefinitionFingerprint = reader.IsDBNull(7) ? null : reader.GetString(7),
            PoisonCode = reader.IsDBNull(8) ? null : reader.GetString(8),
            PoisonDetail = reader.IsDBNull(9) ? null : reader.GetString(9),
            WorkflowInputSchemaDigest = reader.IsDBNull(10) ? null : reader.GetString(10)
        });
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ClaimAsync(
            connection,
            new OutboxClaimRequest(maxCount, default, DefaultLeaseDuration),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        OutboxClaimRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ClaimAsync(connection, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        NpgsqlConnection connection,
        OutboxClaimRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.MaxCount);
        ThrowIfInvalidLease(request.LeaseDuration);

        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        // Different commits for the same instance can leave multiple continuation rows.
        // SKIP LOCKED protects one row, not the host-local admission of a protected step.
        // Serialize just the continuation claim transaction for this outbox. Under READ
        // COMMITTED the following statement sees the preceding worker's committed leases.
        // No lock spans execution, and expired claims remain recoverable.
        var continuationOnly = request.KindSelector?.Include is { Count: 1 } kinds &&
            kinds.Contains(OutboxKinds.Continue);
        if (continuationOnly)
        {
            await using var gate = new NpgsqlCommand(
                "select pg_advisory_xact_lock('orcacore_outbox'::regclass::oid::integer, hashtext(@kind));",
                connection, transaction);
            gate.Parameters.AddWithValue("kind", OutboxKinds.Continue);
            await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // DR-037: a kind selector partitions the outbox so disjoint pumps claim disjoint
        // record kinds; the ix_orcacore_outbox_kind index keeps the partitioned scan cheap.
        var kindPredicate = request.KindSelector switch
        {
            { Include: not null } => " and kind = any(@kinds)",
            { Exclude: not null } => " and kind <> all(@kinds)",
            _ => string.Empty
        };
        var eligible = $"""
            (state in (@pending, @retryable)
                or (state = @claimed and (claimed_until is null or claimed_until <= coalesce(@test_now, statement_timestamp())))){kindPredicate}
            """;
        // The continuation pump groups signals by instance. Give each available instance
        // a first turn before taking duplicates from a busy chain. Lock the base rows,
        // not the window query. Keep the live-claim exclusion and the record-count cap.
        var candidates = continuationOnly
            ? $"""
              select candidate.outbox_record_id
              from orcacore_outbox candidate
              join (
                  select outbox_record_id,
                         row_number() over (partition by instance_id order by outbox_record_id) as turn
                  from orcacore_outbox
                  where {eligible}
              ) ranked using (outbox_record_id)
              where {eligible} and not exists (
                  select 1 from orcacore_outbox active
                  where active.state = @claimed and active.kind = any(@kinds)
                    and active.claimed_until > coalesce(@test_now, statement_timestamp())
                    and active.instance_id = candidate.instance_id
              )
              order by ranked.turn, candidate.outbox_record_id
              for update of candidate skip locked
              """
            : $"""
              select outbox_record_id
              from orcacore_outbox
              where {eligible}
                and (kind <> 'dag-run-ready-v1' or recipient_host_id is null or recipient_host_id = @recipient_host_id)
              order by outbox_record_id
              for update skip locked
              """;
        await using var command = new NpgsqlCommand(
            $"""
            with locked as materialized (
                {candidates}
                limit @max_count
            ), sampled as materialized (
                select outbox_record_id, coalesce(@test_now, clock_timestamp()) as sampled_at from locked
            )
            update orcacore_outbox o set state = @claimed,
                dispatch_attempt = dispatch_attempt + 1,
                claimed_until = s.sampled_at + @duration
            from sampled s
            where o.outbox_record_id = s.outbox_record_id
              and (o.state <> @claimed or o.claimed_until is null or o.claimed_until <= s.sampled_at)
            returning o.outbox_record_id, kind, payload, dispatch_attempt, dag_run_owner, recipient_host_id, dag_run_subscription_id;
            """,
            connection,
            transaction);
        command.Parameters.Add("test_now", NpgsqlDbType.TimestampTz).Value = (object?)InstanceAuthorityClock.TestUtcNow?.Invoke() ?? DBNull.Value;
        command.Parameters.AddWithValue("claimed", OutboxRecordState.Claimed.ToString());
        command.Parameters.AddWithValue("pending", OutboxRecordState.Pending.ToString());
        command.Parameters.AddWithValue("retryable", OutboxRecordState.Retryable.ToString());
        command.Parameters.AddWithValue("duration", request.LeaseDuration);
        command.Parameters.AddWithValue("max_count", request.MaxCount);
        command.Parameters.Add(new NpgsqlParameter("recipient_host_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = request.RecipientHostId is { } recipient ? recipient : DBNull.Value });
        if (request.KindSelector is { } selector)
        {
            command.Parameters.AddWithValue(
                "kinds",
                (selector.Include ?? selector.Exclude!).ToArray());
        }

        var records = new List<OutboxWrite>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(new OutboxWrite(
                new OutboxRecordId(reader.GetGuid(0)),
                reader.GetString(1),
                reader.GetFieldValue<byte[]>(2))
            {
                DispatchAttempt = reader.GetInt32(3),
                DagRunOwner = reader.IsDBNull(4) ? null : reader.GetGuid(4),
                RecipientHostId = reader.IsDBNull(5) ? null : reader.GetGuid(5),
                DagRunSubscriptionId = reader.IsDBNull(6) ? null : reader.GetGuid(6)
            });
        }

        await reader.DisposeAsync().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return records;
    }

    /// <inheritdoc />
    public async Task<Option<OutboxRecordState>> GetStateAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select state
            from orcacore_outbox
            where outbox_record_id = @outbox_record_id;
            """,
            connection);
        command.Parameters.AddWithValue("outbox_record_id", outboxRecordId.Value);

        var state = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return state is null
            ? Option<OutboxRecordState>.None
            : Option<OutboxRecordState>.Some(Enum.Parse<OutboxRecordState>((string)state));
    }

    /// <inheritdoc />
    public async Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select state, poison_code, poison_detail
            from orcacore_outbox
            where outbox_record_id = @outbox_record_id;
            """,
            connection);
        command.Parameters.AddWithValue("outbox_record_id", outboxRecordId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Option<OutboxDispatchSnapshot>.None;
        }

        return Option<OutboxDispatchSnapshot>.Some(
            new OutboxDispatchSnapshot(Enum.Parse<OutboxRecordState>(reader.GetString(0)))
            {
                PoisonCode = reader.IsDBNull(1) ? null : reader.GetString(1),
                PoisonDetail = reader.IsDBNull(2) ? null : reader.GetString(2)
            });
    }

    /// <inheritdoc />
    public Task<bool> MarkAsync(OutboxRecordId outboxRecordId, int dispatchAttempt,
        OutboxRecordState state, CancellationToken cancellationToken) =>
        SettleOutboxAsync(outboxRecordId, dispatchAttempt, state, null, null, cancellationToken);

    /// <inheritdoc />
    public Task<bool> MarkPoisonedAsync(OutboxRecordId outboxRecordId, int dispatchAttempt,
        string code, string? detail, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return SettleOutboxAsync(outboxRecordId, dispatchAttempt, OutboxRecordState.Poisoned,
            code, detail, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ReleaseAsync(OutboxRecordId outboxRecordId, int dispatchAttempt,
        CancellationToken cancellationToken) =>
        SettleOutboxAsync(outboxRecordId, dispatchAttempt, OutboxRecordState.Retryable, null, null, cancellationToken);

    private async Task<bool> SettleOutboxAsync(OutboxRecordId id, int attempt, OutboxRecordState state,
        string? code, string? detail, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        // Sample after the row lock, including when another transaction made
        // this statement wait. An expired attempt cannot revive on clock rollback.
        await using var command = new NpgsqlCommand(
            """
            with locked as materialized (
                select outbox_record_id, claimed_until from orcacore_outbox
                where outbox_record_id = @id and state = @claimed
                  and dispatch_attempt = @attempt and @attempt > 0
                for update
            ), decision as materialized (
                select outbox_record_id, coalesce(claimed_until > coalesce(@test_now, clock_timestamp()), false) as live from locked
            )
            update orcacore_outbox o set
                state = case when d.live then @state else o.state end,
                claimed_until = case when d.live and @state = @claimed then o.claimed_until else null end,
                poison_code = case when d.live then @code else o.poison_code end,
                poison_detail = case when d.live then @detail else o.poison_detail end
            from decision d where o.outbox_record_id = d.outbox_record_id
            returning d.live;
            """, connection);
        command.Parameters.AddWithValue("id", id.Value);
        command.Parameters.AddWithValue("attempt", attempt);
        command.Parameters.AddWithValue("state", state.ToString());
        command.Parameters.Add("test_now", NpgsqlDbType.TimestampTz).Value = (object?)InstanceAuthorityClock.TestUtcNow?.Invoke() ?? DBNull.Value;
        command.Parameters.AddWithValue("claimed", OutboxRecordState.Claimed.ToString());
        command.Parameters.Add("code", NpgsqlDbType.Text).Value = (object?)code ?? DBNull.Value;
        command.Parameters.Add("detail", NpgsqlDbType.Text).Value = (object?)detail ?? DBNull.Value;
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
    }

    /// <inheritdoc />
    public Task ApplyAsync(IReadOnlyList<ProjectionWrite> operations, CancellationToken cancellationToken)
    {
        return projectionStore.ApplyAsync(operations, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Option<WorkflowProjectionSnapshot>> GetAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        projectionStore.GetAsync(instanceId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        projectionStore.FindActiveWaitsAsync(definitionId, eventName, correlationId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        EventContractVersion eventContractVersion,
        CorrelationId correlationId,
        CancellationToken cancellationToken) =>
        projectionStore.FindActiveWaitsAsync(
            definitionId,
            eventName,
            eventContractVersion,
            correlationId,
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(
        CancellationToken cancellationToken) =>
        projectionStore.ListLeaseRecoveryCandidatesAsync(cancellationToken);

    public InstanceAuthorityClock InstanceAuthorityClock { get; } = new();

    public Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(
        int maxCount, TimeSpan leaseDuration, CancellationToken token) =>
        timerScheduler.ClaimTimersAsync(maxCount, leaseDuration, token);

    public Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token) =>
        timerScheduler.SettleTimerAsync(claim, complete, token);

    public Task<WorkflowProviderMaintenanceResult> ArchiveForMaintenanceAsync(
        WorkflowProviderMaintenanceRequest request,
        CancellationToken cancellationToken)
    {
        return retentionStore.ArchiveForMaintenanceAsync(request, cancellationToken);
    }

    public Task<WorkflowProviderMaintenanceInspection> InspectForMaintenanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        return retentionStore.InspectForMaintenanceAsync(instanceId, cancellationToken);
    }

    public Task<WorkflowProviderMaintenanceResult> PurgeForMaintenanceAsync(
        WorkflowProviderMaintenanceRequest request,
        CancellationToken cancellationToken)
    {
        return retentionStore.PurgeForMaintenanceAsync(request, cancellationToken);
    }

    internal async Task<(bool Purged, string? Reason)> PurgeForRetentionAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var result = await PurgeForMaintenanceAsync(
            new WorkflowProviderMaintenanceRequest(instanceId, timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
        return result.Disposition == WorkflowProviderMaintenanceDisposition.Purged
            ? (true, null)
            : (false, result.Blocker switch
            {
                WorkflowProviderMaintenanceBlocker.ActiveInstance => "Instance is active.",
                WorkflowProviderMaintenanceBlocker.ClaimedOutboxDispatch =>
                    "Instance has claimed outbox records.",
                WorkflowProviderMaintenanceBlocker.PendingInboxDelivery =>
                    "Instance has pending inbox records.",
                WorkflowProviderMaintenanceBlocker.PendingOutboxDispatch =>
                    "Instance has pending outbox records.",
                WorkflowProviderMaintenanceBlocker.PoisonedOutboxDispatch =>
                    "Instance has poisoned outbox records.",
                _ => "Instance was not found."
            });
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return ownsDataSource
            ? dataSource.DisposeAsync()
            : ValueTask.CompletedTask;
    }

    private static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return NpgsqlDataSource.Create(connectionString);
    }

    private static PostgreSqlAppendContext CreateAppendContext(
        ProviderCommitBatch batch,
        StreamVersion newVersion)
    {
        return new PostgreSqlAppendContext(
            batch.StreamId,
            batch.ExpectedVersion,
            newVersion,
            batch.Events.Count,
            batch.InboxOperations.Count,
            batch.OutboxRecords.Count,
            batch.ProjectionOperations.Count,
            batch.TimerSchedules.Count);
    }

    private static async Task<StreamVersion> LoadActualVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        WorkflowStreamId streamId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select coalesce(max(version), 0)
            from orcacore_events
            where stream_id = @stream_id;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("stream_id", streamId.InstanceId.Value);

        var actual = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return new StreamVersion((long)(actual ?? 0L));
    }

    private static async Task RollbackQuietlyAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        try
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }
        catch (PostgresException)
        {
        }
    }

    private static async Task InsertEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowStreamId streamId,
        StreamVersion version,
        DurableWorkflowEvent workflowEvent,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into orcacore_events (
                stream_id,
                version,
                event_id,
                event_type,
                occurred_at,
                payload)
            values (
                @stream_id,
                @version,
                @event_id,
                @event_type,
                @occurred_at,
                @payload);
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("stream_id", streamId.InstanceId.Value);
        command.Parameters.AddWithValue("version", version.Value);
        command.Parameters.AddWithValue("event_id", workflowEvent.EventId.Value);
        command.Parameters.AddWithValue("event_type", WorkflowEventCodec.ToEventType(workflowEvent));
        command.Parameters.AddWithValue("occurred_at", workflowEvent.OccurredAt);
        command.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = WorkflowEventCodec.Serialize(workflowEvent);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertStreamHeadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowStreamId streamId,
        StreamVersion streamVersion,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into orcacore_stream_heads (instance_id, stream_version)
            values (@instance_id, @stream_version)
            on conflict (instance_id) do update set
                stream_version = excluded.stream_version;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("instance_id", streamId.InstanceId.Value);
        command.Parameters.AddWithValue("stream_version", streamVersion.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertCheckpointAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CheckpointWrite checkpoint,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into orcacore_checkpoints (
                instance_id,
                stream_version,
                content_type,
                payload,
                definition_id,
                definition_version,
                status,
                last_step_path,
                error_summary,
                outcome_name,
                continue_as_new_generation,
                runtime_state,
                parent_instance_id,
                root_instance_id)
            values (
                @instance_id,
                @stream_version,
                @content_type,
                @payload,
                @definition_id,
                @definition_version,
                @status,
                @last_step_path,
                @error_summary,
                @outcome_name,
                @continue_as_new_generation,
                @runtime_state,
                @parent_instance_id,
                @root_instance_id)
            on conflict (instance_id) do update set
                stream_version = excluded.stream_version,
                content_type = excluded.content_type,
                payload = excluded.payload,
                definition_id = excluded.definition_id,
                definition_version = excluded.definition_version,
                status = excluded.status,
                last_step_path = excluded.last_step_path,
                error_summary = excluded.error_summary,
                outcome_name = excluded.outcome_name,
                continue_as_new_generation = excluded.continue_as_new_generation,
                runtime_state = excluded.runtime_state,
                parent_instance_id = excluded.parent_instance_id,
                root_instance_id = excluded.root_instance_id;
            """,
            connection,
            transaction);

        command.Parameters.AddWithValue("instance_id", checkpoint.InstanceId.Value);
        command.Parameters.AddWithValue("stream_version", checkpoint.StreamVersion.Value);
        command.Parameters.AddWithValue("content_type", checkpoint.ContentType);
        command.Parameters.AddWithValue("payload", checkpoint.Payload);
        command.Parameters.AddWithValue("definition_id", (object?)checkpoint.DefinitionId?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("definition_version", (object?)checkpoint.DefinitionVersion?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("status", (object?)checkpoint.Status?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("last_step_path", (object?)checkpoint.LastStepPath ?? DBNull.Value);
        command.Parameters.AddWithValue("error_summary", (object?)checkpoint.ErrorSummary ?? DBNull.Value);
        command.Parameters.AddWithValue("outcome_name", (object?)checkpoint.OutcomeName ?? DBNull.Value);
        command.Parameters.AddWithValue("continue_as_new_generation", checkpoint.ContinueAsNewGeneration);
        command.Parameters.Add("parent_instance_id", NpgsqlDbType.Uuid).Value =
            (object?)checkpoint.ParentInstanceId?.Value ?? DBNull.Value;
        command.Parameters.Add("root_instance_id", NpgsqlDbType.Uuid).Value =
            (object?)checkpoint.RootInstanceId?.Value ?? DBNull.Value;
        command.Parameters.Add("runtime_state", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(
            checkpoint.RuntimeState,
            PostgreSqlJsonSerializerContext.Default.WorkflowRuntimeCheckpointState);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ExistingInboxIdentity?> GetInboxIdentityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EventId eventId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select instance_id, envelope_fingerprint
            from orcacore_inbox
            where event_id = @event_id;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("event_id", eventId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new ExistingInboxIdentity(
                reader.IsDBNull(0) ? null : InstanceId.Parse(reader.GetGuid(0).ToString()),
                reader.GetString(1))
            : null;
    }

    private static async Task<bool> TryApplyInboxOperationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        InstanceId instanceId,
        IEnumerable<InboxWrite> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            if (operation.TargetInstanceId is { } fanoutTarget)
            {
                await using var fanoutTransition = new NpgsqlCommand(
                    """
                    update orcacore_inbox_fanout_targets
                    set state = case
                        when state = @applied then state
                        else @state
                    end
                    where event_id = @event_id
                      and instance_id = @target_instance_id
                      and (@expected_state is null or state = @expected_state);
                    """,
                    connection,
                    transaction);
                fanoutTransition.Parameters.AddWithValue("event_id", operation.EventId.Value);
                fanoutTransition.Parameters.AddWithValue("target_instance_id", fanoutTarget.Value);
                fanoutTransition.Parameters.AddWithValue("state", operation.State.ToString());
                fanoutTransition.Parameters.AddWithValue("applied", InboxRecordState.Applied.ToString());
                fanoutTransition.Parameters.Add("expected_state", NpgsqlDbType.Text).Value =
                    (object?)operation.ExpectedState?.ToString() ?? DBNull.Value;
                if (await fanoutTransition.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                {
                    continue;
                }

                await using var fanoutExists = new NpgsqlCommand(
                    """
                    select exists (
                        select 1
                        from orcacore_inbox_fanout_targets
                        where event_id = @event_id
                          and instance_id = @target_instance_id);
                    """,
                    connection,
                    transaction);
                fanoutExists.Parameters.AddWithValue("event_id", operation.EventId.Value);
                fanoutExists.Parameters.AddWithValue("target_instance_id", fanoutTarget.Value);
                if ((bool)(await fanoutExists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false))
                {
                    if (operation.ExpectedState is not null)
                    {
                        return false;
                    }

                    throw new InvalidOperationException(
                        $"Fanout inbox transition '{operation.EventId}' for instance '{fanoutTarget}' " +
                        "no longer owns the expected state.");
                }
            }

            if (operation.EnvelopeFingerprint is null)
            {
                await using var update = new NpgsqlCommand(
                    """
                    update orcacore_inbox
                    set state = case
                        when state = @applied then state
                        else @state
                    end,
                        instance_id = coalesce(@target_instance_id, instance_id)
                    where event_id = @event_id
                      and route_kind is distinct from @definition_fanout_route_kind
                      and (instance_id = @instance_id or
                           (instance_id is null and @target_instance_id = @instance_id))
                      and (@expected_state is null or state = @expected_state);
                    """,
                    connection,
                    transaction);
                update.Parameters.AddWithValue("instance_id", instanceId.Value);
                update.Parameters.AddWithValue("event_id", operation.EventId.Value);
                update.Parameters.AddWithValue("state", operation.State.ToString());
                update.Parameters.AddWithValue("applied", InboxRecordState.Applied.ToString());
                update.Parameters.AddWithValue(
                    "definition_fanout_route_kind",
                    InboxRouteKinds.DefinitionFanout);
                update.Parameters.Add("target_instance_id", NpgsqlDbType.Uuid).Value =
                    (object?)operation.TargetInstanceId?.Value ?? DBNull.Value;
                update.Parameters.Add("expected_state", NpgsqlDbType.Text).Value =
                    (object?)operation.ExpectedState?.ToString() ?? DBNull.Value;
                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                {
                    if (operation.ExpectedState is not null)
                    {
                        // A stale state is retryable. An excluded fanout target or a different
                        // stream is an invalid identity even when the caller supplied a state.
                        await using var invalidIdentity = new NpgsqlCommand(
                            """
                            select exists (
                                select 1 from orcacore_inbox
                                where event_id = @event_id
                                  and (route_kind = @fanout or
                                       (instance_id is not null and instance_id <> @instance_id) or
                                       (instance_id is null and @target is distinct from @instance_id)));
                            """,
                            connection,
                            transaction);
                        invalidIdentity.Parameters.AddWithValue("event_id", operation.EventId.Value);
                        invalidIdentity.Parameters.AddWithValue("fanout", InboxRouteKinds.DefinitionFanout);
                        invalidIdentity.Parameters.AddWithValue("instance_id", instanceId.Value);
                        invalidIdentity.Parameters.Add("target", NpgsqlDbType.Uuid).Value =
                            (object?)operation.TargetInstanceId?.Value ?? DBNull.Value;
                        if (await invalidIdentity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is false)
                        {
                            return false;
                        }
                    }

                    throw new InvalidOperationException(
                        $"Inbox transition '{operation.EventId}' for instance '{instanceId}' " +
                        "has no accepted envelope record.");
                }

                continue;
            }

            await using (var transition = new NpgsqlCommand(
                """
                update orcacore_inbox
                set state = case
                    when state = @applied then state
                    else @state
                end,
                    instance_id = coalesce(@target_instance_id, instance_id)
                where event_id = @event_id
                  and route_kind is distinct from @definition_fanout_route_kind
                  and instance_id = @instance_id
                  and envelope_fingerprint = @envelope_fingerprint
                  and (@expected_state is null or state = @expected_state);
                """,
                connection,
                transaction))
            {
                transition.Parameters.AddWithValue("instance_id", instanceId.Value);
                transition.Parameters.AddWithValue("event_id", operation.EventId.Value);
                transition.Parameters.AddWithValue("envelope_fingerprint", operation.EnvelopeFingerprint);
                transition.Parameters.AddWithValue("state", operation.State.ToString());
                transition.Parameters.AddWithValue("applied", InboxRecordState.Applied.ToString());
                transition.Parameters.AddWithValue(
                    "definition_fanout_route_kind",
                    InboxRouteKinds.DefinitionFanout);
                transition.Parameters.Add("target_instance_id", NpgsqlDbType.Uuid).Value =
                    (object?)operation.TargetInstanceId?.Value ?? DBNull.Value;
                transition.Parameters.Add("expected_state", NpgsqlDbType.Text).Value =
                    (object?)operation.ExpectedState?.ToString() ?? DBNull.Value;
                if (await transition.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                {
                    continue;
                }
            }

            // A conditional transition must never fall through to initial acceptance.
            if (operation.ExpectedState is not null)
            {
                return false;
            }

            await using var command = new NpgsqlCommand(
                """
                insert into orcacore_inbox (
                    instance_id,
                    event_id,
                    envelope_fingerprint,
                    state,
                    event_name,
                    event_contract_version,
                    correlation_id,
                    causation_event_id,
                    occurred_at,
                    route_kind,
                    route_instance_id,
                    route_definition_id,
                    route_definition_version,
                    start_idempotency_key,
                    workflow_input_content_type,
                    workflow_input_payload,
                    workflow_input_schema_digest,
                    payload_schema_digest,
                    payload_content_type,
                    payload)
                values (
                    @instance_id,
                    @event_id,
                    @envelope_fingerprint,
                    @state,
                    @event_name,
                    @event_contract_version,
                    @correlation_id,
                    @causation_event_id,
                    @occurred_at,
                    @route_kind,
                    @route_instance_id,
                    @route_definition_id,
                    @route_definition_version,
                    @start_idempotency_key,
                    @workflow_input_content_type,
                    @workflow_input_payload,
                    @workflow_input_schema_digest,
                    @payload_schema_digest,
                    @payload_content_type,
                    @payload);
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("instance_id", instanceId.Value);
            command.Parameters.AddWithValue("event_id", operation.EventId.Value);
            command.Parameters.AddWithValue("envelope_fingerprint", operation.EnvelopeFingerprint);
            command.Parameters.AddWithValue("state", operation.State.ToString());
            AddEnvelopeParameters(command, operation.Envelope);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static void AddEnvelopeParameters(NpgsqlCommand command, DurableEventEnvelope? envelope)
    {
        command.Parameters.Add("event_name", NpgsqlDbType.Text).Value =
            (object?)envelope?.EventName ?? DBNull.Value;
        command.Parameters.Add("event_contract_version", NpgsqlDbType.Integer).Value =
            (object?)envelope?.EventContractVersion ?? DBNull.Value;
        command.Parameters.Add("correlation_id", NpgsqlDbType.Text).Value =
            (object?)envelope?.CorrelationId.Value ?? DBNull.Value;
        command.Parameters.Add("causation_event_id", NpgsqlDbType.Text).Value =
            (object?)envelope?.CausationEventId?.Value ?? DBNull.Value;
        command.Parameters.Add("occurred_at", NpgsqlDbType.TimestampTz).Value =
            (object?)envelope?.OccurredAt ?? DBNull.Value;
        command.Parameters.Add("route_kind", NpgsqlDbType.Text).Value =
            (object?)envelope?.Route.Kind ?? DBNull.Value;
        command.Parameters.Add("route_instance_id", NpgsqlDbType.Uuid).Value =
            (object?)envelope?.Route.InstanceId?.Value ?? DBNull.Value;
        command.Parameters.Add("route_definition_id", NpgsqlDbType.Uuid).Value =
            (object?)envelope?.Route.DefinitionId?.Value ?? DBNull.Value;
        command.Parameters.Add("route_definition_version", NpgsqlDbType.Integer).Value =
            (object?)envelope?.Route.DefinitionVersion?.Value ?? DBNull.Value;
        command.Parameters.Add("start_idempotency_key", NpgsqlDbType.Text).Value =
            (object?)envelope?.Route.StartIdempotencyKey ?? DBNull.Value;
        command.Parameters.Add("payload_schema_digest", NpgsqlDbType.Text).Value =
            (object?)envelope?.PayloadSchemaDigest ?? DBNull.Value;
        command.Parameters.Add("workflow_input_schema_digest", NpgsqlDbType.Text).Value =
            (object?)envelope?.Route.WorkflowInputSchemaDigest ?? DBNull.Value;
        command.Parameters.Add("workflow_input_content_type", NpgsqlDbType.Text).Value =
            (object?)envelope?.Route.WorkflowInputContentType ?? DBNull.Value;
        command.Parameters.Add("workflow_input_payload", NpgsqlDbType.Bytea).Value =
            (object?)envelope?.Route.WorkflowInputPayload ?? DBNull.Value;
        command.Parameters.Add("payload_content_type", NpgsqlDbType.Text).Value =
            (object?)envelope?.PayloadContentType ?? DBNull.Value;
        command.Parameters.Add("payload", NpgsqlDbType.Bytea).Value = (object?)envelope?.Payload ?? DBNull.Value;
    }

    private static InboxAcceptanceCommitResult ClassifyInboxAcceptance(
        InboxRecord existing,
        string fingerprint) =>
        new(
            string.Equals(existing.EnvelopeFingerprint, fingerprint, StringComparison.Ordinal)
                ? InboxAcceptanceCommitDisposition.Duplicate
                : InboxAcceptanceCommitDisposition.Conflict,
            existing);

    private static void ValidateStartOrDeliverRoute(InboxStartOrDeliverAcceptance request)
    {
        var route = request.Acceptance.Envelope.Route;
        if (!string.Equals(route.Kind, InboxRouteKinds.StartOrDeliver, StringComparison.Ordinal) ||
            !Equals(route.DefinitionId, request.DefinitionId) ||
            !Equals(route.DefinitionVersion, request.DefinitionVersion) ||
            !string.Equals(route.StartIdempotencyKey, request.StartIdempotencyKey, StringComparison.Ordinal) ||
            !string.Equals(route.WorkflowInputContentType, request.WorkflowInputContentType, StringComparison.Ordinal) ||
            route.WorkflowInputPayload is null ||
            !route.WorkflowInputPayload.AsSpan().SequenceEqual(request.WorkflowInputPayload))
        {
            throw new ArgumentException(
                "Start-or-deliver acceptance must match the normalized envelope route.",
                nameof(request));
        }
    }

    private static InboxStartBindingConflict? CreateStartConflict(
        Option<StartedWorkflowIdempotencyRecord> started,
        Option<InboxStartIntentRecord> intent,
        InboxStartOrDeliverAcceptance request)
    {
        if (started.HasValue &&
            (!started.Value.DefinitionId.Equals(request.DefinitionId) ||
             !started.Value.DefinitionVersion.Equals(request.DefinitionVersion) ||
             started.Value.InputSchemaDigest != request.Acceptance.Envelope.Route.WorkflowInputSchemaDigest ||
             !string.Equals(
                 started.Value.InputFingerprint,
                 request.WorkflowInputFingerprint,
                 StringComparison.Ordinal)))
        {
            return new InboxStartBindingConflict(
                started.Value.DefinitionId,
                started.Value.DefinitionVersion,
                started.Value.DefinitionFingerprint,
                started.Value.InputFingerprint,
                request.DefinitionId,
                request.DefinitionVersion,
                request.WorkflowInputFingerprint);
        }

        if (intent.HasValue &&
            (intent.Value.State == InboxStartIntentState.Poisoned ||
             !intent.Value.DefinitionId.Equals(request.DefinitionId) ||
             !intent.Value.DefinitionVersion.Equals(request.DefinitionVersion) ||
             intent.Value.WorkflowInputSchemaDigest != request.Acceptance.Envelope.Route.WorkflowInputSchemaDigest ||
             !string.Equals(
                 intent.Value.WorkflowInputFingerprint,
                 request.WorkflowInputFingerprint,
                 StringComparison.Ordinal)))
        {
            return new InboxStartBindingConflict(
                intent.Value.DefinitionId,
                intent.Value.DefinitionVersion,
                intent.Value.DefinitionFingerprint,
                intent.Value.WorkflowInputFingerprint,
                request.DefinitionId,
                request.DefinitionVersion,
                request.WorkflowInputFingerprint);
        }

        return null;
    }

    private static async Task InsertStartIntentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        InboxStartOrDeliverAcceptance request,
        StartedWorkflowIdempotencyRecord? started,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into orcacore_pending_start_intents (
                start_idempotency_key,
                definition_id,
                definition_version,
                workflow_input_content_type,
                workflow_input_payload,
                workflow_input_fingerprint,
                workflow_input_schema_digest,
                state,
                instance_id,
                definition_fingerprint)
            values (
                @start_idempotency_key,
                @definition_id,
                @definition_version,
                @workflow_input_content_type,
                @workflow_input_payload,
                @workflow_input_fingerprint,
                @workflow_input_schema_digest,
                @state,
                @instance_id,
                @definition_fingerprint);
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("start_idempotency_key", request.StartIdempotencyKey);
        command.Parameters.AddWithValue("definition_id", request.DefinitionId.Value);
        command.Parameters.AddWithValue("definition_version", request.DefinitionVersion.Value);
        command.Parameters.AddWithValue("workflow_input_content_type", request.WorkflowInputContentType);
        command.Parameters.AddWithValue("workflow_input_payload", request.WorkflowInputPayload);
        command.Parameters.AddWithValue("workflow_input_fingerprint", request.WorkflowInputFingerprint);
        command.Parameters.Add("workflow_input_schema_digest", NpgsqlDbType.Text).Value =
            (object?)request.Acceptance.Envelope.Route.WorkflowInputSchemaDigest ?? DBNull.Value;
        command.Parameters.AddWithValue(
            "state",
            (started is null ? InboxStartIntentState.Pending : InboxStartIntentState.Materialized).ToString());
        command.Parameters.Add("instance_id", NpgsqlDbType.Uuid).Value =
            started is null ? DBNull.Value : started.InstanceId.Value;
        command.Parameters.Add("definition_fingerprint", NpgsqlDbType.Text).Value =
            (object?)started?.DefinitionFingerprint ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MarkStartIntentMaterializedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StartedWorkflowIdempotencyRecord started,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            update orcacore_pending_start_intents
            set state = @state,
                instance_id = @instance_id,
                definition_fingerprint = @definition_fingerprint
            where start_idempotency_key = @start_idempotency_key
              and state = @pending;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("state", InboxStartIntentState.Materialized.ToString());
        command.Parameters.AddWithValue("instance_id", started.InstanceId.Value);
        command.Parameters.AddWithValue("definition_fingerprint", started.DefinitionFingerprint);
        command.Parameters.AddWithValue("start_idempotency_key", started.IdempotencyKey);
        command.Parameters.AddWithValue("pending", InboxStartIntentState.Pending.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MaterializePendingStartsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<StartIdempotencyWrite> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            var started = new StartedWorkflowIdempotencyRecord(
                operation.IdempotencyKey,
                operation.InstanceId,
                operation.DefinitionId,
                operation.DefinitionVersion,
                operation.DefinitionFingerprint,
                operation.InputFingerprint)
            {
                InputSchemaDigest = operation.InputSchemaDigest,
                ContractDigest = operation.ContractDigest
            };
            await MarkStartIntentMaterializedAsync(
                connection,
                transaction,
                started,
                cancellationToken).ConfigureAwait(false);

            await AttachPendingStartEventsAsync(
                connection,
                transaction,
                started,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RepairCommittedStartOrDeliverAsync(
        InboxStartOrDeliverAcceptance request,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        await LockStartIdempotencyKeyAsync(
            connection,
            transaction,
            request.StartIdempotencyKey,
            cancellationToken).ConfigureAwait(false);
        var started = await GetStartedAsync(
            connection,
            transaction,
            request.StartIdempotencyKey,
            forUpdate: true,
            cancellationToken).ConfigureAwait(false);
        if (!started.HasValue)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var intent = await GetStartIntentAsync(
            connection,
            transaction,
            request.StartIdempotencyKey,
            forUpdate: true,
            cancellationToken).ConfigureAwait(false);
        if (!intent.HasValue ||
            intent.Value.State != InboxStartIntentState.Pending ||
            CreateStartConflict(started, intent, request) is not null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await MarkStartIntentMaterializedAsync(
            connection,
            transaction,
            started.Value,
            cancellationToken).ConfigureAwait(false);
        await AttachPendingStartEventsAsync(
            connection,
            transaction,
            started.Value,
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task LockStartIdempotencyKeysAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<string> startIdempotencyKeys,
        CancellationToken cancellationToken)
    {
        foreach (var key in startIdempotencyKeys
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(key => key, StringComparer.Ordinal))
        {
            await LockStartIdempotencyKeyAsync(connection, transaction, key, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task LockStartIdempotencyKeyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string startIdempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "select pg_advisory_xact_lock(hashtextextended(@start_idempotency_key, @hash_seed));",
            connection,
            transaction);
        command.Parameters.AddWithValue("start_idempotency_key", startIdempotencyKey);
        command.Parameters.AddWithValue(
            "hash_seed",
            NpgsqlDbType.Bigint,
            StartIdempotencyAdvisoryLockHashSeed);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AttachPendingStartEventsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StartedWorkflowIdempotencyRecord started,
        CancellationToken cancellationToken)
    {
        var pendingEvents = new List<(EventId EventId, string EventName, int Version, CorrelationId CorrelationId)>();
        await using (var load = new NpgsqlCommand(
            """
            select event_id, event_name, event_contract_version, correlation_id
            from orcacore_inbox
            where start_idempotency_key = @start_idempotency_key
              and route_kind = @start_or_deliver_route_kind
              and state = @state
              and instance_id is null
            order by acceptance_sequence, event_id
            for update;
            """,
            connection,
            transaction))
        {
            load.Parameters.AddWithValue("start_idempotency_key", started.IdempotencyKey);
            load.Parameters.AddWithValue(
                "start_or_deliver_route_kind",
                InboxRouteKinds.StartOrDeliver);
            load.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
            await using var reader = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                pendingEvents.Add((
                    EventId.Create(reader.GetString(0)),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    CorrelationId.Create(reader.GetString(3))));
            }
        }

        foreach (var pending in pendingEvents)
        {
            var route = InboxRouteKey.Direct(
                started.InstanceId,
                EventName.Create(pending.EventName),
                new EventContractVersion(pending.Version),
                pending.CorrelationId);
            var revision = await LockInboxRouteAsync(
                connection,
                transaction,
                route,
                cancellationToken).ConfigureAwait(false);
            await using var attach = new NpgsqlCommand(
                """
                update orcacore_inbox
                set instance_id = @instance_id,
                    route_key = @route_key
                where event_id = @event_id
                  and state = @state
                  and instance_id is null;
                """,
                connection,
                transaction);
            attach.Parameters.AddWithValue("instance_id", started.InstanceId.Value);
            attach.Parameters.AddWithValue("route_key", InboxRouteStorageKey(route));
            attach.Parameters.AddWithValue("event_id", pending.EventId.Value);
            attach.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
            if (await attach.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 0)
            {
                await SetInboxRouteRevisionAsync(
                    connection,
                    transaction,
                    route,
                    revision + 1,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<InstanceId>> LoadDefinitionFanoutTargetIdsAsync(
        EventId eventId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select instance_id
            from orcacore_inbox_fanout_targets
            where event_id = @event_id
            order by instance_id;
            """,
            connection);
        command.Parameters.AddWithValue("event_id", eventId.Value);
        var result = new List<InstanceId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(InstanceId.Parse(reader.GetGuid(0).ToString()));
        }

        return result;
    }

    private static InboxRouteKey CreateInboxRoute(
        DurableEventEnvelope envelope,
        InstanceId? persistedInstanceId = null) =>
        envelope.Route.Kind switch
        {
            InboxRouteKinds.Direct => InboxRouteKey.Direct(
                envelope.Route.InstanceId ?? throw new InvalidOperationException("A direct inbox route requires an instance."),
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            InboxRouteKinds.Correlation => InboxRouteKey.Correlation(
                envelope.Route.DefinitionId ?? throw new InvalidOperationException("A correlation inbox route requires a definition."),
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            InboxRouteKinds.StartOrDeliver when persistedInstanceId is not null => InboxRouteKey.Direct(
                persistedInstanceId,
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            _ => throw new NotSupportedException(
                $"Inbox buffering for route '{envelope.Route.Kind}' is owned by a later Section 7B task.")
        };

    private static string InboxRouteStorageKey(InboxRouteKey route)
    {
        static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        return route.Kind == InboxRouteKinds.Direct
            ? $"{DirectRouteStoragePrefix}{route.InstanceId!.Value:D}|{route.EventContractVersion.Value}|" +
              $"{Encode(route.EventName.Value)}|{Encode(route.CorrelationId.Value)}"
            : route.Kind == InboxRouteKinds.Correlation
                ? $"{CorrelationRouteStoragePrefix}{route.DefinitionId!.Value:D}|" +
                  $"{route.EventContractVersion.Value}|" +
                  $"{Encode(route.EventName.Value)}|{Encode(route.CorrelationId.Value)}"
                : $"{DefinitionFanoutTargetRouteStoragePrefix}{route.InstanceId!.Value:D}|" +
                  $"{route.DefinitionId!.Value:D}|" +
                  $"{route.EventContractVersion.Value}|{Encode(route.EventName.Value)}|" +
                  Encode(route.CorrelationId.Value);
    }

    private static string InboxTargetStorageKey(InstanceId instanceId) =>
        $"{DirectTargetStoragePrefix}{instanceId.Value:D}";

    private static Task<long> LockInboxRouteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        InboxRouteKey route,
        CancellationToken cancellationToken)
        => LockInboxStorageKeyAsync(connection, transaction, InboxRouteStorageKey(route), cancellationToken);

    private static async Task<long> LockInboxStorageKeyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string storageKey,
        CancellationToken cancellationToken)
    {
        await using (var insert = new NpgsqlCommand(
            "insert into orcacore_inbox_routes (route_key, revision) values (@route_key, 0) on conflict do nothing;",
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("route_key", storageKey);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var select = new NpgsqlCommand(
            "select revision from orcacore_inbox_routes where route_key = @route_key for update;",
            connection,
            transaction);
        select.Parameters.AddWithValue("route_key", storageKey);
        return (long)(await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The inbox route revision was not materialized."));
    }

    private static Task SetInboxRouteRevisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        InboxRouteKey route,
        long revision,
        CancellationToken cancellationToken)
        => SetInboxStorageRevisionAsync(
            connection,
            transaction,
            InboxRouteStorageKey(route),
            revision,
            cancellationToken);

    private static async Task SetInboxStorageRevisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string storageKey,
        long revision,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "update orcacore_inbox_routes set revision = @revision where route_key = @route_key;",
            connection,
            transaction);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("route_key", storageKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<global::OrcaCore.WorkflowInstanceStatus?> LoadInboxTargetStatusAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "select status from orcacore_instance_projections where instance_id = @instance_id;",
            connection,
            transaction);
        command.Parameters.AddWithValue("instance_id", instanceId.Value);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return value is null
            ? null
            : Enum.Parse<global::OrcaCore.WorkflowInstanceStatus>(value, ignoreCase: false);
    }

    private static bool IsTerminal(global::OrcaCore.WorkflowInstanceStatus status) =>
        status is global::OrcaCore.WorkflowInstanceStatus.Completed or
            global::OrcaCore.WorkflowInstanceStatus.Failed or
            global::OrcaCore.WorkflowInstanceStatus.TimedOut or
            global::OrcaCore.WorkflowInstanceStatus.Cancelled or
            global::OrcaCore.WorkflowInstanceStatus.Terminated;

    private static async Task AdvanceInboxRoutesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<InboxRouteMutation> mutations,
        CancellationToken cancellationToken)
    {
        foreach (var mutation in mutations)
        {
            await SetInboxRouteRevisionAsync(
                connection,
                transaction,
                mutation.Route,
                mutation.ExpectedRevision + 1,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyInboxTargetPoisonOperationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<InboxTargetPoisonWrite> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            await using var command = new NpgsqlCommand(
                """
                update orcacore_inbox
                set state = @poisoned,
                    poison_code = @poison_code,
                    poison_detail = @poison_detail
                where state = @received
                  and route_kind = @direct_route_kind
                  and route_instance_id = @instance_id;
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("poisoned", InboxRecordState.Poisoned.ToString());
            command.Parameters.AddWithValue("received", InboxRecordState.Received.ToString());
            command.Parameters.AddWithValue("direct_route_kind", InboxRouteKinds.Direct);
            command.Parameters.AddWithValue("poison_code", operation.Code);
            command.Parameters.Add("poison_detail", NpgsqlDbType.Text).Value =
                (object?)operation.Detail ?? DBNull.Value;
            command.Parameters.AddWithValue("instance_id", operation.InstanceId.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record ExistingInboxIdentity(
        InstanceId? InstanceId,
        string EnvelopeFingerprint);

    private static async Task ApplyStartIdempotencyOperationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<StartIdempotencyWrite> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            await using var command = new NpgsqlCommand(
                """
                insert into orcacore_start_idempotency (
                    idempotency_key,
                    instance_id,
                    definition_id,
                    definition_version,
                    definition_fingerprint,
                    input_fingerprint,
                    input_schema_digest, contract_digest)
                values (
                    @idempotency_key,
                    @instance_id,
                    @definition_id,
                    @definition_version,
                    @definition_fingerprint,
                    @input_fingerprint,
                    @input_schema_digest, @contract_digest);
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("idempotency_key", operation.IdempotencyKey);
            command.Parameters.AddWithValue("instance_id", operation.InstanceId.Value);
            command.Parameters.AddWithValue("definition_id", operation.DefinitionId.Value);
            command.Parameters.AddWithValue("definition_version", operation.DefinitionVersion.Value);
            command.Parameters.AddWithValue("definition_fingerprint", operation.DefinitionFingerprint);
            command.Parameters.AddWithValue("input_fingerprint", operation.InputFingerprint);
            command.Parameters.Add("input_schema_digest", NpgsqlDbType.Text).Value =
                (object?)operation.InputSchemaDigest ?? DBNull.Value;
            command.Parameters.Add("contract_digest", NpgsqlDbType.Text).Value =
                (object?)operation.ContractDigest ?? DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task InsertOutboxRecordsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        InstanceId instanceId,
        IEnumerable<OutboxWrite> records,
        CancellationToken cancellationToken)
    {
        foreach (var record in records)
        {
            await using var command = new NpgsqlCommand(
                """
                insert into orcacore_outbox (
                    outbox_record_id,
                    instance_id,
                    kind,
                    payload,
                    state,
                    dag_run_owner,
                    recipient_host_id,
                    dag_run_subscription_id)
                values (
                    @outbox_record_id,
                    @instance_id,
                    @kind,
                    @payload,
                    @state,
                    @dag_run_owner,
                    @recipient_host_id,
                    @dag_run_subscription_id);
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("outbox_record_id", record.OutboxRecordId.Value);
            command.Parameters.AddWithValue("instance_id", instanceId.Value);
            command.Parameters.AddWithValue("kind", record.Kind);
            command.Parameters.AddWithValue("payload", record.Payload);
            command.Parameters.AddWithValue("state", OutboxRecordState.Pending.ToString());
            command.Parameters.Add(new NpgsqlParameter("dag_run_owner", NpgsqlTypes.NpgsqlDbType.Uuid)
                { Value = record.DagRunOwner is { } owner ? owner : DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("recipient_host_id", NpgsqlTypes.NpgsqlDbType.Uuid)
                { Value = record.RecipientHostId is { } recipient ? recipient : DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("dag_run_subscription_id", NpgsqlTypes.NpgsqlDbType.Uuid)
                { Value = record.DagRunSubscriptionId is { } subscription ? subscription : DBNull.Value });

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ThrowIfInvalidLease(TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), leaseDuration, "Lease duration must be positive.");
        }
    }

}
