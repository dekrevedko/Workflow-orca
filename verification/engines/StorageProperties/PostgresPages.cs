using System.Text.Json;
using Npgsql;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.PostgreSql;

internal static class PostgresPages
{
    internal static async Task CompareAsync(string connection, CancellationToken token)
    {
        await using var data = NpgsqlDataSource.Create(connection);
        await using var store = new PostgreSqlWorkflowStore(data);
        await store.InitializeAsync(token);
        var ids = Enumerable.Range(1, 259).Select(i => InstanceId.Parse(
            new Guid(i, 0, 0, new byte[8]).ToString())).ToArray();
        await using var insert = data.CreateCommand("""
            insert into orcacore_checkpoints(instance_id,stream_version,content_type,payload,
                last_step_path,continue_as_new_generation,definition_id,definition_version,status)
            select id, n, 'test', convert_to(n::text,'UTF8'), 'step-' || n, 1, id, 1, 'Running'
            from unnest($1::uuid[]) with ordinality as r(id,n) where n % 7 <> 0
            """);
        insert.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids.Select(i => i.Value).ToArray() });
        await insert.ExecuteNonQueryAsync(token);
        foreach (var page in ids.Reverse().Chunk(128))
        {
            var found = (await store.LoadCheckpointsAsync(page, token)).ToDictionary(c => c.InstanceId);
            foreach (var id in page)
            {
                var single = await store.LoadCheckpointAsync(id, token);
                if (found.Remove(id, out var row) != single.HasValue ||
                    (single.HasValue && JsonSerializer.Serialize(row) != JsonSerializer.Serialize(single.Value)))
                    throw new InvalidDataException("Scalar and batched PostgreSQL checkpoints differ");
            }
            if (found.Count != 0) throw new InvalidDataException("Extra checkpoint");
        }
        Console.WriteLine("259 PostgreSQL lookups matched across three pages");
    }
}
