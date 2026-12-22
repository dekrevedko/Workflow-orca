using System.Data.Common;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed partial class DagRunSqlStore
{
    private static readonly string[] CommonTables =
    [
        "orcacore_execution_store", "orcacore_instance_authority", "orcacore_contract_bindings",
        "dag_runs", "dag_run_events", "dag_run_operations", "dag_run_nodes",
        "dag_run_lease_requests", "dag_run_subscriptions"
    ];

    private static readonly string[] PostgreSqlTables =
    [
        "orcacore_schema_migrations", "orcacore_events", "orcacore_stream_heads", "orcacore_checkpoints",
        "orcacore_inbox", "orcacore_inbox_routes", "orcacore_inbox_fanout_targets", "orcacore_subscription_members",
        "orcacore_start_idempotency", "orcacore_pending_start_intents", "orcacore_outbox",
        "orcacore_failure_episodes", "orcacore_recovery_receipts", "orcacore_recovery_audit",
        "orcacore_instance_projections", "orcacore_active_wait_projections", "orcacore_timers",
        "orcacore_history_projections", "orcacore_resource_governance_streams", "orcacore_resource_governance_records"
    ];

    private static readonly string[] SqlServerTables =
    [
        "orcacore_migrations", "orcacore_activation", "orcacore_provider_state", "orcacore_stream_heads",
        "orcacore_stream_events", "orcacore_workflow_records", "orcacore_subscription_members", "orcacore_acceptance"
    ];

    // PostgreSQL creates these together when resource pools are initialized.
    private static readonly string[] ResourceTables =
    [
        "orcacore_resource_pools", "orcacore_resource_tickets", "orcacore_resource_waiters",
        "orcacore_resource_expired_tickets", "orcacore_resource_audit"
    ];

    private sealed record MaintenanceStore(string Coordinate, string[] Tables);

    private async Task<MaintenanceStore> PinStoreAsync(DbConnection connection, DbTransaction transaction,
        bool backup, CancellationToken token)
    {
        await ExecuteAsync(connection, transaction,
            sqlServer ? "set lock_timeout 5000" :
            (backup ? "set transaction read only; " : "") +
            "set local lock_timeout='5s'; set local time zone 'UTC'; set local bytea_output='hex'; set local row_security=off",
            token).ConfigureAwait(false);
        if (sqlServer)
        {
            // A protected restore retains the original location in its seal. Only the isolated
            // read connection can accept that marker outside its original database and schema.
            if (backup)
                await SqlServerActivation.RequireAsync(connection, transaction, tablePrefix, token, backup: true)
                    .ConfigureAwait(false);
            else
                await PinSqlServerAsync(connection, transaction, token, exclusive: true).ConfigureAwait(false);
        }
        return await ReadStoreScopeAsync(connection, transaction, token).ConfigureAwait(false);
    }

    private async Task<MaintenanceStore> ReadStoreScopeAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken token)
    {
        var required = CommonTables.Concat(sqlServer ? SqlServerTables : PostgreSqlTables);
        var tables = required.ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        // Do not follow synonyms, views or redirection rules. Deny filtering policies and write
        // triggers, which could hide an obligation or cause an extra write outside the allowlist.
        // A referencing key in another schema could cascade a node delete into an untracked table.
        // SQL Server must expose database-wide metadata for this check.
        var metadata = sqlServer
            ? """
              select db_name(),t.object_id,t.name,
                case when has_perms_by_name(db_name(),'DATABASE','VIEW DEFINITION')=1
                  and not exists(select 1 from sys.foreign_keys f where f.referenced_object_id=t.object_id
                                 and (t.name='dag_run_nodes' or t.name='dag_runs' and f.update_referential_action<>0))
                  and not exists(select 1 from sys.security_predicates p where p.target_object_id=t.object_id)
                  and not exists(select 1 from sys.triggers g where g.parent_id=t.object_id and g.is_disabled=0)
                  and t.temporal_type=0 then 1 else 0 end
              from sys.tables t where t.schema_id=schema_id(object_schema_name(object_id(@table)))
                and (t.name like 'orcacore[_]%' or t.name like 'dag[_]%')
              """
            : """
              select current_database(),t.oid::bigint,t.relname,
                case when not t.relrowsecurity and not t.relhasrules and t.relkind='r'
                  and not exists(select 1 from pg_catalog.pg_inherits i where i.inhparent=t.oid or i.inhrelid=t.oid)
                  and not exists(select 1 from pg_catalog.pg_constraint f where f.confrelid=t.oid and f.contype='f'
                                 and (t.relname='dag_run_nodes' or t.relname='dag_runs' and f.confupdtype in ('c','d','n')))
                  and not exists(select 1 from pg_catalog.pg_trigger g where g.tgrelid=t.oid
                                 and not g.tgisinternal and g.tgenabled<>'D') then 1 else 0 end
              from pg_catalog.pg_class t
              where t.relnamespace=(select relnamespace from pg_catalog.pg_class where oid=to_regclass(@table))
                and t.relkind in ('r','p','f','v','m') and t.relname ~ '^(orcacore_|dag_)'
              """;
        string? coordinate = null;
        await using (var command = Command(connection, transaction, metadata, ("table", Table("dag_runs"))))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var name = reader.GetString(2);
                if (reader.GetInt32(3) != 1 || !found.Add(name))
                    throw new InvalidDataException("Unexpected provider table.");
                if (name == "dag_runs")
                {
                    using var identity = new ProjectionEvidence();
                    identity.Add(reader.GetString(0));
                    identity.Add(reader.GetValue(1));
                    coordinate = identity.Finish();
                }
            }
        }

        if (!sqlServer && ResourceTables.Any(found.Contains)) tables.UnionWith(ResourceTables);
        if (coordinate is null || !found.SetEquals(tables))
            throw new InvalidDataException("Unknown or incomplete provider schema.");
        await CheckProjectionColumnsAsync(connection, transaction, token).ConfigureAwait(false);
        var ordered = tables.Order(StringComparer.Ordinal).ToArray();
        return new MaintenanceStore(coordinate, ordered);
    }

    // The inventory excludes this run's projections. Every physical column must therefore
    // be covered by the exact lists used to verify the head and nodes, including on the
    // post-lock catalog read. An extra node value would otherwise be lost on replacement.
    private async Task CheckProjectionColumnsAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken token)
    {
        var columns = sqlServer
            ? """
              select t.name,c.name,case when c.is_hidden=0 and c.is_computed=0 and c.generated_always_type=0
                     and c.is_masked=0 and c.encryption_type is null then 1 else 0 end
              from sys.tables t join sys.columns c on c.object_id=t.object_id
              where t.object_id in (object_id(@head),object_id(@nodes))
              """
            : """
              select t.relname,c.attname,case when c.attgenerated='' then 1 else 0 end
              from pg_catalog.pg_class t join pg_catalog.pg_attribute c on c.attrelid=t.oid
              where t.oid in (to_regclass(@head),to_regclass(@nodes)) and c.attnum>0 and not c.attisdropped
              """;
        var expected = HeadColumns.Split(',').Select(name => ("dag_runs", name))
            .Concat(ProjectionNodeColumns.Split(',').Select(name => ("dag_run_nodes", name))).ToHashSet();
        await using var command = Command(connection, transaction, columns,
            ("head", Table("dag_runs")), ("nodes", Table("dag_run_nodes")));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            if (reader.GetInt32(2) != 1 || !expected.Remove((reader.GetString(0), reader.GetString(1))))
                throw new InvalidDataException("Unknown DAG projection column.");
        if (expected.Count != 0) throw new InvalidDataException("Incomplete DAG projection schema.");
    }

    private async Task LockStoreAsync(DbConnection connection, DbTransaction transaction, string[] tables,
        bool backup, CancellationToken token)
    {
        // PostgreSQL uses a read-only pinned snapshot for the protected copy. On the target,
        // whole-table writer exclusion also protects missing keys and the global child index.
        if (!sqlServer && backup) return;
        var locks = sqlServer
            ? string.Join(";", tables.Select(t =>
                $"select top (1) 1 from {Table(t)} with ({(backup ? "tablock" : "tablockx")},holdlock)"))
            : $"lock table {string.Join(",", tables.Select(Table))} in exclusive mode";
        await ExecuteAsync(connection, transaction, locks, token).ConfigureAwait(false);
    }

    // Allocations can survive rolled-back writes and deleted work. Even an unused sequence and
    // its first allocation can share current_value. Bind last_used_value as well.
    private async Task BindSqlServerCountersAsync(DbConnection connection, DbTransaction transaction,
        ProjectionEvidence evidence, CancellationToken token)
    {
        await using var command = Command(connection, transaction, """
            declare @scope int=schema_id(object_schema_name(object_id(@table)));
            select name, convert(bigint,current_value), convert(bigint,last_used_value),
                case when system_type_id=type_id('bigint') and convert(bigint,start_value)=1
                and convert(bigint,increment)=1 and convert(bigint,minimum_value)=1
                and convert(bigint,maximum_value)=9223372036854775807
                and is_cycling=0 and is_cached=0 and is_exhausted=0 then 1 else 0 end
            from sys.sequences
            where schema_id=@scope and (name like 'orcacore[_]%' or name like 'dag[_]%');
            select t.name,c.name,convert(bigint,c.last_value),
                case when c.system_type_id=type_id('bigint') and convert(bigint,c.seed_value)=1
                and convert(bigint,c.increment_value)=1 then 1 else 0 end
            from sys.identity_columns c join sys.tables t on t.object_id=c.object_id
            where t.schema_id=@scope and (t.name like 'orcacore[_]%' or t.name like 'dag[_]%')
            order by t.name collate Latin1_General_100_BIN2,c.name collate Latin1_General_100_BIN2
            """, ("table", Table("dag_runs")));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false) ||
            reader.GetString(0) != "orcacore_worker_turn" || reader.GetInt32(3) != 1)
            throw new InvalidDataException("Invalid SQL Server worker sequence.");
        evidence.Read(reader);
        if (await reader.ReadAsync(token).ConfigureAwait(false) || !await reader.NextResultAsync(token).ConfigureAwait(false))
            throw new InvalidDataException("Unexpected provider sequence.");
        var expected = new HashSet<(string, string)>
        {
            ("dag_runs", "creation_sequence"), ("dag_run_lease_requests", "queue_sequence"),
            ("orcacore_workflow_records", "ordinal")
        };
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (reader.GetInt32(3) != 1 || !expected.Remove((reader.GetString(0), reader.GetString(1))))
                throw new InvalidDataException("Unexpected provider identity.");
            evidence.Read(reader);
        }
        if (expected.Count != 0) throw new InvalidDataException("Missing provider identity.");
    }

    // Bound the complete provider inventory. Hash each typed SQL row on the server, sort fixed-size
    // row digests as a multiset and bind table identity and cardinality. The target header is bound
    // separately by verification with only checkpoint_payload omitted. No child data enters the fold.
    private async Task<string> InventoryAsync(DbConnection connection, DbTransaction transaction,
        string[] tables, Guid runId, string header, CancellationToken token)
    {
        using var evidence = new ProjectionEvidence();
        evidence.Add(header);
        if (sqlServer) await BindSqlServerCountersAsync(connection, transaction, evidence, token).ConfigureAwait(false);
        var rowsLeft = DagRunHistoryVerifier.MaximumEvents;
        long bytesLeft = DagRunHistoryVerifier.MaximumHistoryBytes;
        foreach (var name in tables)
        {
            var where = name is "dag_runs" or "dag_run_nodes" ? " where r.run_id<>@runId" : "";
            var text = sqlServer
                ? $"select {Limit(rowsLeft + 1)}hashbytes('SHA2_256',doc.data),datalength(doc.data) " +
                  $"from {Table(name)} r cross apply (values ((select r.* for json path,include_null_values," +
                  $"without_array_wrapper))) doc(data){where}"
                : $"select sha256(convert_to(to_jsonb(r)::text,'UTF8')),octet_length(to_jsonb(r)::text)::bigint " +
                  $"from {Table(name)} r{where}{TailLimit(rowsLeft + 1)}";
            await using var command = Command(connection, transaction, text, ("runId", runId));
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var hashes = new List<string>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (--rowsLeft < 0 || (bytesLeft -= reader.GetInt64(1)) < 0)
                    throw new InvalidDataException("Operational inventory limit.");
                hashes.Add(Convert.ToHexString(reader.GetFieldValue<byte[]>(0)));
            }

            evidence.Add(name);
            evidence.Add(hashes.Count);
            foreach (var hash in hashes.Order(StringComparer.Ordinal)) evidence.Add(hash);
        }

        return evidence.Finish();
    }
}
