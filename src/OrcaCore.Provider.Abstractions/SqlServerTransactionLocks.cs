using System.Data.Common;
using System.Text.Json;

namespace OrcaCore.Abstractions.Providers;

// SQL Server scopes application locks to the database and compares names as binary.
// Resolve the object in that database so aliases for the same schema cannot diverge.
internal static class SqlServerTransactionLocks
{
    internal static async Task<Guid> PinAsync(DbConnection connection, DbTransaction transaction, string prefix,
        CancellationToken token)
    {
        await ReserveAsync(connection, transaction, prefix + "orcacore_execution_store",
            "admission", "store", token, shared: true).ConfigureAwait(false);
        return await SqlServerActivation.RequireAsync(connection, transaction, prefix, token).ConfigureAwait(false);
    }

    internal static Guid Pin(DbConnection connection, DbTransaction transaction, string prefix)
    {
        using var command = Reservation(connection, transaction, prefix + "orcacore_execution_store",
            "admission", "store", shared: true);
        command.ExecuteNonQuery();
        return SqlServerActivation.Require(connection, transaction, prefix);
    }

    internal static async Task ReserveAsync(DbConnection connection, DbTransaction transaction,
        string qualifiedTable, string purpose, string key, CancellationToken token, bool shared = false)
    {
        await using var command = Reservation(connection, transaction, qualifiedTable, purpose, key, shared);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    // The caller supplies the canonical acquisition order. Keep one network round trip
    // for the whole set, including large fanouts and implicit delivery retirements.
    internal static async Task ReserveManyAsync(DbConnection connection, DbTransaction transaction,
        string qualifiedTable, IEnumerable<(string Purpose, string Key, bool Shared)> ordered, CancellationToken token)
    {
        var keys = ordered.ToArray();
        if (keys.Length == 0) return;
        if (keys.Length == 1)
        {
            var (purpose, key, shared) = keys[0];
            await ReserveAsync(connection, transaction, qualifiedTable, purpose, key, token, shared).ConfigureAwait(false);
            return;
        }
        foreach (var item in keys) Validate(item.Purpose, item.Key);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            declare @object int = object_id(@table, N'U');
            if @object is null throw 51000, 'Missing SQL Server reservation table.', 1;
            declare @resource nvarchar(255), @mode nvarchar(9), @purpose nvarchar(64), @result int;
            declare reservations cursor local fast_forward for
                select concat(N'orcacore:',@object,N':',k.purpose,N':',k.identity_key),
                       case when k.shared=1 then N'Shared' else N'Exclusive' end, k.purpose
                from openjson(@keys) j cross apply openjson(j.value) with
                    (purpose nvarchar(64) '$.Purpose', identity_key nvarchar(128) '$.Key', shared bit '$.Shared') k
                order by convert(int,j.[key]);
            open reservations;
            fetch next from reservations into @resource,@mode,@purpose;
            while @@fetch_status=0
            begin
                exec @result = sys.sp_getapplock @Resource=@resource, @LockMode=@mode,
                    @LockOwner=N'Transaction', @LockTimeout=5000;
                if @result = -1 and @purpose = N'ordinary'
                    throw 51001, 'Ordinary budget reservation timed out.', 1;
                if @result < 0 throw 51000, 'SQL Server transaction lock acquisition failed.', 1;
                fetch next from reservations into @resource,@mode,@purpose;
            end
            close reservations;
            deallocate reservations;
            """;
        var table = command.CreateParameter();
        table.ParameterName = "table";
        table.Value = qualifiedTable;
        command.Parameters.Add(table);
        var values = command.CreateParameter();
        values.ParameterName = "keys";
        values.Size = -1;
        values.Value = JsonSerializer.Serialize(keys.Select(k => new { k.Purpose, k.Key, k.Shared }));
        command.Parameters.Add(values);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static void Validate(string purpose, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (purpose.Contains(':') || purpose.Length > 64) throw new ArgumentOutOfRangeException(nameof(purpose));
        if (key.Length > 128) throw new ArgumentOutOfRangeException(nameof(key));
    }

    internal static DbCommand Reservation(DbConnection connection, DbTransaction transaction,
        string qualifiedTable, string purpose, string key, bool shared = false)
    {
        Validate(purpose, key);
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            declare @object int = object_id(@table, N'U');
            if @object is null throw 51000, 'Missing SQL Server reservation table.', 1;
            declare @resource nvarchar(255) = concat(N'orcacore:', @object, N':', @purpose, N':', @key);
            declare @result int;
            exec @result = sys.sp_getapplock @Resource=@resource, @LockMode=@mode,
                @LockOwner=N'Transaction', @LockTimeout=5000;
            if @result < 0
            begin
                declare @message nvarchar(2048) = concat(N'SQL Server transaction lock acquisition failed for ',
                    @purpose, N' (result ', @result, N').');
                throw 51000, @message, 1;
            end
            """;
        Add("table", qualifiedTable);
        Add("purpose", purpose);
        Add("key", key);
        Add("mode", shared ? "Shared" : "Exclusive");
        return command;

        void Add(string name, string value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}
