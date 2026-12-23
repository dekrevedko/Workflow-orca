using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

// Caller owns both handles for the entire offline validation and switch. Prefix includes the trailing dot.
internal sealed record OfflineStore(SqlConnection Connection, SqlTransaction Transaction, string Prefix)
{
    internal SqlCommand Command(string sql) => new(sql, Connection, Transaction) { CommandTimeout = 120 };

    // Only provider-owned table and order expressions. Each physical row includes nulls, the original
    // SQL text, binary values and all typed coordinates. Order by an exact unique key for each table.
    internal async Task<byte[]> HashAsync(string table, string orderBy, CancellationToken token)
    {
        await using var command = Command($"""
            select (select item.* for json path,include_null_values,without_array_wrapper)
            from {Prefix}[{table}] item order by {orderBy}
            """);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var size = new byte[8];
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var bytes = Encoding.Unicode.GetBytes(reader.GetString(0));
            BinaryPrimitives.WriteInt64LittleEndian(size, bytes.LongLength);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
        return hash.GetHashAndReset();
    }
}
