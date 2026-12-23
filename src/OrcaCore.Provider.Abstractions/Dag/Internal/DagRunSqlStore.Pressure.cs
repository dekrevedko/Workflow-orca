using System.Data;
using System.Data.Common;
using System.Globalization;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed partial class DagRunSqlStore
{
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
        if (sqlServer)
            await PinSqlServerAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        // Only write changed flags. Keep both setting and clearing a flag atomic
        // with the eligibility check, including a concurrent run transition.
        var flag = $"case when {InactivePredicate} then {(sqlServer ? "1" : "true")} else {(sqlServer ? "0" : "false")} end";
        await ExecuteAsync(connection, transaction,
            $"update {Table("dag_runs")} set is_stuck={flag} where is_stuck <> ({flag})",
            cancellationToken, ("cutoff", request.ObservedAt.Subtract(request.StuckThreshold))).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
