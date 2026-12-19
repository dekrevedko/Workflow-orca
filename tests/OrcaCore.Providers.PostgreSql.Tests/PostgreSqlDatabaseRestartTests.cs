using System.Net.Sockets;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;
using static OrcaCore.ProviderCertification.ProviderDatabaseRestartCertification;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDatabaseRestartTests
{
    [Fact]
    public async Task DatabaseCrash_RetainsStoreAndFencesLiveOldClaimant()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4)); var token = deadline.Token;
        await using var volume = new VolumeBuilder().WithName("p04-pg-" + Guid.NewGuid().ToString("N")).Build();
        await volume.CreateAsync(token);
        await using var network = new NetworkBuilder().WithName("p04-pg-net-" + Guid.NewGuid().ToString("N")).Build();
        await network.CreateAsync(token);
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("p04_durable")
            .WithUsername("orcacore").WithPassword("orcacore").WithNetwork(network).WithNetworkAliases("p04-db")
            .WithCommand(new OverwriteEnumerable<string>(["-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on"]))
            .WithVolumeMount(volume, "/var/lib/postgresql/data").Build();
        await database.StartAsync(token);
        await using var route = new ContainerBuilder("alpine/socat:1.8.1.3").WithNetwork(network).WithPortBinding(5432, true)
            .WithCommand("-d", "-d", "tcp-listen:5432,fork,reuseaddr", "tcp-connect:p04-db:5432,connect-timeout=1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5432)).Build();
        await route.StartAsync(token); var port = route.GetMappedPublicPort(5432);
        var connectionString = new NpgsqlConnectionStringBuilder(database.GetConnectionString()) { Host = route.Hostname, Port = port, Pooling = false }.ConnectionString;
        var durabilityBefore = await Durability(connectionString, token);
        TestContext.Current.TestOutputHelper!.WriteLine("P04_DURABILITY_BEFORE=" + durabilityBefore.GetRawText());
        RequireDurability(durabilityBefore);
        var tag = "p04-writer-" + Guid.NewGuid().ToString("N");
        var writerConnection = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = tag }.ConnectionString;
        var marker = Guid.NewGuid();
        await Marker(connectionString, marker, token);
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("create database p04_wrong", connection); await command.ExecuteNonQueryAsync(token);
        }
        var wrongConnection = new NpgsqlConnectionStringBuilder(connectionString) { Database = "p04_wrong" }.ConnectionString;
        await Marker(wrongConnection, Guid.NewGuid(), token);
        var originalIdentity = await Identity(connectionString, token);
        var diagnosticOptions = new NpgsqlConnectionStringBuilder(connectionString)
        { SslMode = SslMode.Disable, GssEncryptionMode = GssEncryptionMode.Disable, Timeout = 30, CommandTimeout = 30 };
        var reconnected = await Identity(diagnosticOptions.ConnectionString, token); var wrong = await Identity(wrongConnection, token);
        IdentityControls(originalIdentity, reconnected, wrong);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writerStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var armed = false;
        ProviderCommitBatch? selected = null;
        var options = new PostgreSqlWorkflowStoreOptions { BeforeCommitAsync = async (context, _) =>
        {
            if (!armed) return;
            Assert.Equal(selected!.StreamId, context.StreamId);
            Assert.Equal(0, context.ExpectedVersion.Value); Assert.Equal(3, context.NewVersion.Value);
            Assert.Equal(3, context.EventCount); Assert.Equal(1, context.OutboxRecordCount);
            reached.TrySetResult(); await release.Task.WaitAsync(writerStop.Token);
        }};
        await using var originalA = new PostgreSqlWorkflowStore(writerConnection, options: options); await originalA.InitializeAsync(token);
        await using var source = NpgsqlDataSource.Create(connectionString);
        var governance = new PostgreSqlResourceGovernanceStore(source); await governance.InitializeAsync(token);
        // DDL precedes the committed workflow/governance seed; it cannot flush the seed to hide an asynchronous commit.
        await TraceWriterDurability(connectionString, tag, token);
        using var scenario = new Scenario(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(connectionString, "public")));
        await scenario.SeedAsync(originalA, governance, token);
        selected = scenario.Candidate;
        async Task<SortedDictionary<string, string[]>> Frame()
        { await using var connection = new NpgsqlConnection(connectionString); return await ProviderNativeFaultCertification.FrameAsync(connection, "public", false, token); }
        var before = await Frame(); scenario.Claimed(before, false, 1); var clientBefore = scenario.Alive(); scenario.AssertCandidateAbsent(before);
        var commands = new List<DockerCommand>();
        var inspectedBefore = await InspectAsync(database.Id, commands, token);
        var routeBefore = await InspectAsync(route.Id, commands, token);
        var networkId = inspectedBefore.GetProperty("networks").GetProperty(network.Name).GetProperty("NetworkID").GetString()!;
        Assert.NotEqual(database.Id, route.Id); DatabaseAlias(inspectedBefore, network.Name, networkId, "p04-db");
        var mount = Assert.Single(inspectedBefore.GetProperty("mounts").EnumerateArray(), m => m.GetProperty("Destination").GetString() == "/var/lib/postgresql/data");
        Assert.Equal(volume.Name, mount.GetProperty("Name").GetString());
        Task? pending = null;
        var crashProved = false;
        object? stage = null;
        try
        {
            armed = true;
            pending = Append(); await reached.Task.WaitAsync(token);
            await using (var observer = new NpgsqlConnection(connectionString))
            {
                await observer.OpenAsync(token);
                await using var sample = new NpgsqlCommand("select a.pid,a.backend_xid::text,a.state,a.query from pg_stat_activity a where a.application_name=@tag and a.state='idle in transaction'", observer);
                sample.Parameters.AddWithValue("tag", tag);
                await using var reader = await sample.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                var pid = reader.GetInt32(0); var xid = reader.GetString(1); var state = reader.GetString(2); var statement = reader.GetString(3);
                Assert.True(pid > 0 && long.Parse(xid, System.Globalization.CultureInfo.InvariantCulture) > 0);
                Assert.False(await reader.ReadAsync(token));
                var writerDurability = await WriterDurability(database, scenario.Candidate, tag, pid, xid, token);
                stage = new { tag, pid, xid, state, statement, writerDurability, intended = scenario.Candidate };
            }
            commands.Add(await DockerAsync(["kill", "--signal=KILL", database.Id], token));
            var stopped = await InspectAsync(database.Id, commands, token);
            Assert.False(stopped.GetProperty("state").GetProperty("Running").GetBoolean()); Assert.Equal(137, stopped.GetProperty("state").GetProperty("ExitCode").GetInt32());
            crashProved = true;
            var routeDuring = await InspectAsync(route.Id, commands, token);
            var clientDuring = scenario.Alive();
            // Resume the pending commit while the server is confirmed dead.
            // The independent route probe can spend longer in DNS than the
            // provider's ten-second append budget. A timeout is not crash evidence.
            release.TrySetResult();
            var native = Assert.IsAssignableFrom<NpgsqlException>(await Record.ExceptionAsync(() => pending));
            TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_DIAGNOSTIC=" + native);
            var writerCause = WriterFailure(native);
            armed = false;
            var outage = Assert.IsAssignableFrom<NpgsqlException>(await Record.ExceptionAsync(async () =>
            { await using var connection = new NpgsqlConnection(diagnosticOptions.ConnectionString); await connection.OpenAsync(token); }));
            TestContext.Current.TestOutputHelper!.WriteLine("P04_OUTAGE_DIAGNOSTIC=" + outage);
            var routeLog = await route.GetLogsAsync(ct: token);
            TestContext.Current.TestOutputHelper!.WriteLine("P04_ROUTE_DIAGNOSTIC=" + routeLog.Stderr);
            var socket = Transport(outage);
            await database.StartAsync(token); Assert.Equal(port, route.GetMappedPublicPort(5432));
            Assert.Equal(connectionString, new NpgsqlConnectionStringBuilder(database.GetConnectionString()) { Host = route.Hostname, Port = port, Pooling = false }.ConnectionString);
            var afterIdentity = await Identity(connectionString, token); BootChanged(originalIdentity, afterIdentity); SameStore(originalIdentity, afterIdentity);
            var inspectedAfter = await InspectAsync(database.Id, commands, token);
            var routeAfter = await InspectAsync(route.Id, commands, token);
            RetainedDocker(inspectedBefore, stopped, inspectedAfter, "/var/lib/postgresql/data");
            RetainedRoute(routeBefore, routeDuring, routeAfter, network.Name, networkId, "p04-db", 5432);
            DatabaseAlias(inspectedAfter, network.Name, networkId, "p04-db");
            var retainedMount = Assert.Single(inspectedAfter.GetProperty("mounts").EnumerateArray(), m => m.GetProperty("Destination").GetString() == "/var/lib/postgresql/data");
            Assert.Equal(mount.GetRawText(), retainedMount.GetRawText());
            var after = await Frame(); AssertCrashFrame(before, after);
            var durabilityAfter = await Durability(connectionString, token); RequireDurability(durabilityAfter);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var drop = new NpgsqlCommand("drop trigger p04_durability on orcacore_timers; drop function p04_durability()", connection);
                await drop.ExecuteNonQueryAsync(token);
            }
            await using var coldB = new PostgreSqlWorkflowStore(connectionString); // after the raw crash-only comparison
            var recovered = await scenario.RecoverAsync(originalA, coldB, Frame, false, token);
            Emit(new { provider = "PostgreSql", schedule = "DatabaseCrash", originalIdentity, reconnected, wrong, afterIdentity,
                inspectedBefore, stopped, inspectedAfter, commands, stage, before, after, clientBefore, clientDuring, clientMode = "InProcessProviderObject",
                routeBefore, routeDuring, routeAfter, routeEndpoint = new { host = route.Hostname, port, internalPort = 5432, networkId = networkId, networkName = network.Name, targetAlias = "p04-db" },
                diagnosticMode = new { ssl = diagnosticOptions.SslMode.ToString(), gss = diagnosticOptions.GssEncryptionMode.ToString(), diagnosticOptions.Pooling, diagnosticOptions.Timeout, diagnosticOptions.CommandTimeout },
                outageType = outage.GetType().FullName, outageCause = socket.GetType().FullName, outageDiagnostic = outage.ToString(), nativeFailure = native.ToString(), writerCause = writerCause.GetType().FullName,
                writerType = native.GetType().FullName, writerServerDiagnostic = native is PostgresException server ? new { server.SqlState, server.Severity, server.InvariantSeverity, server.MessageText, innerExceptionType = server.InnerException?.GetType().FullName } : null,
                durabilityBefore, durabilityAfter, recovered,
                stableEndpoint = connectionString.Replace("Password=orcacore", "Password=<fixture>", StringComparison.Ordinal), port });
        }
        finally
        {
            armed = false;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                if (!crashProved && pending is { IsCompleted: false })
                {
                    await writerStop.CancelAsync();
                    try { await pending.WaitAsync(cleanup.Token); }
                    catch (OperationCanceledException) when (writerStop.IsCancellationRequested) { }
                    catch (NpgsqlException) { }
                }
            }
            finally
            {
                release.TrySetResult();
                if (pending is not null)
                {
                    try { await pending.WaitAsync(cleanup.Token); }
                    catch (OperationCanceledException) when (writerStop.IsCancellationRequested) { }
                    catch (NpgsqlException) { }
                }
            }
            GC.KeepAlive(originalA);
        }
        async Task Append() => Assert.True((await originalA.AppendAsync(scenario.Candidate, writerStop.Token)).IsSuccess);
    }

    private static Exception WriterFailure(NpgsqlException error)
    {
        if (error is not PostgresException server) return Transport(error);
        Assert.Equal("57P01", server.SqlState); Assert.Equal("FATAL", server.Severity); Assert.Equal("FATAL", server.InvariantSeverity);
        Assert.Equal("terminating connection due to unexpected postmaster exit", server.MessageText); Assert.Null(server.InnerException);
        return server;
    }
    private static async Task<JsonElement> Durability(string connectionString, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("select json_build_object('session',pg_backend_pid(),'boot',pg_postmaster_start_time()::text,'database',current_database(),'fsync',current_setting('fsync'),'fullPageWrites',current_setting('full_page_writes'),'synchronousCommit',current_setting('synchronous_commit'))::text", connection);
        using var document = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(token))!);
        return document.RootElement.Clone();
    }
    private static void RequireDurability(JsonElement sample) => Assert.True(
        sample.GetProperty("fsync").GetString() == "on" && sample.GetProperty("fullPageWrites").GetString() == "on" && sample.GetProperty("synchronousCommit").GetString() == "on",
        "[P04.DurabilitySettings] The actual server/session must acknowledge durable WAL writes: " + sample.GetRawText());
    private static async Task TraceWriterDurability(string connectionString, string tag, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand($"""
            create function p04_durability() returns trigger language plpgsql as $$ begin
              if current_setting('application_name')='{tag}' then
                raise log 'P04_WRITER_DURABILITY=%', json_build_object(
                  'tag',current_setting('application_name'),'pid',pg_backend_pid(),'xid',pg_current_xact_id()::text,
                  'instance',new.instance_id,'timer',new.timer_id,
                  'fsync',current_setting('fsync'),'fullPageWrites',current_setting('full_page_writes'),'synchronousCommit',current_setting('synchronous_commit'));
              end if; return new; end $$;
            create trigger p04_durability after insert on orcacore_timers for each row execute function p04_durability();
            """, connection);
        await command.ExecuteNonQueryAsync(token);
    }
    private static async Task<object> WriterDurability(Testcontainers.PostgreSql.PostgreSqlContainer database, ProviderCommitBatch candidate,
        string tag, int pid, string xid, CancellationToken token)
    {
        const string marker = "P04_WRITER_DURABILITY=";
        while (true)
        {
            var logs = await database.GetLogsAsync(ct: token);
            var samples = new List<(string Line, JsonElement Values)>();
            foreach (var line in logs.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var index = line.IndexOf(marker, StringComparison.Ordinal);
                if (index < 0 || index + marker.Length >= line.Length || line[index + marker.Length] != '{') continue;
                using var document = JsonDocument.Parse(line[(index + marker.Length)..]);
                var values = document.RootElement;
                if (values.GetProperty("instance").GetString() == candidate.StreamId.InstanceId.ToString()) samples.Add((line, values.Clone()));
            }
            Assert.True(samples.Count <= 1, "[P04.WriterDurability] Multiple native writer setting records for the staged candidate.");
            if (samples.Count == 1)
            {
                var sample = samples[0]; RequireDurability(sample.Values);
                Assert.Equal(tag, sample.Values.GetProperty("tag").GetString()); Assert.Equal(pid, sample.Values.GetProperty("pid").GetInt32());
                Assert.Equal(xid, sample.Values.GetProperty("xid").GetString());
                Assert.Equal(Assert.Single(candidate.TimerSchedules).TimerId.ToString(), sample.Values.GetProperty("timer").GetString());
                Assert.Contains("[" + pid + "]", sample.Line, StringComparison.Ordinal);
                TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_DURABILITY_OBSERVED=" + sample.Line);
                return new { containerId = database.Id, rawLine = sample.Line, values = sample.Values };
            }
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
        }
    }
    private static async Task Marker(string connectionString, Guid marker, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("create table p04_store_identity(marker uuid primary key); insert into p04_store_identity values(@marker)", connection);
        command.Parameters.AddWithValue("marker", marker); await command.ExecuteNonQueryAsync(token);
    }
    private static async Task<NativeIdentity> Identity(string connectionString, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("select pg_postmaster_start_time()::text,(pg_control_system()).system_identifier::text,current_database(),(select oid::text from pg_database where datname=current_database()),(select marker::text from p04_store_identity),pg_backend_pid(),version()", connection);
        await using var reader = await command.ExecuteReaderAsync(token); Assert.True(await reader.ReadAsync(token));
        return new("PostgreSql", reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6));
    }
}
