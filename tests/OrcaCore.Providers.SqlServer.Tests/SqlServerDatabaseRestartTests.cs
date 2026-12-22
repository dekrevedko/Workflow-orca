using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;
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
        var lifetime = new FixtureLifetime();
        await lifetime.RunAsync(() => ExecuteCrashAsync(lifetime));
    }

    private static async Task ExecuteCrashAsync(FixtureLifetime lifetime)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5)); var token = deadline.Token;
        var volume = lifetime.OwnAsync("volume", new VolumeBuilder().WithName("p04-sql-" + Guid.NewGuid().ToString("N")).Build());
        await volume.CreateAsync(token);
        var network = lifetime.OwnAsync("network", new NetworkBuilder().WithName("p04-sql-net-" + Guid.NewGuid().ToString("N")).Build());
        await network.CreateAsync(token);
        var database = lifetime.OwnAsync("database", new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").WithPassword("OrcaCore!123")
            .WithNetwork(network).WithNetworkAliases("p04-db").WithVolumeMount(volume, "/var/opt/mssql").Build());
        await database.StartAsync(token);
        var route = lifetime.OwnAsync("route", new ContainerBuilder("alpine/socat:1.8.1.3").WithNetwork(network).WithPortBinding(1433, true)
            .WithCommand("-d", "-d", "tcp-listen:1433,fork,reuseaddr", "tcp-connect:p04-db:1433,connect-timeout=1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1433)).Build());
        await route.StartAsync(token); var port = route.GetMappedPublicPort(1433);
        var routedMaster = new SqlConnectionStringBuilder(database.GetConnectionString()) { DataSource = route.Hostname + "," + port, Pooling = false, ConnectRetryCount = 0 }.ConnectionString;
        await using (var connection = new SqlConnection(routedMaster))
        {
            await connection.OpenAsync(token);
            await using var command = new SqlCommand("create database p04_durable; create database p04_wrong", connection); await command.ExecuteNonQueryAsync(token);
        }
        const string schema = "p04";
        var connectionString = new SqlConnectionStringBuilder(routedMaster) { InitialCatalog = "p04_durable" }.ConnectionString;
        var tag = "p04-writer-" + Guid.NewGuid().ToString("N"); lifetime.Tag = tag;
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
        var scenario = lifetime.OwnSync("scenario", new Scenario(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(connectionString, schema))));
        await scenario.SeedAsync(originalA, governance, token);
        async Task<SortedDictionary<string, string[]>> Frame()
        {
            await using var connection = new SqlConnection(connectionString);
            var frame = await ProviderNativeFaultCertification.FrameAsync(connection, schema, true, token);
            frame.Add("p04_store_identity", await ProviderInitializationFaultCertification.RowsAsync(
                connection, "select marker from dbo.p04_store_identity", schema, token));
            frame.Add("orcacore_worker_turn", await ProviderInitializationFaultCertification.RowsAsync(connection,
                "select convert(bigint,current_value) high_water from sys.sequences where schema_id=schema_id(@schema) and name='orcacore_worker_turn'",
                schema, token));
            return frame;
        }
        var before = await Frame(); scenario.Claimed(before, true, 1); var clientBefore = scenario.Alive(); scenario.AssertCandidateAbsent(before);
        var commands = new List<DockerCommand>(); var inspectedBefore = await InspectAsync(database.Id, commands, token);
        var routeBefore = await InspectAsync(route.Id, commands, token);
        var networkId = inspectedBefore.GetProperty("networks").GetProperty(network.Name).GetProperty("NetworkID").GetString()!;
        Assert.NotEqual(database.Id, route.Id); DatabaseAlias(inspectedBefore, network.Name, networkId, "p04-db");
        var mount = Assert.Single(inspectedBefore.GetProperty("mounts").EnumerateArray(), m => m.GetProperty("Destination").GetString() == "/var/opt/mssql");
        Assert.Equal(volume.Name, mount.GetProperty("Name").GetString());
        var controller = lifetime.OwnAsync("controller", new SqlConnection(connectionString)); await controller.OpenAsync(token);
        var key = "p04-cut-" + Guid.NewGuid().ToString("N");
        async Task<object?> Sql(string sql, CancellationToken? cancellation = null)
        { await using var command = new SqlCommand(sql, controller); return await command.ExecuteScalarAsync(cancellation ?? token); }
        var holder = Convert.ToInt32(await Sql("select @@spid"));
        Assert.True(Convert.ToInt32(await Sql($"declare @r int; exec @r=sp_getapplock @Resource='{key}', @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=0; select @r")) >= 0);
        var prior = scenario.Candidate.ExpectedVersion.Value;
        var firstEvent = scenario.Candidate.Events[0].EventId.Value;
        Assert.Equal(0, prior);
        await Sql($"""
            create trigger [{schema}].[p04_cut] on [{schema}].[orcacore_stream_events] after insert as
            begin
              set nocount on;
              if app_name()='{tag}' and exists(select 1 from inserted i
                where i.instance_id='{scenario.Candidate.StreamId.InstanceId}' and i.stream_version={prior + 1}
                  and i.event_type=N'WorkflowStartedEvent' and json_value(i.payload,'$.eventId')='{firstEvent}')
              begin
                declare @r int;
                exec @r=sp_getapplock @Resource='{key}', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=120000;
                if @r<0 throw 51004,'P04 native cut lock not acquired',1;
              end
            end
            """);
        var writerStop = lifetime.OwnLate("writer-cancellation", CancellationTokenSource.CreateLinkedTokenSource(token));
        Task? pending = null; var killed = false; var crashProved = false; var killAttempted = false; var restarted = false; var userDatabaseReady = false; var trigger = true;
        Task<Exception?>? observedWriter = null;
        var writerDiagnostics = lifetime.OwnLate("writer-diagnostics", new WriterDiagnostics(tag, schema, scenario.Candidate.StreamId.InstanceId.Value, firstEvent));
        object? stage = null; var normalWriterReceiptPrinted = false;
        async Task JoinWriter(CancellationToken cancellation)
        {
            if (observedWriter is null) return;
            lifetime.WriterError = await observedWriter.WaitAsync(cancellation); lifetime.WriterJoined = true;
        }
        lifetime.BeforeDispose = async () =>
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await lifetime.Step("cancel-unproved-writer", async () =>
            {
                if (!crashProved && pending is { IsCompleted: false })
                { await writerStop.CancelAsync(); await JoinWriter(cleanup.Token); }
            });
            await lifetime.Step("join-original-writer", () => JoinWriter(cleanup.Token));
            if (pending is not null && !lifetime.WriterJoined)
            {
                // Never release a live controller lock while an unjoined writer could proceed.
                await lifetime.DisposeNamed("database");
                using var lastJoin = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await lifetime.Step("join-after-engine-disposal", () => JoinWriter(lastJoin.Token));
            }
            await lifetime.Step("release-live-controller-lock", async () =>
            {
                if (!killed && (pending is null || lifetime.WriterJoined))
                {
                    var current = killAttempted ? await InspectAsync(database.Id, commands, cleanup.Token) : inspectedBefore;
                    if (current.GetProperty("state").GetProperty("Running").GetBoolean())
                        await Sql($"exec sp_releaseapplock @Resource='{key}', @LockOwner='Session'", cleanup.Token);
                }
            });
            await lifetime.Step("drop-cut-trigger", async () =>
            {
                if (trigger && (!killed || restarted && userDatabaseReady))
                {
                    await using var fresh = new SqlConnection(connectionString); await fresh.OpenAsync(cleanup.Token);
                    await using var drop = new SqlCommand($"drop trigger if exists [{schema}].[p04_cut]", fresh); await drop.ExecuteNonQueryAsync(cleanup.Token);
                }
            });
            GC.KeepAlive(originalA);
        };
        lifetime.BeforeLateDispose = () =>
        {
            lifetime.WriterCancellationRequested = writerStop.IsCancellationRequested;
            lifetime.DiagnosticsThroughJoin = lifetime.WriterJoined;
            if (!normalWriterReceiptPrinted)
                TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_FALLBACK_OBSERVATION=" + JsonSerializer.Serialize(new
                {
                    stage = lifetime.Stage, tag, writerStarted = pending is not null, lifetime.WriterJoined,
                    outcome = lifetime.WriterJoined ? lifetime.WriterError?.ToString() ?? "<successful append>" : "<unjoined or not started>",
                    writerCancellationRequested = writerStop.IsCancellationRequested, diagnosticOnly = true,
                    commandDiagnostics = writerDiagnostics.Receipt()
                }));
            return Task.CompletedTask;
        };
        {
            lifetime.Stage = "writer-staging";
            pending = Append(); observedWriter = ObserveWriter(pending); lifetime.WriterStarted = true;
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
                    Assert.Contains($"insert [{schema}].orcacore_stream_events", statement, StringComparison.Ordinal);
                    Assert.True(spid > 0 && spid != holder && transaction > 0); Assert.False(await reader.ReadAsync(token));
                    stage = new { tag, spid, transaction, holder, resource, statement, expectedVersion = prior, stagedVersion = prior + 1, firstEvent, intended = scenario.Candidate }; break;
                }
                if (pending.IsCompleted) { await pending; throw new InvalidOperationException("P04 SQL native staged writer was not reached."); }
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
            lifetime.Stage = "engine-crash";
            killAttempted = true;
            commands.Add(await DockerAsync(["kill", "--signal=KILL", database.Id], token)); killed = true;
            var stopped = await InspectAsync(database.Id, commands, token);
            Assert.False(stopped.GetProperty("state").GetProperty("Running").GetBoolean()); Assert.Equal(137, stopped.GetProperty("state").GetProperty("ExitCode").GetInt32());
            crashProved = true;
            var routeDuring = await InspectAsync(route.Id, commands, token);
            var clientDuring = scenario.Alive();
            lifetime.Stage = "outage-probe";
            var outage = Assert.IsType<SqlException>(await Record.ExceptionAsync(async () =>
            { await using var connection = new SqlConnection(diagnosticOptions.ConnectionString); await connection.OpenAsync(token); }));
            TestContext.Current.TestOutputHelper!.WriteLine("P04_OUTAGE_DIAGNOSTIC=" + outage);
            TestContext.Current.TestOutputHelper!.WriteLine("P04_OUTAGE_ERRORS=" + string.Join(";", outage.Errors.Cast<SqlError>().Select(e => $"{e.Number}/{e.Class}/{e.State}/{e.Message}")));
            Assert.DoesNotContain(outage.Errors.Cast<SqlError>(), e => e.Number == -2);
            Assert.True(outage.Number is 53 or 233 or 10054 or 10061 || CleanEndOfStream(outage, writer: false), "[P04.NativeTransport] The stopped engine requires a native connection/transport failure.");
            NoTimeout(outage);
            lifetime.Stage = "writer-outcome";
            var writerOutcome = await observedWriter; lifetime.WriterError = writerOutcome; lifetime.WriterJoined = true;
            TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_DIAGNOSTIC=" + (writerOutcome?.ToString() ?? "<successful append>"));
            TestContext.Current.TestOutputHelper!.WriteLine("P04_WRITER_COMMAND_DIAGNOSTICS=" + JsonSerializer.Serialize(writerDiagnostics.Receipt(writerOutcome)));
            normalWriterReceiptPrinted = true;
            var native = Assert.IsType<SqlException>(writerOutcome);
            Assert.NotEqual(Guid.Empty, native.ClientConnectionId);
            Assert.True(writerDiagnostics.IsSameCommandError(native), "[P04.WriteCleanup] Primary must be the observed native command error.");
            var cleanup = Assert.IsType<SqlServerWriteLifetime.CleanupDiagnostics>(SqlServerWriteLifetime.GetCleanupDiagnostics(native));
            var writeCleanup = new
            {
                tag, clientConnectionId = native.ClientConnectionId,
                primary = new { innerType = native.InnerException?.GetType().FullName,
                    errors = native.Errors.Cast<SqlError>().Select(e => new { number = e.Number, @class = e.Class, state = e.State, message = e.Message }).ToArray() },
                schemaVersion = cleanup.SchemaVersion, transactionAttempted = cleanup.TransactionAttempted,
                connectionAttempted = cleanup.ConnectionAttempted, reportingFailure = cleanup.ReportingFailure,
                failures = cleanup.Failures.Select(row => new
                {
                    phase = row.Phase, type = row.Error.GetType().FullName, message = row.Error.Message,
                    innerType = row.Error.InnerException?.GetType().FullName, stack = row.Error.StackTrace
                }).ToArray()
            };
            TestContext.Current.TestOutputHelper!.WriteLine("P04_SQL_WRITE_CLEANUP=" + JsonSerializer.Serialize(writeCleanup));
            Assert.Equal(1, cleanup.SchemaVersion);
            Assert.True(cleanup.TransactionAttempted && cleanup.ConnectionAttempted);
            Assert.Null(cleanup.ReportingFailure);
            Assert.True(cleanup.Failures.Count <= 1, "[P04.WriteCleanup] Unexpected cleanup failures.");
            foreach (var failure in cleanup.Failures)
            {
                Assert.Equal("transaction", failure.Phase);
                var secondary = failure.Error;
                var rollbackNre = secondary.GetType() == typeof(NullReferenceException);
                if (rollbackNre)
                {
                    Assert.True(CleanEndOfStream(native, writer: true), "[P04.WriteCleanup] Rollback NRE requires the exact measured Linux primary.");
                    Assert.Equal("Object reference not set to an instance of an object.", secondary.Message);
                }
                else
                {
                    Assert.IsType<InvalidOperationException>(secondary);
                    Assert.Equal("Invalid operation. The connection is closed.", secondary.Message);
                }
                Assert.Null(secondary.InnerException);
                var expectedFrames = new List<string>();
                if (!rollbackNre) expectedFrames.Add("Microsoft.Data.SqlClient.SqlInternalConnectionTds.ValidateConnectionForExecute(SqlCommand command)");
                expectedFrames.AddRange(["Microsoft.Data.SqlClient.SqlInternalTransaction.Rollback()",
                    "Microsoft.Data.SqlClient.SqlInternalTransaction.Dispose(Boolean disposing)",
                    "Microsoft.Data.SqlClient.SqlInternalTransaction.Dispose()",
                    "Microsoft.Data.SqlClient.SqlTransaction.Dispose(Boolean disposing)", "System.Data.Common.DbTransaction.DisposeAsync()"]);
                var actualFrames = Regex.Matches(secondary.StackTrace ?? string.Empty, @"(?m)^\s+at ([^\r\n]+)")
                    .Select(match => match.Groups[1].Value).ToArray();
                Assert.Equal(expectedFrames, actualFrames.Take(expectedFrames.Count));
                Assert.True(actualFrames.Length > expectedFrames.Count &&
                    actualFrames[expectedFrames.Count].StartsWith("OrcaCore.Providers.SqlServer.Internal.SqlServerWriteLifetime.", StringComparison.Ordinal) &&
                    actualFrames[expectedFrames.Count].Contains('('), "[P04.WriteCleanup] Missing production lifetime frame.");
            }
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
            var after = await Frame(); AssertCrashFrame(before, after);
            // The killed controller session is never reused to release its lock/SPID.
            await using (var fresh = new SqlConnection(connectionString))
            { await fresh.OpenAsync(token); await using var drop = new SqlCommand($"drop trigger [{schema}].[p04_cut]", fresh); await drop.ExecuteNonQueryAsync(token); trigger = false; }
            var coldB = new SqlServerWorkflowStore(new(connectionString, schema), TimeProvider.System);
            lifetime.Stage = "cold-recovery";
            var recovered = await scenario.RecoverAsync(originalA, coldB, Frame, true, token);
            Emit(new { provider = "SqlServer", schedule = "DatabaseCrash", originalIdentity, reconnected, wrong, afterIdentity,
                inspectedBefore, stopped, inspectedAfter, commands, stage, before, after, recovered, port, recoverySamples,
                clientBefore, clientDuring, clientMode = "InProcessProviderObject",
                routeBefore, routeDuring, routeAfter, routeEndpoint = new { host = route.Hostname, port, internalPort = 1433, networkId = networkId, networkName = network.Name, targetAlias = "p04-db" },
                diagnosticMode = new { diagnosticOptions.ConnectTimeout, diagnosticOptions.ConnectRetryCount, diagnosticOptions.Pooling },
                outageType = outage.GetType().FullName, outageDiagnostic = outage.ToString(), nativeFailure = native.ToString(),
                outageInnerExceptionType = outage.InnerException?.GetType().FullName, writerInnerExceptionType = native.InnerException?.GetType().FullName,
                outageErrors = outage.Errors.Cast<SqlError>().Select(e => new { e.Number, e.Class, e.State, e.Message }),
                writerErrors = native.Errors.Cast<SqlError>().Select(e => new { e.Number, e.Class, e.State, e.Message }),
                writerCommandDiagnostics = writerDiagnostics.Receipt(native), writeCleanup });
            lifetime.Stage = "complete";
        }
        async Task Append() => Assert.True((await originalA.AppendAsync(scenario.Candidate, writerStop.Token)).IsSuccess);
    }

    private static async Task<Exception?> ObserveWriter(Task pending)
    {
        try { await pending; return null; }
        catch (Exception error) { return error; }
    }

    [Theory]
    [InlineData("Success")]
    [InlineData("Primary")]
    [InlineData("Cleanup")]
    [InlineData("Dual")]
    [InlineData("Cancellation")]
    public async Task FixtureLifetime_PreservesFailureAndAttemptsEveryDisposal(string mode)
    {
        var lifetime = new FixtureLifetime();
        var disposed = new List<string>();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Exception primary = mode == "Cancellation" ? new OperationCanceledException(cancelled.Token) : new InvalidOperationException("P04 primary probe");
        var inner = new IOException("P04 inner cleanup probe"); var outer = new IOException("P04 outer cleanup probe");
        var cleanupFails = mode is "Cleanup" or "Dual" or "Cancellation";
        var error = await Record.ExceptionAsync(() => lifetime.RunAsync(() =>
        {
            lifetime.OwnAsync("outer", new DisposalProbe(() => { disposed.Add("outer"); if (cleanupFails) throw outer; }));
            lifetime.OwnAsync("inner", new DisposalProbe(() => { disposed.Add("inner"); if (cleanupFails) throw inner; }));
            if (mode is "Primary" or "Dual" or "Cancellation") ThrowPrimaryProbe(primary);
            return Task.CompletedTask;
        }));
        Assert.Equal(new[] { "inner", "outer" }, disposed);
        if (mode == "Success") Assert.Null(error);
        else if (mode == "Cleanup") Assert.Same(inner, error);
        else
        {
            Assert.Same(primary, error);
            Assert.Contains(nameof(ThrowPrimaryProbe), error!.StackTrace!, StringComparison.Ordinal);
        }
        if (cleanupFails)
        {
            Assert.Equal(2, lifetime.CleanupErrors.Count);
            Assert.Same(inner, lifetime.CleanupErrors[0]); Assert.Same(outer, lifetime.CleanupErrors[1]);
        }
        else Assert.Empty(lifetime.CleanupErrors);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowPrimaryProbe(Exception error) => throw error;

    private sealed class DisposalProbe(Action dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { dispose(); return ValueTask.CompletedTask; }
    }

    // This owns test-controller resources only. The real provider's transaction lifetime is unchanged.
    private sealed class FixtureLifetime
    {
        private readonly List<Owned> resources = [];
        private readonly List<(string Phase, Exception Error)> failures = [];
        private readonly List<object> actions = [];
        private ExceptionDispatchInfo? primary;
        internal string Stage { get; set; } = "setup";
        internal string? Tag { get; set; }
        internal bool WriterStarted { get; set; }
        internal bool WriterJoined { get; set; }
        internal Exception? WriterError { get; set; }
        internal bool WriterCancellationRequested { get; set; }
        internal bool DiagnosticsThroughJoin { get; set; }
        internal Func<Task>? BeforeDispose { get; set; }
        internal Func<Task>? BeforeLateDispose { get; set; }
        internal IReadOnlyList<Exception> CleanupErrors => failures.Select(f => f.Error).ToArray();
        internal T OwnAsync<T>(string name, T resource) where T : IAsyncDisposable
        { resources.Add(new(name, () => resource.DisposeAsync().AsTask(), false)); return resource; }
        internal T OwnSync<T>(string name, T resource) where T : IDisposable
        { resources.Add(new(name, () => { resource.Dispose(); return Task.CompletedTask; }, false)); return resource; }
        internal T OwnLate<T>(string name, T resource) where T : IDisposable
        { resources.Add(new(name, () => { resource.Dispose(); return Task.CompletedTask; }, true)); return resource; }
        internal async Task Step(string phase, Func<Task> action)
        {
            try { await action(); actions.Add(new { phase, succeeded = true }); }
            catch (Exception error)
            {
                failures.Add((phase, error)); actions.Add(new { phase, succeeded = false });
                try { TestContext.Current.TestOutputHelper!.WriteLine("P04_CLEANUP_FAILURE=" + JsonSerializer.Serialize(new { phase, error = error.ToString() })); }
                catch (Exception logging) { failures.Add(("cleanup-failure-output", logging)); }
            }
        }
        internal async Task DisposeNamed(string name)
        {
            var resource = resources.Single(r => r.Name == name);
            if (resource.Attempted) return;
            resource.Attempted = true;
            await Step("dispose:" + name, async () => { await resource.Dispose(); resource.Succeeded = true; });
        }
        internal async Task RunAsync(Func<Task> body)
        {
            try { await body(); }
            catch (Exception error) { primary = ExceptionDispatchInfo.Capture(error); }
            if (BeforeDispose is not null) await Step("native-controller-cleanup", BeforeDispose);
            foreach (var resource in resources.Where(r => !r.Late).Reverse()) await DisposeNamed(resource.Name);
            if (BeforeLateDispose is not null) await Step("writer-final-observation", BeforeLateDispose);
            foreach (var resource in resources.Where(r => r.Late).Reverse()) await DisposeNamed(resource.Name);
            try
            {
                TestContext.Current.TestOutputHelper!.WriteLine("P04_SQL_FINAL_CLEANUP=" + JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, stage = Stage, tag = Tag, writerStarted = WriterStarted, writerJoined = WriterJoined,
                    writerOutcome = !WriterStarted ? "NotStarted" : !WriterJoined ? "Unjoined" : WriterError is null ? "Succeeded" : "Failed",
                    writerErrorType = WriterError?.GetType().FullName, writerCancellationRequested = WriterCancellationRequested,
                    diagnosticsThroughJoin = DiagnosticsThroughJoin,
                    primaryErrorType = primary?.SourceException.GetType().FullName,
                    resources = resources.Select(r => new { name = r.Name, attempted = r.Attempted, succeeded = r.Succeeded }),
                    failures = failures.Select(f => new { phase = f.Phase, error = f.Error.ToString() }), actions
                }));
            }
            catch (Exception error) { failures.Add(("final-cleanup-output", error)); }
            if (primary is not null) primary.Throw();
            if (failures.Count != 0) ExceptionDispatchInfo.Capture(failures[0].Error).Throw();
        }
        private sealed class Owned(string name, Func<Task> dispose, bool late)
        {
            internal string Name { get; } = name;
            internal Func<Task> Dispose { get; } = dispose;
            internal bool Late { get; } = late;
            internal bool Attempted { get; set; }
            internal bool Succeeded { get; set; }
        }
    }

    // Passive native-command telemetry. Never substitutes a command error for the outward append outcome.
    private sealed class WriterDiagnostics : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string tag, schema, firstEvent;
        private readonly Guid instance;
        private string? submittedEvents;
        private readonly IDisposable all;
        private readonly ConcurrentQueue<IDisposable> subscriptions = new();
        private readonly ConcurrentDictionary<Guid, SqlCommand> matched = new();
        private readonly ConcurrentQueue<CommandObservation> observations = new();
        private readonly ConcurrentQueue<string> observerErrors = new();
        private int sequence;
        internal WriterDiagnostics(string tag, string schema, Guid instance, string firstEvent)
        { this.tag = tag; this.schema = schema; this.instance = instance; this.firstEvent = firstEvent; all = DiagnosticListener.AllListeners.Subscribe(this); }
        void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "SqlClientDiagnosticListener")
                subscriptions.Enqueue(listener.Subscribe(this, name => name == SqlClientCommandBefore.Name || name == SqlClientCommandError.Name || name == SqlClientCommandAfter.Name));
        }
        void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> value)
        {
            try
            {
                if (value.Value is SqlClientCommandBefore before)
                {
                    var command = before.Command;
                    if (command.Connection is null || new SqlConnectionStringBuilder(command.Connection.ConnectionString).ApplicationName != tag ||
                        !command.CommandText.Contains($"insert [{schema}].orcacore_stream_events", StringComparison.Ordinal) ||
                        !command.Parameters.Contains("@id") || !Equals(command.Parameters["@id"].Value, instance) ||
                        !command.Parameters.Contains("@prior") || !Equals(command.Parameters["@prior"].Value, 0L) ||
                        !command.Parameters.Contains("@events") || command.Parameters["@events"].Value is not string payload) return;
                    using var events = JsonDocument.Parse(payload);
                    using var first = JsonDocument.Parse(events.RootElement[0].GetProperty("payload").GetString()!);
                    if (first.RootElement.GetProperty("eventId").GetString() != firstEvent ||
                        first.RootElement.GetProperty("instanceId").GetGuid() != instance) return;
                    submittedEvents = payload;
                    matched.TryAdd(before.OperationId, command);
                    observations.Enqueue(new(Interlocked.Increment(ref sequence), "Before", before.OperationId, before.ConnectionId, before.TransactionId,
                        RuntimeHelpers.GetHashCode(command), command.CommandText, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), null, true));
                }
                else if (value.Value is SqlClientCommandError error && matched.TryGetValue(error.OperationId, out var command))
                    observations.Enqueue(new(Interlocked.Increment(ref sequence), "Error", error.OperationId, error.ConnectionId, error.TransactionId,
                        RuntimeHelpers.GetHashCode(error.Command), null, null, error.Exception, ReferenceEquals(command, error.Command)));
                else if (value.Value is SqlClientCommandAfter after && matched.TryGetValue(after.OperationId, out var completed))
                    observations.Enqueue(new(Interlocked.Increment(ref sequence), "After", after.OperationId, after.ConnectionId, after.TransactionId,
                        RuntimeHelpers.GetHashCode(after.Command), null, null, null, ReferenceEquals(completed, after.Command)));
            }
            catch (Exception error) { observerErrors.Enqueue(error.GetType().FullName + ": " + error.Message); }
        }
        public void OnCompleted() { }
        public void OnError(Exception error) => observerErrors.Enqueue(error.GetType().FullName + ": " + error.Message);
        internal bool IsSameCommandError(Exception error) => observations.Any(row => row.Stage == "Error" &&
            row.OperationId != Guid.Empty && row.SameCommand && ReferenceEquals(row.Error, error));
        internal object Receipt(Exception? primary = null) => new
        {
            diagnosticOnly = true, tag, instance, submittedEvents, observerErrors = observerErrors.ToArray(), observations = observations.Select(row => new
            {
                row.Sequence, row.Stage, row.OperationId, row.ConnectionId, row.TransactionId, row.CommandIdentity, row.Statement, row.PayloadSha256, row.SameCommand,
                correlated = row.OperationId != Guid.Empty && row.SameCommand,
                sameWriterError = row.Error is not null && ReferenceEquals(row.Error, primary),
                errorType = row.Error?.GetType().FullName, error = row.Error?.ToString(),
                native = row.Error is SqlException sql ? new { sql.ClientConnectionId, errors = sql.Errors.Cast<SqlError>().Select(e => new { e.Number, e.Class, e.State, e.Message }) } : null
            }).ToArray()
        };
        public void Dispose() { all.Dispose(); while (subscriptions.TryDequeue(out var subscription)) subscription.Dispose(); }
        private sealed record CommandObservation(int Sequence, string Stage, Guid OperationId, Guid? ConnectionId, long? TransactionId,
            int CommandIdentity, string? Statement, string? PayloadSha256, Exception? Error, bool SameCommand);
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
        // This independent physical-database witness is outside the provider-owned schema.
        await using var command = new SqlCommand("create table dbo.p04_store_identity(marker uniqueidentifier primary key); insert into dbo.p04_store_identity values(@marker)", connection);
        command.Parameters.AddWithValue("@marker", marker); await command.ExecuteNonQueryAsync(token);
    }
    private static async Task<NativeIdentity> Identity(string connectionString, CancellationToken token)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(token);
        await using var command = new SqlCommand("select convert(nvarchar(40),sqlserver_start_time,127),convert(nvarchar(128),@@servername),db_name(),(select convert(nvarchar(36),database_guid) from sys.database_recovery_status where database_id=db_id()),(select convert(nvarchar(36),marker) from dbo.p04_store_identity),@@spid,convert(nvarchar(4000),@@version) from sys.dm_os_sys_info", connection);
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
