using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Testcontainers.MsSql;
using Xunit;
using static OrcaCore.ProviderCertification.ProviderDatabaseRestartCertification;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
public sealed class SqlServerDatabaseRestartTests
{
    [Fact]
    public async Task DatabaseCrash_RetainsStoreAndFencesLiveOldClaimant()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5)); var token = deadline.Token;
        await using var volume = new VolumeBuilder().WithName("p04-sql-" + Guid.NewGuid().ToString("N")).Build();
        await volume.CreateAsync(token);
        await using var network = new NetworkBuilder().WithName("p04-sql-net-" + Guid.NewGuid().ToString("N")).Build();
        await network.CreateAsync(token);
        await using var database = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").WithPassword("OrcaCore!123")
            .WithNetwork(network).WithNetworkAliases("p04-db").WithVolumeMount(volume, "/var/opt/mssql").Build();
        await database.StartAsync(token);
        await using var route = new ContainerBuilder("alpine/socat:1.8.1.3").WithNetwork(network).WithPortBinding(1433, true)
            .WithCommand("-d", "-d", "tcp-listen:1433,fork,reuseaddr", "tcp-connect:p04-db:1433,connect-timeout=1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1433)).Build();
        await route.StartAsync(token); var port = route.GetMappedPublicPort(1433);
        var routedMaster = new SqlConnectionStringBuilder(database.GetConnectionString()) { DataSource = route.Hostname + "," + port, Pooling = false, ConnectRetryCount = 0 }.ConnectionString;
        await using (var connection = new SqlConnection(routedMaster))
        {
            await connection.OpenAsync(token);
            await using var command = new SqlCommand("create database p04_durable; create database p04_wrong", connection); await command.ExecuteNonQueryAsync(token);
        }
        const string schema = "p04";
        var connectionString = new SqlConnectionStringBuilder(routedMaster) { InitialCatalog = "p04_durable" }.ConnectionString;
        var tag = "p04-writer-" + Guid.NewGuid().ToString("N");
        var writerConnection = new SqlConnectionStringBuilder(connectionString) { ApplicationName = tag }.ConnectionString;
        await Marker(connectionString, Guid.NewGuid(), token);
        var wrongConnection = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "p04_wrong" }.ConnectionString;
        await Marker(wrongConnection, Guid.NewGuid(), token);
        var diagnosticOptions = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 30, ConnectRetryCount = 0 };
        var originalIdentity = await Identity(connectionString, token); var reconnected = await Identity(diagnosticOptions.ConnectionString, token); var wrong = await Identity(wrongConnection, token);
        IdentityControls(originalIdentity, reconnected, wrong);
        var documents = new SqlServerStateDocumentStore(writerConnection, schema); await documents.InitializeAsync(token);
        var originalA = new SqlServerWorkflowStore(documents, TimeProvider.System);
        var governance = new SqlServerResourceGovernanceStore(documents);
        using var scenario = new Scenario(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(connectionString, schema)));
        await scenario.SeedAsync(originalA, governance, token);
        async Task<SortedDictionary<string, string[]>> Frame()
        { await using var connection = new SqlConnection(connectionString); return await ProviderNativeFaultCertification.FrameAsync(connection, schema, true, token); }
        var before = await Frame(); scenario.Claimed(before, true, 1); var clientBefore = scenario.Alive(); scenario.AssertCandidateAbsent(before);
        var commands = new List<DockerCommand>(); var inspectedBefore = await InspectAsync(database.Id, commands, token);
        var routeBefore = await InspectAsync(route.Id, commands, token);
        var networkId = inspectedBefore.GetProperty("networks").GetProperty(network.Name).GetProperty("NetworkID").GetString()!;
        Assert.NotEqual(database.Id, route.Id); DatabaseAlias(inspectedBefore, network.Name, networkId, "p04-db");
        var mount = Assert.Single(inspectedBefore.GetProperty("mounts").EnumerateArray(), m => m.GetProperty("Destination").GetString() == "/var/opt/mssql");
        Assert.Equal(volume.Name, mount.GetProperty("Name").GetString());
        await using var controller = new SqlConnection(connectionString); await controller.OpenAsync(token);
        var key = "p04-cut-" + Guid.NewGuid().ToString("N");
        async Task<object?> Sql(string sql, CancellationToken? cancellation = null)
        { await using var command = new SqlCommand(sql, controller); return await command.ExecuteScalarAsync(cancellation ?? token); }
        var holder = Convert.ToInt32(await Sql("select @@spid"));
        Assert.True(Convert.ToInt32(await Sql($"declare @r int; exec @r=sp_getapplock @Resource='{key}', @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=0; select @r")) >= 0);
        var prior = before["orcacore_provider_state"].Select(s => JsonSerializer.Deserialize<JsonElement>(s)).Single(d => d.GetProperty("state_key").GetString() == "workflow").GetProperty("state_revision").GetInt64();
        await Sql($"""
            create trigger [{schema}].[p04_cut] on [{schema}].[orcacore_provider_state] after insert,update as
            begin
              set nocount on;
              if app_name()='{tag}' and exists(select 1 from inserted i join deleted d on i.state_key=d.state_key
                where i.state_key='workflow' and d.state_revision={prior} and i.state_revision={prior + 1}
                  and charindex('{scenario.Candidate.StreamId.InstanceId}',i.payload_json)>0)
              begin
                declare @r int;
                exec @r=sp_getapplock @Resource='{key}', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=120000;
                if @r<0 throw 51004,'P04 native cut lock not acquired',1;
              end
            end
            """);
        using var writerStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? pending = null; var killed = false; var crashProved = false; var killAttempted = false; var restarted = false; var userDatabaseReady = false; var trigger = true;
        object? stage = null;
        try
        {
            pending = Append();
            while (true)
            {
                await using var sample = new SqlCommand($"""
                    select r.session_id,t.transaction_id,r.blocking_session_id,r.wait_type,l.resource_description,ib.event_info
                    from sys.dm_exec_requests r join sys.dm_exec_sessions s on s.session_id=r.session_id
                    join sys.dm_tran_session_transactions t on t.session_id=r.session_id
                    join sys.dm_tran_locks l on l.request_session_id=r.session_id and l.resource_type='APPLICATION' and l.request_status='WAIT'
                    cross apply sys.dm_exec_input_buffer(r.session_id,r.request_id) ib
                    where s.program_name=@tag and r.blocking_session_id={holder} and r.wait_type like 'LCK_M_%'
                    """, controller);
                sample.Parameters.AddWithValue("@tag", tag);
                await using var reader = await sample.ExecuteReaderAsync(token);
                if (await reader.ReadAsync(token))
                {
                    var spid = Convert.ToInt32(reader.GetValue(0)); var transaction = reader.GetInt64(1);
                    var resource = reader.GetString(4); var statement = reader.GetString(5);
                    Assert.Contains(key[..Math.Min(32, key.Length)], resource, StringComparison.Ordinal);
                    Assert.Contains("orcacore_provider_state", statement, StringComparison.Ordinal);
                    Assert.True(spid > 0 && spid != holder && transaction > 0); Assert.False(await reader.ReadAsync(token));
                    stage = new { tag, spid, transaction, holder, resource, statement, priorRevision = prior, requiredStagedRevision = prior + 1, intended = scenario.Candidate }; break;
                }
                if (pending.IsCompleted) { await pending; throw new InvalidOperationException("P04 SQL native staged writer was not reached."); }
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
            killAttempted = true;
            commands.Add(await DockerAsync(["kill", "--signal=KILL", database.Id], token)); killed = true;
            var stopped = await InspectAsync(database.Id, commands, token);
            Assert.False(stopped.GetProperty("state").GetProperty("Running").GetBoolean()); Assert.Equal(137, stopped.GetProperty("state").GetProperty("ExitCode").GetInt32());
            crashProved = true;
            var routeDuring = await InspectAsync(route.Id, commands, token);
            var clientDuring = scenario.Alive();
            var outage = Assert.IsType<SqlException>(await Record.ExceptionAsync(async () =>
            { await using var connection = new SqlConnection(diagnosticOptions.ConnectionString); await connection.OpenAsync(token); }));
            TestContext.Current.TestOutputHelper!.WriteLine("P04_OUTAGE_DIAGNOSTIC=" + outage);
            TestContext.Current.TestOutputHelper!.WriteLine("P04_OUTAGE_ERRORS=" + string.Join(";", outage.Errors.Cast<SqlError>().Select(e => $"{e.Number}/{e.Class}/{e.State}/{e.Message}")));
            Assert.DoesNotContain(outage.Errors.Cast<SqlError>(), e => e.Number == -2);
            Assert.True(outage.Number is 53 or 233 or 10054 or 10061 || CleanEndOfStream(outage, writer: false), "[P04.NativeTransport] The stopped engine requires a native connection/transport failure.");
            NoTimeout(outage);
            var native = Assert.IsType<SqlException>(await Record.ExceptionAsync(() => pending));
            TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_DIAGNOSTIC=" + native);
            TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_ERRORS=" + string.Join(";", native.Errors.Cast<SqlError>().Select(e => $"{e.Number}/{e.Class}/{e.State}/{e.Message}")));
            Assert.DoesNotContain(native.Errors.Cast<SqlError>(), e => e.Number is -2 or 51004);
            Assert.True(native.Number is 53 or 233 or 10054 or 10061 or 596 || CleanEndOfStream(native, writer: true), "[P04.NativeTransport] The killed writer requires an actual primary native connection/transport failure.");
            NoTimeout(native);
            await database.StartAsync(token); restarted = true; Assert.Equal(port, route.GetMappedPublicPort(1433));
            Assert.Equal(connectionString, new SqlConnectionStringBuilder(database.GetConnectionString()) { DataSource = route.Hostname + "," + port, InitialCatalog = "p04_durable", Pooling = false, ConnectRetryCount = 0 }.ConnectionString);
            var recovery = await WaitDatabaseOnline(connectionString, token);
            var recoverySamples = recovery.Samples;
            var afterIdentity = recovery.Identity; userDatabaseReady = true; BootChanged(originalIdentity, afterIdentity); SameStore(originalIdentity, afterIdentity);
            var inspectedAfter = await InspectAsync(database.Id, commands, token);
            var routeAfter = await InspectAsync(route.Id, commands, token);
            RetainedDocker(inspectedBefore, stopped, inspectedAfter, "/var/opt/mssql");
            RetainedRoute(routeBefore, routeDuring, routeAfter, network.Name, networkId, "p04-db", 1433);
            DatabaseAlias(inspectedAfter, network.Name, networkId, "p04-db");
            var retainedMount = Assert.Single(inspectedAfter.GetProperty("mounts").EnumerateArray(), m => m.GetProperty("Destination").GetString() == "/var/opt/mssql");
            Assert.Equal(mount.GetRawText(), retainedMount.GetRawText());
            var after = await Frame(); ProviderNativeFaultCertification.EqualFrame(before, after);
            // The killed controller session is never reused to release its lock/SPID.
            await using (var fresh = new SqlConnection(connectionString))
            { await fresh.OpenAsync(token); await using var drop = new SqlCommand($"drop trigger [{schema}].[p04_cut]", fresh); await drop.ExecuteNonQueryAsync(token); trigger = false; }
            var coldB = new SqlServerWorkflowStore(new(connectionString, schema), TimeProvider.System);
            var recovered = await scenario.RecoverAsync(originalA, coldB, Frame, true, token);
            Emit(new { provider = "SqlServer", schedule = "DatabaseCrash", originalIdentity, reconnected, wrong, afterIdentity,
                inspectedBefore, stopped, inspectedAfter, commands, stage, before, after, recovered, port, recoverySamples,
                clientBefore, clientDuring, clientMode = "InProcessProviderObject",
                routeBefore, routeDuring, routeAfter, routeEndpoint = new { host = route.Hostname, port, internalPort = 1433, networkId = networkId, networkName = network.Name, targetAlias = "p04-db" },
                diagnosticMode = new { diagnosticOptions.ConnectTimeout, diagnosticOptions.ConnectRetryCount, diagnosticOptions.Pooling },
                outageType = outage.GetType().FullName, outageDiagnostic = outage.ToString(), nativeFailure = native.ToString(),
                outageInnerExceptionType = outage.InnerException?.GetType().FullName, writerInnerExceptionType = native.InnerException?.GetType().FullName,
                outageErrors = outage.Errors.Cast<SqlError>().Select(e => new { e.Number, e.Class, e.State, e.Message }),
                writerErrors = native.Errors.Cast<SqlError>().Select(e => new { e.Number, e.Class, e.State, e.Message }) });
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                if (!crashProved && pending is { IsCompleted: false })
                {
                    await writerStop.CancelAsync();
                    try { await pending.WaitAsync(cleanup.Token); }
                    catch (OperationCanceledException) when (writerStop.IsCancellationRequested) { }
                    catch (SqlException) { }
                }
                if (!killed)
                {
                    var current = killAttempted ? await InspectAsync(database.Id, commands, cleanup.Token) : inspectedBefore;
                    if (current.GetProperty("state").GetProperty("Running").GetBoolean())
                        await Sql($"exec sp_releaseapplock @Resource='{key}', @LockOwner='Session'", cleanup.Token);
                }
            }
            finally
            {
                try
                {
                    if (pending is not null)
                    {
                        try { await pending.WaitAsync(cleanup.Token); }
                        catch (OperationCanceledException) when (writerStop.IsCancellationRequested) { }
                        catch (SqlException) { }
                    }
                }
                finally
                {
                    if (trigger && (!killed || restarted && userDatabaseReady))
                    {
                        await using var fresh = new SqlConnection(connectionString); await fresh.OpenAsync(cleanup.Token);
                        await using var drop = new SqlCommand($"drop trigger if exists [{schema}].[p04_cut]", fresh); await drop.ExecuteNonQueryAsync(cleanup.Token);
                    }
                }
            }
            GC.KeepAlive(originalA);
        }
        async Task Append() => Assert.True((await originalA.AppendAsync(scenario.Candidate, writerStop.Token)).IsSuccess);
    }

    // Linux SqlClient reports a peer-closed socket as number 0 rather than a Winsock number.
    private static bool CleanEndOfStream(SqlException error, bool writer) =>
        error is { Number: 0, Class: 20, State: 0, Errors.Count: 1, InnerException: null } &&
        error.Errors[0].Message == (writer
            ? "A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 2 - Connection was terminated)"
            : "A connection was successfully established with the server, but then an error occurred during the pre-login handshake. (provider: TCP Provider, error: 0 - Success)");
    private static void NoTimeout(Exception error)
    {
        var pending = new Stack<Exception>(); pending.Push(error);
        while (pending.TryPop(out var selected))
        {
            Assert.False(selected is TimeoutException or OperationCanceledException);
            if (selected is System.Net.Sockets.SocketException socket) Assert.NotEqual(System.Net.Sockets.SocketError.TimedOut, socket.SocketErrorCode);
            if (selected is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (selected.InnerException is { } inner) pending.Push(inner);
        }
    }
    private static async Task Marker(string connectionString, Guid marker, CancellationToken token)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new SqlCommand("create schema p04", connection); await command.ExecuteNonQueryAsync(token);
        command.CommandText = "create table p04.p04_store_identity(marker uniqueidentifier primary key); insert into p04.p04_store_identity values(@marker)";
        command.Parameters.AddWithValue("@marker", marker); await command.ExecuteNonQueryAsync(token);
    }
    private static async Task<NativeIdentity> Identity(string connectionString, CancellationToken token)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new SqlCommand("select convert(nvarchar(40),sqlserver_start_time,127),convert(nvarchar(128),@@servername),db_name(),(select convert(nvarchar(36),database_guid) from sys.database_recovery_status where database_id=db_id()),(select convert(nvarchar(36),marker) from p04.p04_store_identity),@@spid,convert(nvarchar(4000),@@version) from sys.dm_os_sys_info", connection);
        await using var reader = await command.ExecuteReaderAsync(token); Assert.True(await reader.ReadAsync(token));
        return new("SqlServer", reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), Convert.ToInt32(reader.GetValue(5)), reader.GetString(6));
    }
    private static async Task<(NativeIdentity Identity, string[] Samples)> WaitDatabaseOnline(string connectionString, CancellationToken token)
    {
        var samples = new List<string>();
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        while (true)
        {
            await using var connection = new SqlConnection(master); await connection.OpenAsync(token);
            await using var command = new SqlCommand("select state_desc from sys.databases where name=N'p04_durable'", connection);
            var state = (string?)await command.ExecuteScalarAsync(token); samples.Add(state ?? "MISSING");
            if (state == "ONLINE")
            {
                try { return (await Identity(connectionString, token), samples.ToArray()); }
                catch (SqlException error) when (error.Errors.Cast<SqlError>().Any(e => e.Number == 4060))
                {
                    samples.Add("NativeLogin:" + string.Join(',', error.Errors.Cast<SqlError>().Select(e => e.Number)));
                    TestContext.Current.TestOutputHelper!.WriteLine("P04_RECOVERING_DATABASE=" + error.Message);
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, token);
        }
    }
}
