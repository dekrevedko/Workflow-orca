using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

internal static class SqlServerConversionFixture
{
    internal const string Digest = "ef7eaa4f46504502d892b21d9a4cade29f388cbb19f8c50a4e76791a64cb6e54";

    internal static async Task<Guid> CreateLegacyAsync(string connectionString, string schema, CancellationToken token)
    {
        Assert.Matches("^[a-zA-Z0-9_]+$", schema);
        await using var source = typeof(SqlServerConversionFixture).Assembly
            .GetManifestResourceStream("OrcaCore.Providers.SqlServer.Tests.Legacy045.sql")!;
        using var reader = new StreamReader(source);
        var sql = (await reader.ReadToEndAsync(token)).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(Digest, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"create schema [{schema}]";
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = $"""
            create table [{schema}].orcacore_migrations (
                migration_id nvarchar(200) not null, content_digest char(64) not null,
                applied_at datetimeoffset(7) not null, constraint pk_orcacore_migrations primary key(migration_id)
            );
            insert [{schema}].orcacore_migrations values ('001_initial','{Digest}',sysdatetimeoffset());
            {sql.Replace("{{schema}}", $"[{schema}]", StringComparison.Ordinal)}
            select incarnation from [{schema}].orcacore_execution_store;
            """;
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync(token));
    }
}
