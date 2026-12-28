using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.CutoverCommand;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal sealed partial class ConversionCoordinator
{
    private static async Task<(Guid Id, Guid Family, string[] Logins)> FenceAsync(
        OfflineStore store, string expected, bool predecessor, CancellationToken token)
    {
        // Dedicated databases only. Never change access, kill sessions, or assume a new schema fences old clients.
        await using var command = store.Command("""
            select d.name, r.database_guid, r.family_guid
            from sys.databases d join sys.database_recovery_status r on r.database_id=d.database_id
            where d.database_id=db_id() and d.database_id>4 and d.source_database_id is null
              and d.user_access_desc='RESTRICTED_USER' and d.is_read_only=@readonly and d.state_desc='ONLINE'
              and is_srvrolemember('sysadmin')=1 and d.containment=0 and d.is_trustworthy_on=0
              and not exists (select 1 from sys.dm_exec_sessions s where s.is_user_process=1
                              and s.database_id=db_id() and s.session_id<>@@spid)
              and not exists (select 1 from sys.triggers where is_ms_shipped=0);
            select p.name,l.name
            from sys.database_principals p
            left join sys.server_principals l on l.sid=p.sid and l.type='S' and l.is_disabled=1
              and not exists (select 1 from sys.dm_exec_sessions s
                              where s.is_user_process=1 and (s.security_id=p.sid or s.original_security_id=p.sid))
            where p.principal_id>4 and p.type<>'R'
            order by p.name collate Latin1_General_100_BIN2
            """);
        command.Parameters.AddWithValue("@readonly", predecessor);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Require(await reader.ReadAsync(token).ConfigureAwait(false) && reader.GetString(0) == expected,
            "Database is not dedicated, isolated and in its required access mode.");
        var id = reader.GetGuid(1);
        var family = reader.GetGuid(2);
        await reader.NextResultAsync(token).ConfigureAwait(false);
        var users = new List<string>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            Require(predecessor && !reader.IsDBNull(1), "Unexpected user or active predecessor writer.");
            users.Add(reader.GetString(1));
        }
        Require(!predecessor || users.Count > 0, "Missing predecessor writer inventory.");
        return (id, family, users.ToArray());
    }

    private static async Task<BackupProof> VerifyBackupAsync(OfflineStore original, OfflineStore backup,
        CutoverLocation location, Guid targetId, CancellationToken token)
    {
        var source = await FenceAsync(original, location.Source, true, token).ConfigureAwait(false);
        var restored = await FenceAsync(backup, location.Restored, true, token).ConfigureAwait(false);
        Require(source.Id != targetId && restored.Id != targetId && source.Id != restored.Id &&
                source.Family == restored.Family && source.Logins.SequenceEqual(restored.Logins), "Unrelated restore.");
        Guid set;
        decimal lsn;
        await using (var command = backup.Command("""
            select top (1) b.backup_set_uuid,b.last_lsn,b.database_guid,b.family_guid,b.database_name,
                   b.type,b.has_backup_checksums,b.is_damaged,h.restore_type,h.recovery
            from msdb.dbo.restorehistory h left join msdb.dbo.backupset b on h.backup_set_id=b.backup_set_id
            where h.destination_database_name=db_name()
            order by h.restore_history_id desc
            """))
        {
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            Require(await reader.ReadAsync(token).ConfigureAwait(false) &&
                reader.GetGuid(2) == source.Id && reader.GetGuid(3) == source.Family && reader.GetString(4) == location.Source &&
                reader.GetString(5) == "D" && reader.GetBoolean(6) && !reader.GetBoolean(7) &&
                reader.GetString(8) == "D" && reader.GetBoolean(9), "Missing full checked restore from this source.");
            set = reader.GetGuid(0);
            lsn = reader.GetDecimal(1);
        }
        await SqlServerSchema.VerifyLegacyShapeAsync(original, location.Schema, token).ConfigureAwait(false);
        await SqlServerSchema.VerifyLegacyShapeAsync(backup, location.Schema, token).ConfigureAwait(false);
        await using var journal = original.Command($"""
            select incarnation from {original.Prefix}orcacore_execution_store
            where singleton=1 and protocol=2 and (select count(*) from {original.Prefix}orcacore_migrations)=1
              and exists (select 1 from {original.Prefix}orcacore_migrations
                where convert(varbinary(400),migration_id)=convert(varbinary(400),N'001_initial')
                  and convert(binary(64),content_digest)=convert(binary(64),'{SqlServerSchema.PredecessorJournal}'))
            """);
        var identity = await journal.ExecuteScalarAsync(token).ConfigureAwait(false);
        Require(identity is Guid value && value != Guid.Empty, "Invalid predecessor journal or execution identity.");
        var digest = await PhysicalDigestAsync(original, false, token).ConfigureAwait(false);
        Require(digest == await PhysicalDigestAsync(backup, false, token).ConfigureAwait(false), "Restore bytes differ from source.");
        return new(set, source.Family, lsn, source.Id, restored.Id, targetId, (Guid)identity!, digest, source.Logins);
    }

    private static async Task<string> PhysicalDigestAsync(OfflineStore store, bool converted, CancellationToken token)
    {
        var tables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["orcacore_migrations"] = "migration_id",
            ["orcacore_execution_store"] = "singleton",
            ["orcacore_instance_authority"] = "instance_id",
            ["orcacore_contract_bindings"] = "key_digest",
            ["orcacore_provider_state"] = "state_key",
            ["dag_runs"] = "run_id",
            ["dag_run_nodes"] = "run_id,ordinal",
            ["dag_run_events"] = "run_id,stream_version",
            ["dag_run_operations"] = "run_id,operation_id",
            ["dag_run_lease_requests"] = "queue_sequence",
            ["dag_run_subscriptions"] = "subscription_id"
        };
        if (converted)
        {
            tables.Add("orcacore_ordinary_budgets", "resource_key");
            tables.Add("orcacore_ordinary_waits", "wait_id");
            tables.Add("orcacore_workflow_records", "ordinal");
            tables.Add("orcacore_stream_heads", "instance_id");
            tables.Add("orcacore_stream_events", "instance_id,stream_version");
            tables.Add("orcacore_subscription_members", "instance_id,ordinal");
            tables.Add("orcacore_acceptance", "singleton");
        }
        var inventory = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (table, key) in tables)
        {
            var raw = await store.HashAsync(table, key, token).ConfigureAwait(false);
            await using var count = store.Command($"select count_big(*) from {store.Prefix}[{table}]");
            var rows = (long)(await count.ExecuteScalarAsync(token).ConfigureAwait(false))!;
            inventory.Add(table, FormattableString.Invariant($"{rows}/{Convert.ToHexStringLower(raw)}"));
        }
        await using var water = store.Command("""
            select object_name(object_id),convert(bigint,last_value) from sys.identity_columns
            where object_schema_name(object_id)=object_schema_name(object_id(@marker))
            """);
        water.Parameters.AddWithValue("@marker", store.Prefix + "orcacore_execution_store");
        await using var reader = await water.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            inventory.Add(reader.GetString(0) + "/identity", reader.IsDBNull(1) ? "unused" :
                reader.GetInt64(1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inventory, Strict)));
    }
}
