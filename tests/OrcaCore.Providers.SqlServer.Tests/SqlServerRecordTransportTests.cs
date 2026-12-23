using System.Data;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerRecordTransportTests(SqlServerContainerFixture database)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-698")]
    public async Task StartRecords_RoundTripExactlyAndMalformedBatchRollsBack(bool compressed)
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync();
        var table = $"[{documents.Schema}].orcacore_workflow_records";
        var key = new string('x', 4100) + "Å/e\u0301/汉/🚀";
        var identity = new StartedWorkflowIdempotencyRecord(key, InstanceId.Parse(Guid.NewGuid().ToString()),
            DefinitionId.New(), DefinitionVersion.Initial, "plan", new string('p', 9000) + "☂  ");
        var other = identity with { IdempotencyKey = key + " ", ContractDigest = "é " };
        var batch = WorkflowRecord.Json(new[] { identity, other }.Select(binding => new
        {
            item = new WorkflowRecord("start", binding.IdempotencyKey, WorkflowRecord.Json(binding), binding.InstanceId.Value)
        }));

        await using var db = new SqlConnection(database.ConnectionString);
        await db.OpenAsync(token);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(token);

        // Exercise the candidate parameter conversion and the start columns
        // of the existing OPENJSON writer without replacing the provider.
        async Task<int> InsertAsync(string value)
        {
            const string unpack = "declare @changes nvarchar(max)=convert(nvarchar(max),decompress(@batch)); ";
            await using var command = new SqlCommand((compressed ? unpack : "") + $"""
                insert {table}(family,key_digest,key_text,instance_id,destination,payload_json)
                select v.family,hashbytes('SHA2_256',v.key_text),v.key_text,v.instance_id,v.destination,v.payload_json
                from openjson(@changes) c cross apply openjson(c.value) with (
                    family varchar(20) '$.item.family',key_text nvarchar(max) '$.item.key',
                    instance_id uniqueidentifier '$.item.instance',destination nvarchar(max) '$.item.destination',
                    payload_json nvarchar(max) '$.item.payload') v;
                """, db, tx);
            if (compressed)
            {
                using var bytes = new MemoryStream();
                using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
                    gzip.Write(Encoding.Unicode.GetBytes(value));
                command.Parameters.Add("@batch", SqlDbType.VarBinary, -1).Value = bytes.ToArray();
            }
            else
                command.Parameters.Add("@changes", SqlDbType.NVarChar, -1).Value = value;
            return await command.ExecuteNonQueryAsync(token);
        }

        Assert.Equal(2, await InsertAsync(batch));
        await using var select = new SqlCommand($"""
            select key_text, key_digest, datalength(key_text), instance_id, destination, payload_json
            from {table} where family='start' order by datalength(key_text)
            """, db, tx);
        await using (var rows = await select.ExecuteReaderAsync(token))
        {
            foreach (var expected in new[] { identity, other })
            {
                Assert.True(await rows.ReadAsync(token));
                Assert.Equal(expected.IdempotencyKey, rows.GetString(0));
                Assert.Equal(WorkflowRecord.Digest(expected.IdempotencyKey), Convert.ToHexString(rows.GetFieldValue<byte[]>(1)));
                Assert.Equal((long)Encoding.Unicode.GetByteCount(expected.IdempotencyKey), rows.GetInt64(2));
                Assert.Equal(expected.InstanceId.Value, rows.GetGuid(3));
                Assert.True(rows.IsDBNull(4));
                Assert.Equal(WorkflowRecord.Json(expected), rows.GetString(5));
                Assert.Equal(expected, WorkflowRecord.Parse<StartedWorkflowIdempotencyRecord>(rows.GetString(5)));
            }
            Assert.False(await rows.ReadAsync(token));
        }

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertAsync("[{"));
        Assert.Equal(13609, error.Number);
        await tx.RollbackAsync(token);
        await using var observer = new SqlConnection(database.ConnectionString);
        await observer.OpenAsync(token);
        await using var count = new SqlCommand($"select count(*) from {table} where family='start'", observer);
        Assert.Equal(0, await count.ExecuteScalarAsync(token));
    }
}
