using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using static Evidence;

internal static class Native
{
    internal static string Connect(string server, string database, string? user = null, string? password = null)
    {
        var options = new NpgsqlConnectionStringBuilder(server)
        {
            Database = database,
            Pooling = false,
            Timeout = 10,
            CommandTimeout = 10
        };
        if (user is not null)
        {
            options.Username = user;
            options.Password = password;
        }
        return options.ConnectionString;
    }

    internal static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    internal static async Task<int> ExecuteAsync(string connection, string sql, CancellationToken token)
    {
        await using var data = new NpgsqlConnection(connection);
        await data.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, data);
        return await command.ExecuteNonQueryAsync(token);
    }

    internal static async Task<T> ScalarAsync<T>(string connection, string sql, CancellationToken token)
    {
        await using var data = new NpgsqlConnection(connection);
        await data.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, data);
        return (T)(await command.ExecuteScalarAsync(token)
            ?? throw new InvalidOperationException("Expected native scalar."));
    }

    internal static async Task<string> FrameAsync(string connection, string schema, string phase, CancellationToken token)
    {
        await using var data = new NpgsqlConnection(connection);
        await data.OpenAsync(token);
        var relations = new List<(string Name, bool Sequence)>();
        await using (var catalog = new NpgsqlCommand("""
            select tablename, false from pg_tables where schemaname = @schema
            union all select sequencename, true from pg_sequences where schemaname = @schema
            """, data))
        {
            catalog.Parameters.AddWithValue("schema", schema);
            await using var reader = await catalog.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) relations.Add((reader.GetString(0), reader.GetBoolean(1)));
        }

        var frame = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (name, sequence) in relations)
        {
            var rows = new List<string>();
            var value = sequence ? "jsonb_build_object('last_value', last_value, 'is_called', is_called)::text" : "to_jsonb(t)::text";
            await using var command = new NpgsqlCommand($"select {value} from {Quote(schema)}.{Quote(name)} t", data);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) rows.Add(reader.GetString(0));
            frame.Add(sequence ? $"sequence:{name}" : name, rows.Order(StringComparer.Ordinal).ToArray());
        }
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(frame)));
        Write("native-frame", new { phase, schema, sha256, frame });
        return sha256;
    }

    internal static async Task DrainAsync(string connection, string schema, CancellationToken token)
    {
        var table = Quote(schema);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100), TimeProvider.System);
        do
        {
            var unfinished = await ScalarAsync<long>(connection, $"""
                select (select count(*) from {table}.orcacore_instance_projections where status <> 'Completed')
                  + (select count(*) from {table}.dag_runs where state <> 'Succeeded')
                  + (select count(*) from {table}.orcacore_outbox where state <> 'Dispatched')
                  + (select count(*) from {table}.orcacore_pending_start_intents)
                  + (select count(*) from {table}.orcacore_active_wait_projections)
                  + (select count(*) from {table}.orcacore_timers)
                  + (select count(*) from {table}.dag_run_subscriptions)
                  + (select count(*) from {table}.dag_run_lease_requests where state in ('Waiting','Granted'))
                  + (select count(*) from {table}.orcacore_inbox where state = 'Received')
                """, token);
            if (unfinished == 0)
            {
                var deliveries = await ScalarAsync<long>(connection,
                    $"select count(*) from {table}.orcacore_outbox where kind = 'workflow-lifecycle-v1' and state = 'Dispatched'", token);
                Require(deliveries > 0, "The outbox drain did not acknowledge an actual lifecycle delivery.");
                Write("drained", new { schema, unfinished, lifecycleDeliveries = deliveries });
                return;
            }
        }
        while (await timer.WaitForNextTickAsync(token));
    }

    internal static async Task<string> DockerAsync(string container, CancellationToken token, params string[] args)
    {
        Require(container.Length == 64 && container.All(char.IsAsciiHexDigit), "Expected an owned container identifier.");
        var command = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var part in new[] { "exec", container }.Concat(args)) command.ArgumentList.Add(part);
        using var process = Process.Start(command) ?? throw new InvalidOperationException("Docker command did not start.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            var diagnostic = await error;
            Require(process.ExitCode == 0, $"PostgreSQL utility {args[0]} failed with {process.ExitCode}: {diagnostic}");
            return (await output).Trim();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
