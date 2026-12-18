using System.Diagnostics;
using System.Globalization;
using Npgsql;
using OrcaCore;
using OrcaCore.Durable.Hosting;

internal sealed class PilotDatabase(string server, string container)
{
    internal const string Schema = "orca_pilot";
    private readonly int restoreJobs = Environment.GetEnvironmentVariable("ORCA_V1_RESTORE_JOBS") switch
    {
        null or "1" => 1,
        "4" => 4,
        _ => throw new InvalidOperationException("Unexpected restore worker count.")
    };
    private bool Native => container == "windows-local" && OperatingSystem.IsWindows();
    private readonly string archive = container == "windows-local"
        ? Path.GetFullPath($"backup-{Guid.NewGuid():N}.dump")
        : "/tmp/orca-v1-pilot.dump";
    internal string Live => Connection("orca_live");
    internal string Restored => Connection("orca_restored");
    internal string Sink => Connection("orca_sink");

    internal async Task InitializeAsync(CancellationToken token)
    {
        Pilot.Require(Native || (container.Length == 64 && container.All(char.IsAsciiHexDigit)), "Expected an owned pilot server.");
        foreach (var database in new[] { "orca_live", "orca_restored", "orca_sink" })
            await PgAsync(token, "createdb", "-U", "postgres", database);
        await using var live = NpgsqlDataSource.Create(Live);
        await using var create = live.CreateCommand("create schema orca_pilot");
        await create.ExecuteNonQueryAsync(token);
        await using var settings = live.CreateCommand("""
            select current_setting('server_version'), current_setting('max_connections'),
                   current_setting('shared_buffers'), current_setting('fsync'), current_setting('synchronous_commit')
            """);
        await using var row = await settings.ExecuteReaderAsync(token);
        Pilot.Require(await row.ReadAsync(token), "Missing PostgreSQL settings.");
        Pilot.Require(row.GetString(0).StartsWith("17.10", StringComparison.Ordinal), "The reference run requires PostgreSQL 17.10.");
        Pilot.Record("postgresql", new { restoreJobs, version = row.GetString(0), maxConnections = row.GetString(1),
            sharedBuffers = row.GetString(2), fsync = row.GetString(3), synchronousCommit = row.GetString(4) });
    }

    internal async Task DumpAsync(CancellationToken token)
    {
        await using (var live = NpgsqlDataSource.Create(Live))
        await using (var sizes = live.CreateCommand("""
            select pg_database_size(current_database()),
                   pg_total_relation_size('orca_pilot.orcacore_resource_governance_records')
            """))
        await using (var row = await sizes.ExecuteReaderAsync(token))
        {
            Pilot.Require(await row.ReadAsync(token), "Missing database sizes at cut.");
            Pilot.Record("dumpStart", new { databaseBytes = row.GetInt64(0), governanceBytes = row.GetInt64(1),
                compression = "zstd:1" });
        }
        var start = Stopwatch.GetTimestamp();
        await PgAsync(token, "pg_dump", "-U", "postgres", "-d", "orca_live", "--schema", Schema,
            "--format=custom", "--compress=zstd:1", "-f", archive);
        var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        string hash;
        if (Native)
        {
            await using var stream = File.OpenRead(archive);
            hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, token));
        }
        else
        {
            hash = (await PgAsync(token, "sha256sum", archive)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        }
        var bytes = Native ? new FileInfo(archive).Length
            : long.Parse(await PgAsync(token, "stat", "-c", "%s", archive), CultureInfo.InvariantCulture);
        Pilot.Require(hash.Length == 64 && hash.All(char.IsAsciiHexDigit) && bytes > 0, "Invalid archive receipt.");
        Pilot.Record("backup", new { milliseconds, bytes, sha256 = hash });
    }

    internal async Task RestoreAsync(CancellationToken token)
    {
        await using var target = NpgsqlDataSource.Create(Restored);
        await using var probe = target.CreateCommand("select to_regnamespace('orca_pilot') is null");
        Pilot.Require((bool)(await probe.ExecuteScalarAsync(token))!, "Restore target already has an OrcaCore schema.");
        // Parallel restore commits objects separately. The target belongs to this
        // disposable server and stays fenced until pg_restore and the cut checks
        // succeed. On error the runner discards the server without starting workers.
        var mode = restoreJobs == 1 ? "--single-transaction" : "--jobs=4";
        await PgAsync(token, "pg_restore", "-U", "postgres", "-d", "orca_restored", mode, "--exit-on-error", archive);
    }

    private string Connection(string database) => new NpgsqlConnectionStringBuilder(server) { Database = database }.ConnectionString;

    private async Task<string> PgAsync(CancellationToken token, params string[] arguments)
    {
        var command = Native ? Path.Combine(Environment.GetEnvironmentVariable("ORCA_V1_PG_BIN")!, arguments[0] + ".exe") : "docker";
        var start = new ProcessStartInfo(command) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Native)
        {
            var settings = new NpgsqlConnectionStringBuilder(server);
            Pilot.Require(settings.Host == "127.0.0.1", "Native database must use loopback.");
            start.Environment["PGHOST"] = settings.Host;
            start.Environment["PGPORT"] = settings.Port.ToString(CultureInfo.InvariantCulture);
            start.Environment["PGPASSWORD"] = settings.Password;
            foreach (var arg in arguments.Skip(1)) start.ArgumentList.Add(arg);
        }
        else
        {
            foreach (var arg in new[] { "exec", container }.Concat(arguments)) start.ArgumentList.Add(arg);
        }
        using var pg = Process.Start(start) ?? throw new InvalidOperationException("Could not run PostgreSQL administration command.");
        var output = pg.StandardOutput.ReadToEndAsync(token);
        var error = pg.StandardError.ReadToEndAsync(token);
        try
        {
            await pg.WaitForExitAsync(token);
            var diagnostic = await error;
            Pilot.Require(pg.ExitCode == 0, $"{arguments[0]} exited {pg.ExitCode}: {diagnostic}");
            return (await output).Trim();
        }
        finally
        {
            if (!pg.HasExited) pg.Kill(entireProcessTree: true);
        }
    }
}

internal sealed class EffectSink(string connection) : IWorkflowEventDispatcher, IAsyncDisposable
{
    internal const int ReplayNumber = 1_000_000;
    private readonly NpgsqlDataSource data = NpgsqlDataSource.Create(connection);

    internal async Task InitializeAsync(CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            create table pilot_effects (
                event_id text primary key, origin text not null, number int not null, result int not null,
                entered_pid int not null, resumed_pid int not null, attempts int not null);
            create table pilot_ack_gate (allow_ack bool not null);
            insert into pilot_ack_gate values (false);
            """);
        await command.ExecuteNonQueryAsync(token);
    }

    public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent envelope, CancellationToken token)
    {
        var output = envelope.GetPayload(PilotRuntime.Published);
        Pilot.Require(envelope.CorrelationId.Equals(PilotRuntime.Correlation(output.Number)), "Outbound correlation drift.");
        await using var command = data.CreateCommand("""
            insert into pilot_effects (event_id, origin, number, result, entered_pid, resumed_pid, attempts)
            values (@id, @origin, @number, @result, @entered, @resumed, 1)
            on conflict (event_id) do update set attempts = pilot_effects.attempts + 1
            where (pilot_effects.origin, pilot_effects.number, pilot_effects.result, pilot_effects.entered_pid, pilot_effects.resumed_pid)
                = (excluded.origin, excluded.number, excluded.result, excluded.entered_pid, excluded.resumed_pid)
            returning (select allow_ack from pilot_ack_gate)
            """);
        command.Parameters.AddWithValue("id", envelope.EventId.Value);
        command.Parameters.AddWithValue("origin", envelope.OriginInstanceId.Value.ToString());
        command.Parameters.AddWithValue("number", output.Number);
        command.Parameters.AddWithValue("result", output.Value);
        command.Parameters.AddWithValue("entered", output.EnteredPid);
        command.Parameters.AddWithValue("resumed", output.ResumedPid);
        if (await command.ExecuteScalarAsync(token) is not bool canAcknowledge)
            return new WorkflowEventDispatchResult.PermanentFailure(WorkflowEventDispatchFailure.Create("PILOT_EFFECT_MISMATCH"));
        return output.Number == ReplayNumber && !canAcknowledge
            ? new WorkflowEventDispatchResult.RetryableFailure(WorkflowEventDispatchFailure.Create("PILOT_ACK_WITHHELD"))
            : new WorkflowEventDispatchResult.Succeeded();
    }

    internal async Task<IReadOnlyList<Effect>> ReadAsync(CancellationToken token)
    {
        await using var command = data.CreateCommand("select event_id, origin, number, result, entered_pid, resumed_pid, attempts from pilot_effects order by number, event_id");
        await using var reader = await command.ExecuteReaderAsync(token);
        var effects = new List<Effect>();
        while (await reader.ReadAsync(token))
            effects.Add(new Effect(reader.GetString(0), reader.GetString(1),
                new Output(reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)), reader.GetInt32(6)));
        return effects;
    }

    internal async Task AllowAcknowledgementAsync(CancellationToken token)
    {
        await using var command = data.CreateCommand("update pilot_ack_gate set allow_ack = true");
        Pilot.Require(await command.ExecuteNonQueryAsync(token) == 1, "Invalid acknowledgement gate.");
    }

    public ValueTask DisposeAsync() => data.DisposeAsync();
}

internal sealed record Effect(string EventId, string Origin, Output Output, int Attempts);
