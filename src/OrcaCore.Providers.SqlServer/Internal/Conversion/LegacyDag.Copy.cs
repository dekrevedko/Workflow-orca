using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyDag
{
    private static async Task<long?> PositionAsync(OfflineStore store, Table table, CancellationToken token)
    {
        await using var command = store.Command($"""
            select convert(bigint,last_value),(select max([{table.Identity}]) from {store.Prefix}[{table.Name}])
            from sys.identity_columns where object_id=object_id(@name,'U') and name=@column
              and convert(bigint,seed_value)=1 and convert(bigint,increment_value)=1
            """);
        command.Parameters.AddWithValue("@name", store.Prefix + table.Name);
        command.Parameters.AddWithValue("@column", table.Identity);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
            throw new InvalidDataException("Missing DAG identity.");
        var high = reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0);
        if (high is <= 0 or long.MaxValue || !reader.IsDBNull(1) && (high is null || reader.GetInt64(1) > high))
            throw new InvalidDataException($"Invalid DAG identity for {table.Name}.");
        return high;
    }

    private static async Task CopyAsync(OfflineStore source, OfflineStore target, Table table, CancellationToken token)
    {
        var name = target.Prefix + "[" + table.Name + "]";
        long? high = null;
        if (table.Identity is not null)
        {
            high = await PositionAsync(source, table, token).ConfigureAwait(false);
            var prior = await PositionAsync(target, table, token).ConfigureAwait(false);
            if (prior.GetValueOrDefault() > high.GetValueOrDefault())
                throw new InvalidDataException("DAG identity cannot move backwards.");
            await using var enable = target.Command($"set identity_insert {name} on");
            await enable.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        try
        {
            await using var select = source.Command($"select * from {source.Prefix}[{table.Name}] order by {table.Order}");
            await using var reader = await select.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!reader.HasRows)
            {
                if (high is { } allocated)
                    await PrimeEmptyAsync(target, table, allocated, token).ConfigureAwait(false);
            }
            else
            {
                // Use explicit column names and typed parameters even for nullable binary fields.
                // Both catalogs have already been matched to the approved column inventory.
                using var builder = new SqlCommandBuilder();
                var indexes = Enumerable.Range(0, reader.FieldCount).ToArray();
                var names = string.Join(",", indexes.Select(i => builder.QuoteIdentifier(reader.GetName(i))));
                var keys = indexes.Select(i => "@p" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
                await using var insert = target.Command($"insert {name} ({names}) values ({string.Join(",", keys)})");
                foreach (var i in indexes)
                    insert.Parameters.Add(keys[i], Enum.Parse<SqlDbType>(reader.GetDataTypeName(i), ignoreCase: true));
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    foreach (var i in indexes) insert.Parameters[i].Value = reader.GetValue(i);
                    if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                        throw new InvalidDataException("Incomplete DAG insert.");
                }
            }
        }
        finally
        {
            if (table.Identity is not null)
            {
                await using var disable = target.Command($"set identity_insert {name} off");
                await disable.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        if (high is not null)
        {
            // An aborted copy can leave the physical counter ahead of the last retained key.
            // Never infer the high water from that key or throw away predecessor gaps.
            var escaped = name.Replace("'", "''", StringComparison.Ordinal);
            await using var reseed = target.Command(FormattableString.Invariant(
                $"dbcc checkident ('{escaped}',reseed,{high.Value}) with no_infomsgs"));
            await reseed.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    // On a never-populated table RESEED alone makes the *first* generated key equal the
    // reseed value. Consume that exact position under exclusion, then remove the reservation
    // before independent readback. This also covers gaps from aborted predecessor inserts.
    private static async Task PrimeEmptyAsync(OfflineStore target, Table table, long high, CancellationToken token)
    {
        var prefix = target.Prefix;
        await using var command = target.Command(table.Name == "dag_runs" ? $"""
            declare @id uniqueidentifier=newid(), @now datetimeoffset=sysdatetimeoffset();
            insert {prefix}dag_runs(run_id,start_key_digest,start_key_text,creation_sequence,version,definition_id,
                definition_version,definition_fingerprint,state,last_operational_at,last_progress_at,graph_payload,
                input_payload,checkpoint_payload,checkpoint_sha256,created_at,updated_at)
            values (@id,replicate('0',64),'',@high,1,'',1,replicate('0',64),'Running',@now,@now,0x,0x,0x,
                replicate('0',64),@now,@now);
            delete {prefix}dag_runs where run_id=@id;
            """ : $"""
            declare @id uniqueidentifier=newid();
            insert {prefix}dag_run_lease_requests (run_id,request_id,queue_sequence,owner_id,purpose,state,wait_expires_at)
            select top(1) run_id,@id,@high,newid(),'Admission','Consumed',sysdatetimeoffset() from {prefix}dag_runs;
            if @@rowcount<>1 throw 51000,'No parent for an allocated DAG queue.',1;
            delete {prefix}dag_run_lease_requests where request_id=@id;
            """);
        command.Parameters.AddWithValue("@high", high);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
