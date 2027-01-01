using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using Microsoft.Data.SqlClient;
using System.Data.Common;
using System.Text.Json;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore
{
    internal DagTransactionClock DagTransactionClock { get; } = new();

    private async Task<Result<AppendEventsResult>> AppendWorkflowAsync(ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        var original = batch;
        WorkflowCatalogKey? waitKey = null;
        InstanceAuthority? authority = null;
        DateTimeOffset observed = default;
        var admitted = false;
        RelationalInstanceAuthority.OrdinaryLocks? ordinary = null;
        CancellationToken writeToken = default;
        try
        {
            var outcome = await ChangeAsync(
                engine =>
                {
                    engine.ClaimTime = observed;
                    return admitted ? engine.AppendAsync(batch, cancellationToken) : Task.FromResult(InstanceAuthority.Conflict());
                },
                cancellationToken,
                async (connection, transaction) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "select 1 from " + SqlServerSchema.QuoteSchema(documents.Schema) +
                                          ".[dag_runs] where run_id=@id";
                    command.Parameters.Add(new SqlParameter("@id", batch.StreamId.InstanceId.Value));
                    if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                        throw new DagAggregateCollisionException();
                    var (row, now) = ordinary is null
                        ? await Authority.LockAsync(connection, transaction, batch.StreamId.InstanceId.Value, writeToken).ConfigureAwait(false)
                        : (ordinary.Owners[batch.StreamId.InstanceId.Value],
                            await Authority.TimeAsync(connection, transaction, writeToken).ConfigureAwait(false));
                    authority = row;
                    observed = now;
                    admitted = row.Allows(batch, now) && row.PrepareLocal(ref batch, now) &&
                        (ordinary is null || ordinary.Prepare(ref batch, now));
                },
                beforeLock: async (connection, transaction) =>
                {
                    if (batch.WaitContract is { } entry)
                        waitKey = await Catalog.PrepareWaitAsync(connection, transaction, entry, cancellationToken)
                            .ConfigureAwait(false);
                },
                exclusive: false,
                shouldSave: result => result.IsSuccess,
                load: (records, ct) => records.LoadAppendAsync(original, async (connection, transaction, witnesses) =>
                {
                    batch = original;
                    writeToken = ct;
                    if (batch.Ordinary is { Policy.Local: false } request)
                    {
                        ordinary = await Authority.LockOrdinaryAsync(connection, transaction, request, witnesses, ct)
                            .ConfigureAwait(false) ?? throw new SqlServerWorkflowRecords.RoutingChangedException();
                        return;
                    }
                    _ = await Authority.LockAsync(connection, transaction, batch.StreamId.InstanceId.Value, ct)
                        .ConfigureAwait(false);
                }, ct),
                beforeCommit: async (connection, transaction, result) =>
                {
                    if (result.IsSuccess)
                    {
                        if (waitKey is not null)
                            await Catalog.InsertWaitAsync(connection, transaction, waitKey, batch.WaitContract!.Canonical, cancellationToken)
                                .ConfigureAwait(false);
                        authority!.Committed(batch);
                        if (ordinary is not null)
                        {
                            await Authority.SaveOrdinaryAndOwnerAsync(connection, transaction, ordinary, batch, writeToken)
                                .ConfigureAwait(false);
                            return;
                        }
                    }
                    await Authority.SaveAsync(connection, transaction, authority!, writeToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
            return outcome.IsSuccess ? Result<AppendEventsResult>.Success(outcome.Value with
            {
                Parked = batch.Parked, ResourceWake = authority!.ReleasedResources is not null
            }) : outcome;
        }
        catch (SqlServerWorkflowRecords.OrdinaryBusyException)
        {
            return InstanceAuthority.Conflict();
        }
        catch (WaitContractMismatchException)
        {
            return EventStoreConflict.WaitContractMismatch();
        }
        catch (DagAggregateCollisionException)
        {
            return DagRunStoreRules.Failure("DAG_INTEGRITY_CONFLICT", "DAG run owns this aggregate identity");
        }
    }

    private sealed class DagAggregateCollisionException : Exception;

    private async Task<WorkflowOperatorStatistics> ReadDagAndWorkflowStatisticsAsync(
        WorkflowOperatorStatisticsRequest? observation, CancellationToken token)
    {
        // Concurrent hosted sweeps queue behind each other and block every start.
        // Capture both stores at one cut, then decode and validate off the lock.
        var (snapshot, dag) = await TransactionAsync(async (connection, transaction, records, ct) =>
        {
            await records.LoadAsync("family in ('summary','checkpoint','outbox')", ct).ConfigureAwait(false);
            await records.LoadHeadsAsync(ct).ConfigureAwait(false);
            var pressure = await DagStore.ReadPressureAsync(connection, transaction, new(), ct, observation)
                .ConfigureAwait(false);
            return (records.DetachStatistics(), pressure);
        }, token, exclusive: true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await snapshot.Open(timeProvider).ReadStatisticsAsync(observation, token, dag).ConfigureAwait(false);
    }

    private DagRunSqlStore? dagStore;
    private DagRunSqlStore DagStore => LazyInitializer.EnsureInitialized(ref dagStore, CreateDagStore);

    private DagRunSqlStore CreateDagStore() => new(() => new SqlConnection(documents.ConnectionString), true,
        SqlServerSchema.QuoteSchema(documents.Schema) + ".", DagTransactionClock,
        exception => exception is SqlException { Number: 2601 or 2627 }, documents.InitializeAsync,
        async (connection, transaction, runId, token) =>
        {
            await documents.PinAsync((SqlConnection)connection, (SqlTransaction)transaction, false, token).ConfigureAwait(false);
            await SqlServerTransactionLocks.ReserveAsync(connection, transaction, Prefix + "orcacore_execution_store",
                "aggregate", runId.ToString("D"), token).ConfigureAwait(false);
            return new DagWorkflowTransaction((SqlConnection)connection, (SqlTransaction)transaction, Prefix, timeProvider);
        }, IncarnationGuard);

    public Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(
        WorkflowStreamId streamId, CancellationToken cancellationToken) =>
        DagStore.LoadCheckpointAsync(streamId, cancellationToken);

    public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(
        DagRunStartKeyV1 startKey, CancellationToken cancellationToken) =>
        DagStore.GetByStartKeyAsync(startKey, cancellationToken);

    public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(
        WorkflowStreamId streamId, StreamVersion afterVersion, CancellationToken cancellationToken) =>
        DagStore.LoadTailAsync(streamId, afterVersion, cancellationToken);

    public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(
        DagRunLeaseRequestV1 request, CancellationToken cancellationToken) =>
        DagStore.AcquireAsync(request, cancellationToken);

    public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(
        DagRunLeaseRequestV1 request, CancellationToken cancellationToken) =>
        DagStore.RenewAsync(request, cancellationToken);

    public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(
        DagRunFenceV1 fence, CancellationToken cancellationToken) =>
        DagStore.ReleaseAsync(fence, cancellationToken);

    public Task CancelDagRunLeaseRequestAsync(
        Guid runId, Guid ownerId, Guid requestId, CancellationToken cancellationToken) =>
        DagStore.CancelRequestAsync(runId, ownerId, requestId, cancellationToken);

    public Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(
        DagRunDiscoveryRequestV1 request, CancellationToken cancellationToken) =>
        DagStore.DiscoverAsync(request, cancellationToken);

    public Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(
        DagRunSubscriptionV1 subscription, CancellationToken cancellationToken) =>
        DagStore.SubscribeAsync(subscription, cancellationToken);

    public Task UnsubscribeDagRunAsync(Guid subscriptionId, Guid recipientHostId,
        CancellationToken cancellationToken) =>
        DagStore.UnsubscribeAsync(subscriptionId, recipientHostId, cancellationToken);

    public Task<int> PruneExpiredDagRunObserversAsync(
        int maxCount, CancellationToken cancellationToken) =>
        DagStore.PruneObserversAsync(maxCount, cancellationToken);

    private sealed class DagWorkflowTransaction(SqlConnection connection, SqlTransaction transaction,
        string prefix, TimeProvider time) : IDagRunWorkflowTransaction
    {
        public async Task<bool> WorkflowExistsAsync(Guid id, CancellationToken cancellationToken)
        {
            await using var command = new SqlCommand(
                $"select 1 from {prefix}orcacore_stream_heads where instance_id=@id", connection, transaction);
            command.Parameters.AddWithValue("@id", id);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }

        public async Task AddOutboxAsync(DagRunStoredState run, CancellationToken cancellationToken)
        {
            if (run.NewOutbox.Count == 0) return;
            var records = new SqlServerWorkflowRecords(connection, transaction, prefix);
            var keys = run.NewOutbox.Select(intent => ("outbox", intent.Write.OutboxRecordId.Value.ToString("D")));
            await records.KeysAsync(keys, cancellationToken).ConfigureAwait(false);
            if (run.NewOutbox.Any(i => i.ObserverCursor.HasValue))
                await records.LoadObserversAsync(run.Snapshot.RunId, cancellationToken).ConfigureAwait(false);
            var engine = records.Open(time);
            if (engine.AddDagOutbox(run))
                await records.SaveAsync(engine.Capture(), cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> PruneObserverAsync(DagRunObserverRow observer, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var records = new SqlServerWorkflowRecords(connection, transaction, prefix);
            var key = observer.Subscription;
            await records.LoadObserversAsync(key.RunId, cancellationToken, key.SubscriptionId).ConfigureAwait(false);
            var engine = records.Open(time);
            if (!engine.PruneDagObserver(key.RunId, key.SubscriptionId, key.RecipientHostId, now)) return false;
            await records.SaveAsync(engine.Capture(), cancellationToken).ConfigureAwait(false);
            return true;
        }
    }
}
