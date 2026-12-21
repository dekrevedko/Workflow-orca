using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
#if ORCACORE_POSTGRESQL_DAG_STORE
using Npgsql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed partial class DagRunSqlVerificationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private PostgreSqlWorkflowStore store = null!;
    private string ConnectionString => container.GetConnectionString();
    private const string Schema = "public";
    private DbConnection Connect() => new NpgsqlConnection(ConnectionString);

    public async ValueTask InitializeAsync()
    {
        await container.StartAsync(Token);
        store = new PostgreSqlWorkflowStore(ConnectionString);
        await store.InitializeAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await store.DisposeAsync();
        await container.DisposeAsync();
    }
#else
using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed partial class DagRunSqlVerificationTests(SqlServerContainerFixture container) : IAsyncLifetime
{
    private SqlServerWorkflowStore store = null!;
    private string ConnectionString => container.ConnectionString;
    private string Schema { get; } = SqlServerContainerFixture.CreateSchemaName();
    private DbConnection Connect() => new SqlConnection(ConnectionString);

    public async ValueTask InitializeAsync() =>
        store = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(Schema), TimeProvider.System);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
#endif

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed record Target(Guid Incarnation, Guid Run, long Version, string Digest);

    [Fact]
    public async Task DryRun_MatchesEveryCommittedPrefixIncludingPresentNullAndAbsentOutputs()
    {
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select incarnation from {Schema}.orcacore_execution_store";
        var incarnation = (Guid)(await command.ExecuteScalarAsync(Token))!;
        await DagRunCertification.ExerciseSqlPrefixesAsync(store, async checkpoint =>
        {
            var report = await VerifyAsync(new(incarnation, checkpoint.RunId, checkpoint.StreamVersion.Value,
                checkpoint.Sha256));
            Assert.Equal(DagVerificationStatus.Verified, report.Status);
            Assert.Equal(64, report.Plan!.Length);
        }, Token);
    }

    [Fact]
    public async Task DryRun_BindsEveryProjectionAndLeavesDamagedRowsUntouched()
    {
        // Includes failed mapping, dependency closure, present-null input and a grouped terminal join.
        await DagRunCertification.FailureClosureAndTerminalAsync(store, Token);
        var target = await ReadTargetAsync();
        var stream = WorkflowStreamId.ForDagRun(target.Run);
        var healthy = await VerifyAsync(target);
        Assert.Equal(DagVerificationStatus.Verified, healthy.Status);
        Assert.NotNull(healthy.Plan);
        Assert.Equal(healthy, await VerifyAsync(target));
        await AssertCommandAsync(target, healthy, 0);

        await ChangeAsync(target, $"update {Schema}.dag_run_nodes set input_bytes=@bytes where run_id=@id and ordinal=2");
        var changed = await VerifyAsync(target);
        Assert.Equal("nodes", changed.Reason);
        Assert.NotEqual(healthy.Plan, changed.Plan);
        // A second mismatch in the same run must not reuse a plan for a different observed node set.
        await ChangeAsync(target, $"delete from {Schema}.dag_run_nodes where run_id=@id and ordinal=1");
        var missing = await VerifyAsync(target);
        Assert.Equal("nodes", missing.Reason);
        Assert.NotEqual(changed.Plan, missing.Plan);
        Assert.True((await store.LoadDagRunCheckpointAsync(stream, Token)).HasValue);

        await ChangeAsync(target, $"update {Schema}.dag_runs set checkpoint_payload=@bytes where run_id=@id");
        var damaged = await VerifyAsync(target);
        Assert.Equal(DagVerificationStatus.ProjectionMismatch, damaged.Status);
        Assert.Equal("checkpoint-and-nodes", damaged.Reason);
        Assert.NotNull(damaged.Plan);
        Assert.NotEqual(missing.Plan, damaged.Plan);
        await AssertCommandAsync(target, damaged, 1);
        Assert.Equal(damaged, await VerifyAsync(target));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadDagRunCheckpointAsync(stream, Token));

        await ChangeAsync(target, $"update {Schema}.dag_runs set input_payload=@bytes where run_id=@id");
        var metadata = await VerifyAsync(target);
        Assert.Equal(DagVerificationStatus.ConflictingEvidence, metadata.Status);
        Assert.Null(metadata.Plan);
    }

    [Fact]
    public async Task DryRun_CannotCertifyAnIntactCheckpointOverMissingOrConflictingHistory()
    {
        // Also exercise cancellation, integrity quarantine and poison reconciliation.
        await DagRunCertification.CancellationAndIntegrityAsync(store, Token);
        var target = await ReadTargetAsync();
        Assert.Equal(DagVerificationStatus.Verified, (await VerifyAsync(target)).Status);
        Assert.Equal(DagVerificationStatus.ConflictingEvidence,
            (await VerifyAsync(target with { Incarnation = Guid.NewGuid() })).Status);
        Assert.Null((await VerifyAsync(target with { Version = target.Version - 1 })).Plan);
        Assert.Null((await VerifyAsync(target with { Run = Guid.NewGuid() })).Plan);

        var digest = new string('0', 64);
        await ChangeAsync(target, $"update {Schema}.dag_runs set checkpoint_sha256='{digest}' where run_id=@id");
        Assert.Equal("untrusted-head", (await VerifyAsync(target)).Reason);
        Assert.Equal("head-digest", (await VerifyAsync(target with { Digest = digest })).Reason);
        await ChangeAsync(target, $"update {Schema}.dag_runs set checkpoint_sha256='{target.Digest}' where run_id=@id");

        await ChangeAsync(target, $"update {Schema}.dag_run_operations set result_version=6 where run_id=@id and result_version=7");
        Assert.Equal(DagVerificationStatus.UnverifiableHistory, (await VerifyAsync(target)).Status);
        await ChangeAsync(target, $"update {Schema}.dag_run_operations set result_version=7 where run_id=@id and result_version=6");
        await ChangeAsync(target, $"delete from {Schema}.dag_run_events where run_id=@id and stream_version=7");
        var tail = await VerifyAsync(target);
        Assert.Equal("incomplete-history", tail.Reason);
        Assert.Equal(7, tail.Version);
        Assert.Null(tail.Plan);
        await AssertCommandAsync(target, tail, 2);

        await ChangeAsync(target, $"delete from {Schema}.dag_run_events where run_id=@id and stream_version=4");
        Assert.Equal(4, (await VerifyAsync(target)).Version);
        await ChangeAsync(target, $"delete from {Schema}.dag_run_operations where run_id=@id and result_version=2");
        var receipt = await VerifyAsync(target);
        Assert.Equal("receipt-coordinate", receipt.Reason);
        Assert.Equal(2, receipt.Version);
        await ChangeAsync(target, $"update {Schema}.dag_run_events set checksum='{digest}' where run_id=@id and stream_version=1");
        Assert.Equal("record-framing", (await VerifyAsync(target)).Reason);

        // Ordinary reads continue using the stored checkpoint without rescanning history.
        var checkpoint = await store.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(target.Run), Token);
        Assert.Equal(target.Digest, checkpoint.Value.Sha256);
    }

    [Fact]
    public async Task DryRun_VerifiesAllNodePagesAndAGroupedTerminalAcrossHistoryPages()
    {
        await DagRunCertification.CreatePagedCancellationAsync(store, Token);
        var target = await ReadTargetAsync();
        Assert.Equal(129, target.Version);
        Assert.Equal(DagVerificationStatus.Verified, (await VerifyAsync(target)).Status);

        await ChangeAsync(target, $"update {Schema}.dag_run_nodes set binding_payload=@bytes where run_id=@id and ordinal=128");
        Assert.Equal("nodes", (await VerifyAsync(target)).Reason);
        await ChangeAsync(target, $"update {Schema}.dag_run_events set payload=@bytes where run_id=@id and stream_version=129");
        var invalid = await VerifyAsync(target);
        Assert.Equal("record-framing", invalid.Reason);
        Assert.Equal(129, invalid.Version);
        Assert.Null(invalid.Plan);
    }

    [Fact]
    public async Task DryRun_RejectsAWorkflowWithTheSameIdentity()
    {
        await DagRunCertification.CrossAggregateIdentityAsync(store, store, Token);
        var target = await ReadTargetAsync();
        Assert.Equal(DagVerificationStatus.Verified, (await VerifyAsync(target)).Status);
#if ORCACORE_POSTGRESQL_DAG_STORE
        await ChangeAsync(target, $"update {Schema}.orcacore_stream_heads set instance_id=@id");
#else
        await ChangeAsync(target, $"update {Schema}.orcacore_provider_state set " +
            "payload_json=json_modify(payload_json,'strict $.streams[0].instanceId',convert(nvarchar(36),@id)) " +
            "where state_key=N'workflow'");
#endif
        var conflict = await VerifyAsync(target);
        Assert.Equal("workflow-identity", conflict.Reason);
        Assert.Null(conflict.Plan);
    }

    private Task<DagVerificationReport> VerifyAsync(Target target) =>
        DagRunSqlMaintenance.OpenStore(ConnectionString, Schema)
            .VerifyAsync(target.Incarnation, target.Run, target.Version, target.Digest, Token);

    private async Task<Target> ReadTargetAsync()
    {
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select incarnation,run_id,version,checkpoint_sha256 from {Schema}.dag_runs " +
                              $"cross join {Schema}.orcacore_execution_store";
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        var target = new Target(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetString(3));
        Assert.False(await reader.ReadAsync(Token));
        return target;
    }

    private async Task ChangeAsync(Target target, string sql)
    {
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var id = command.CreateParameter();
        id.ParameterName = "@id";
        id.Value = target.Run;
        command.Parameters.Add(id);
        var bytes = command.CreateParameter();
        bytes.ParameterName = "@bytes";
        bytes.Value = Array.Empty<byte>();
        command.Parameters.Add(bytes);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    private async Task AssertCommandAsync(Target target, DagVerificationReport report, int expectedExit)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList =
            {
                typeof(DagRunSqlMaintenance).Assembly.Location, "--dry-run", Schema,
                target.Incarnation.ToString("D"), target.Run.ToString("D"),
                target.Version.ToString(CultureInfo.InvariantCulture), target.Digest
            }
        };
        start.Environment["ORCACORE_DAG_CONNECTION_STRING"] = ConnectionString;
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token);
        Assert.Equal(expectedExit, process.ExitCode);
        Assert.Equal($"run={target.Run:D} status={report.Status} reason={report.Reason} version={report.Version} plan={report.Plan}",
            output.Trim());
    }
}
