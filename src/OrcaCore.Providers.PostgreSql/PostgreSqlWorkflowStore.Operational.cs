using System.Data;
using Npgsql;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore
{
    internal const string OperatorStatisticsPressureSql =
        """
        select
            (select count(*) from orcacore_instance_projections
                where status = any(@active_statuses)) as active_instances,
            (select count(*) from orcacore_active_wait_projections) as active_waits,
            storage.stream_events,
            storage.checkpoints,
            storage.checkpoint_lag,
            (select count(*) from orcacore_outbox where kind = @continue_kind and state = @pending)
                as continuation_pending,
            (select count(*) from orcacore_outbox where kind = @continue_kind and state = @retryable)
                as continuation_retryable,
            (select count(*) from orcacore_outbox where kind = @continue_kind and state = @claimed)
                as continuation_claimed,
            (select count(*) from orcacore_outbox where kind = @continue_kind and state = @poisoned)
                as continuation_poisoned,
            (select count(*) from orcacore_outbox where kind <> @continue_kind and kind not in ('dag-child-start-v1','dag-child-join-v1','dag-child-cancel-v1','dag-run-ready-v1') and state = @pending)
                as external_pending,
            (select count(*) from orcacore_outbox where kind <> @continue_kind and kind not in ('dag-child-start-v1','dag-child-join-v1','dag-child-cancel-v1','dag-run-ready-v1') and state = @retryable)
                as external_retryable,
            (select count(*) from orcacore_outbox where kind <> @continue_kind and kind not in ('dag-child-start-v1','dag-child-join-v1','dag-child-cancel-v1','dag-run-ready-v1') and state = @claimed)
                as external_claimed,
            (select count(*) from orcacore_outbox where kind <> @continue_kind and kind not in ('dag-child-start-v1','dag-child-join-v1','dag-child-cancel-v1','dag-run-ready-v1') and state = @poisoned)
                as external_poisoned
        from (
            select
                coalesce(sum(head.stream_version), 0)::bigint as stream_events,
                (select count(*) from orcacore_checkpoints)::bigint as checkpoints,
                coalesce(max(
                    head.stream_version - coalesce(checkpoint.stream_version, 0)), 0)::bigint
                    as checkpoint_lag
            from orcacore_stream_heads head
            left join orcacore_checkpoints checkpoint on checkpoint.instance_id = head.instance_id
        ) storage;
        """;

    public async Task RefreshStuckStateAsync(
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        await MarkStuckInstancesAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        await DagStore.RefreshStuckAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public Task<WorkflowOperatorStatistics> GetOperatorStatisticsAsync(CancellationToken cancellationToken) =>
        ReadStatisticsAsync(null, cancellationToken);

    Task<WorkflowOperatorStatistics> IHostedOperatorStatistics.ObserveAsync(
        WorkflowOperatorStatisticsRequest request, CancellationToken cancellationToken) =>
        ReadStatisticsAsync(request, cancellationToken);

    private async Task<WorkflowOperatorStatistics> ReadStatisticsAsync(
        WorkflowOperatorStatisticsRequest? observation, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            .ConfigureAwait(false);

        var groups = new List<WorkflowOperatorStatisticsGroup>();
        await using (var groupCommand = new NpgsqlCommand(
            """
            select definition_id, definition_version, status, count(*)
            from orcacore_instance_projections
            group by definition_id, definition_version, status
            order by definition_id, definition_version, status;
            """,
            connection,
            transaction))
        await using (var reader = await groupCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                groups.Add(new WorkflowOperatorStatisticsGroup(
                    global::OrcaCore.DefinitionId.Parse(reader.GetGuid(0).ToString()),
                    new global::OrcaCore.DefinitionVersion(reader.GetInt32(1)),
                    Enum.Parse<global::OrcaCore.WorkflowInstanceStatus>(reader.GetString(2)),
                    reader.GetInt64(3)));
            }
        }

        var stuckGroups = new List<WorkflowOperatorStuckGroup>();
        var predicate = observation is null ? "is_stuck" : InactivePredicate;
        await using (var stuckCommand = new NpgsqlCommand(
            $"""
            select definition_id, count(*)
            from orcacore_instance_projections
            where {predicate}
            group by definition_id
            order by definition_id;
            """,
            connection,
            transaction))
        {
            if (observation is not null) BindInactivity(stuckCommand, observation);
            await using var reader = await stuckCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stuckGroups.Add(new WorkflowOperatorStuckGroup(
                    global::OrcaCore.DefinitionId.Parse(reader.GetGuid(0).ToString()),
                    reader.GetInt64(1)));
            }
        }

        var activeWaitGroups = new List<WorkflowOperatorActiveWaitGroup>();
        await using (var waitsCommand = new NpgsqlCommand(
            """
            select summary.definition_id, wait.event_name, count(*)
            from orcacore_active_wait_projections wait
            join orcacore_instance_projections summary on summary.instance_id = wait.instance_id
            group by summary.definition_id, wait.event_name
            order by summary.definition_id, wait.event_name;
            """,
            connection,
            transaction))
        await using (var reader = await waitsCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                activeWaitGroups.Add(new WorkflowOperatorActiveWaitGroup(
                    global::OrcaCore.DefinitionId.Parse(reader.GetGuid(0).ToString()),
                    global::OrcaCore.EventName.Create(reader.GetString(1)),
                    reader.GetInt64(2)));
            }
        }

        await using var pressureCommand = new NpgsqlCommand(
            OperatorStatisticsPressureSql,
            connection,
            transaction);
        pressureCommand.Parameters.AddWithValue(
            "active_statuses",
            new[]
            {
                global::OrcaCore.WorkflowInstanceStatus.Pending.ToString(),
                global::OrcaCore.WorkflowInstanceStatus.Running.ToString(),
                global::OrcaCore.WorkflowInstanceStatus.Waiting.ToString(),
                global::OrcaCore.WorkflowInstanceStatus.CancellationRequested.ToString()
            });
        pressureCommand.Parameters.AddWithValue("continue_kind", OutboxKinds.Continue);
        pressureCommand.Parameters.AddWithValue("pending", OutboxRecordState.Pending.ToString());
        pressureCommand.Parameters.AddWithValue("retryable", OutboxRecordState.Retryable.ToString());
        pressureCommand.Parameters.AddWithValue("claimed", OutboxRecordState.Claimed.ToString());
        pressureCommand.Parameters.AddWithValue("poisoned", OutboxRecordState.Poisoned.ToString());

        await using var pressureReader = await pressureCommand
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!await pressureReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The PostgreSQL operational projection query returned no row.");
        }

        var pressure = new WorkflowOperationalPressure
        {
            ActiveInstanceCount = pressureReader.GetInt64(0),
            StuckInstanceCount = stuckGroups.Sum(group => group.Count),
            ActiveWaitCount = pressureReader.GetInt64(1),
            StreamEventCount = pressureReader.GetInt64(2),
            CheckpointCount = pressureReader.GetInt64(3),
            CheckpointLag = pressureReader.GetInt64(4),
            ContinuationPendingCount = pressureReader.GetInt64(5),
            ContinuationRetryableCount = pressureReader.GetInt64(6),
            ContinuationClaimedCount = pressureReader.GetInt64(7),
            ContinuationPoisonedCount = pressureReader.GetInt64(8),
            ExternalOutboxPendingCount = pressureReader.GetInt64(9),
            ExternalOutboxRetryableCount = pressureReader.GetInt64(10),
            ExternalOutboxClaimedCount = pressureReader.GetInt64(11),
            ExternalOutboxPoisonedCount = pressureReader.GetInt64(12)
        };
        await pressureReader.DisposeAsync().ConfigureAwait(false);
        pressure = await DagStore.ReadPressureAsync(connection, transaction, pressure, cancellationToken, observation).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new WorkflowOperatorStatistics
        {
            ProviderName = OrcaCoreDiagnostics.PostgreSqlProviderName,
            Groups = groups,
            StuckGroups = stuckGroups,
            ActiveWaitGroups = activeWaitGroups,
            Pressure = pressure
        };
    }

    private const string InactivePredicate =
        "status = any(@stuck_candidate_statuses) and coalesce(last_active_at, updated_at) <= @cutoff";

    private static void BindInactivity(NpgsqlCommand command, WorkflowOperatorStatisticsRequest request)
    {
        command.Parameters.AddWithValue(
            "stuck_candidate_statuses",
            new[]
            {
                global::OrcaCore.WorkflowInstanceStatus.Pending.ToString(),
                global::OrcaCore.WorkflowInstanceStatus.Running.ToString(),
                global::OrcaCore.WorkflowInstanceStatus.CancellationRequested.ToString()
            });
        command.Parameters.AddWithValue("cutoff", request.ObservedAt.Subtract(request.StuckThreshold));
    }

    private static async Task MarkStuckInstancesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            update orcacore_instance_projections
            set
                is_stuck = true,
                stuck_detected_at = coalesce(stuck_detected_at, @observed_at)
            where {InactivePredicate}
              and not is_stuck;
            """,
            connection,
            transaction);
        BindInactivity(command, request);
        command.Parameters.AddWithValue("observed_at", request.ObservedAt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
