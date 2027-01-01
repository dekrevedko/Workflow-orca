using System.Data;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore : IWorkerInboxSelection, IWorkerRecoverySelection, IWorkerBacklog
{
    private async Task CheckIncarnationAsync(SqlConnection connection, SqlTransaction? transaction,
        WorkerCapabilities capabilities, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        command.CommandText = $"select incarnation from {SqlServerSchema.QuoteSchema(documents.Schema)}.[orcacore_execution_store] " +
            "where protocol=2";
        var actual = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        capabilities.EnsureIncarnation(actual is Guid incarnation ? incarnation : Guid.Empty);
    }

    private async Task<SqlServerWorkflowStateEngine> ReadForSelectionAsync(
        WorkerCapabilities capabilities, CancellationToken token, bool targets = false)
    {
        return await TransactionAsync(async (connection, transaction, records, ct) =>
        {
            await CheckIncarnationAsync(connection, transaction, capabilities, ct).ConfigureAwait(false);
            await records.LoadAsync(targets
                ? "(family in ('inbox','target') and state=0) or (family='outbox' and state in (0,2,3)) or family in ('intent','episode')"
                : "family in ('inbox','target') and state=0", ct).ConfigureAwait(false);
            var engine = records.Open(timeProvider);
            if (targets) await LoadTargetsAsync(connection, transaction, engine, capabilities, ct).ConfigureAwait(false);
            return engine;
        }, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
        long after, int limit, DateTimeOffset? retryAt, CancellationToken token)
    {
        var engine = await ReadForSelectionAsync(capabilities, token).ConfigureAwait(false);
        return await engine.ListEligibleAsync(capabilities, after, limit, retryAt, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkerBacklog>> ReadBacklogAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var engine = await ReadForSelectionAsync(capabilities, token, targets: true).ConfigureAwait(false);
        return engine.Backlog(capabilities, limit);
    }

    public ValueTask<IReadOnlyList<Guid>> DiscoverEligibleAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token, Guid? after = null) =>
        AwaitRecoveryAsync(DiscoverEligibleCoreAsync(capabilities, limit, token, after), token);

    private async ValueTask<IReadOnlyList<Guid>> DiscoverEligibleCoreAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token, Guid? after)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await documents.InitializeAsync(token).ConfigureAwait(false);
        await using var connection = new SqlConnection(documents.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        await documents.PinAsync(connection, transaction, false, token).ConfigureAwait(false);
        await CheckIncarnationAsync(connection, transaction, capabilities, token).ConfigureAwait(false);
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        await Authority.ReconcileDueAsync(connection, transaction, now, after, limit, token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        // Mirror WorkerCapabilities.CanRecover on metadata only. Use the existing
        // recovery index, skip locked rows, including waits, and never fetch workflow payload bytes.
        // Binary comparison plus length preserves ordinal keys even with trailing spaces.
        command.CommandText = $"""
            select top (@limit) a.instance_id, case when s.activation is null then 1 else 0 end
            from {SqlServerSchema.QuoteSchema(documents.Schema)}.[orcacore_instance_authority] a with (readpast, readcommittedlock)
            {Coordinates}
            where s.store_id = @store and s.instance_id = a.instance_id
              and (a.recover_at <= @now or exists (select 1 from {SqlServerSchema.QuoteSchema(documents.Schema)}.orcacore_ordinary_waits w with (readpast, readcommittedlock)
                  where w.instance_id=a.instance_id and w.due_at<=@now)) and a.instance_id > @after and {SamePartition} and (
                s.activation is null or s.[control] <> 0 or s.cleanup_pending = 1
                or exists (select 1 from openjson(a.payload, '$.PendingConfirmations'))
                or (exists (select 1 from openjson(@settlements) e
                            where e.value collate Latin1_General_100_BIN2 = s.execution_key
                            and datalength(e.value) = datalength(s.execution_key))
                    and exists (select 1 from openjson(a.payload, '$.Settlements') duty
                                where convert(datetimeoffset, json_value(duty.value, '$.Due')) <= @now))
                or exists (select 1 from openjson(s.activity) activity
                           where json_value(activity.value, '$.Residual') = 'false'
                           and json_value(activity.value, '$.Returned') is null)
                or s.deadline <= @now
                or (
                    {CanExecute}
                ))
            order by a.instance_id
            """;
        command.Parameters.Add(new SqlParameter("@now", now));
        command.Parameters.Add(new SqlParameter("@after", after ?? Guid.Empty));
        command.Parameters.Add(new SqlParameter("@limit", limit));
        AddParameters(command, capabilities);
        command.Parameters.Add(Keys("@settlements", capabilities.SettlementOnlyExecutions));
        var result = new List<Guid>();
        var missing = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                result.Add(reader.GetGuid(0));
                if (reader.GetInt32(1) != 0) missing.Add(reader.GetGuid(0));
            }
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        if (missing.Count != 0)
        {
            await connection.CloseAsync().ConfigureAwait(false);
            await RepairAsync(ChooseRepair(missing), capabilities, token).ConfigureAwait(false);
        }
        return result;
    }

    // Join exact queue coordinates against the current authority. READPAST
    // keeps this lookup from waiting on an appender holding the instance key.
    private async Task LoadTargetsAsync(SqlConnection connection, SqlTransaction? transaction,
        SqlServerWorkflowStateEngine engine, WorkerCapabilities capabilities, CancellationToken token)
    {
        var ids = new JsonArray();
        foreach (var id in engine.PendingActivations()) ids.Add(id);
        if (ids.Count == 0) return;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        command.CommandText = $"""
            select a.instance_id, s.definition_key,
                   case when {SamePartition} and {CanExecute} then 1 else 0 end
            from openjson(@ids) with (id uniqueidentifier '$') q
            join {SqlServerSchema.QuoteSchema(documents.Schema)}.[orcacore_instance_authority] a with (readpast, readcommittedlock)
                on a.instance_id = q.id
            {Coordinates}
            where s.store_id = @store and s.instance_id = a.instance_id
            """;
        command.Parameters.Add(new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = ids.ToJsonString() });
        AddParameters(command, capabilities);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (reader.IsDBNull(1)) engine.MissingActivations.Add(reader.GetGuid(0));
            else engine.Targets.Add(reader.GetGuid(0), (reader.GetString(1), reader.GetInt32(2) != 0));
        }
    }

    private readonly Lock repairGate = new();
    private Guid repairCursor;
    private Guid? pendingRepair;

    private Guid ChooseRepair(List<Guid> missing)
    {
        lock (repairGate)
        {
            repairCursor = missing.Where(id => id.CompareTo(repairCursor) > 0).DefaultIfEmpty(missing.Min()).Min();
            return repairCursor;
        }
    }

    // Repair one unbound instance per turn. Take authority before the
    // records as on append, never in the reverse order. A successful
    // repair grants nothing until a fresh selection.
    private Task RepairAsync(Guid instance, WorkerCapabilities capabilities, CancellationToken token)
    {
        InstanceAuthority? row = null;
        return ChangeAsync(
            engine => Task.FromResult(row!.Purged || row.Activation is not null ? null : engine.ReadActivation(instance)),
            token, exclusive: false, load: async (records, ct) =>
            {
                await records.KeysAsync([("checkpoint", instance.ToString("D"))], ct).ConfigureAwait(false);
                await records.LoadHeadsAsync(ct, instance, includeEvents: true, firstOnly: true).ConfigureAwait(false);
            }, beforeLock: async (connection, transaction) =>
            {
                (row, _) = await Authority.LockAsync(connection, transaction, instance, token).ConfigureAwait(false);
                capabilities.EnsureIncarnation(row!.Store);
            }, beforeCommit: async (connection, transaction, binding) =>
            {
                if (binding is null) return;
                row!.Activation = binding;
                await Authority.SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
            }, shouldSave: static _ => false);
    }

    internal const string Coordinates = """
            cross apply openjson(a.payload) with (
                store_id uniqueidentifier '$.Store',
                instance_id uniqueidentifier '$.Instance',
                [partition] nvarchar(max) '$.Partition',
                [control] int '$.Control',
                cleanup_pending bit '$.CleanupPending',
                activity nvarchar(max) '$.Activity' as json,
                deadline datetimeoffset(7) '$.WorkflowDeadline',
                activation nvarchar(max) '$.Activation' as json,
                definition_key nvarchar(max) '$.Activation.Definition',
                execution_key nvarchar(max) '$.Activation.Execution',
                reader_keys nvarchar(max) '$.Activation.Readers' as json
            ) s
            """;

    internal const string SamePartition = """
            (@partition is null or s.[partition] is null or
                (s.[partition] collate Latin1_General_100_BIN2 = @partition
                 and datalength(s.[partition]) = datalength(@partition)))
            """;

    internal const string CanExecute = """
            exists (select 1 from openjson(@executions) e
                        where e.value collate Latin1_General_100_BIN2 = s.execution_key
                        and datalength(e.value) = datalength(s.execution_key))
            and s.reader_keys is not null
            and not exists (select 1 from openjson(s.reader_keys) r where not exists (
                select 1 from openjson(@readers) w where w.value collate Latin1_General_100_BIN2 = r.value
                and datalength(w.value) = datalength(r.value)))
            """;

    internal static void AddParameters(SqlCommand command, WorkerCapabilities capabilities)
    {
        command.Parameters.Add(new SqlParameter("@store", capabilities.Incarnation));
        command.Parameters.Add(new SqlParameter("@partition", SqlDbType.NVarChar, -1)
            { Value = (object?)capabilities.Partition ?? DBNull.Value });
        command.Parameters.Add(Keys("@executions", capabilities.Executions));
        command.Parameters.Add(Keys("@readers", capabilities.Readers));
    }

    private static SqlParameter Keys(string name, IReadOnlySet<string>? keys)
    {
        var array = new JsonArray();
        if (keys is not null)
            foreach (var key in keys) array.Add(key);
        return new SqlParameter(name, SqlDbType.NVarChar, -1) { Value = array.ToJsonString() };
    }
}
