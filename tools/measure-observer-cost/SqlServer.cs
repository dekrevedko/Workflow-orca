using OrcaCore.Providers.SqlServer.Internal;
using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.ProviderCertification;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed partial class SqlServerProviderCertificationTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(1, false, true)]
    [InlineData(10, false, false)]
    [InlineData(10, false, true)]
    [InlineData(100, false, false)]
    [InlineData(100, false, true)]
    [InlineData(1000, false, false)]
    [InlineData(1000, false, true)]
    [InlineData(10, true, false)]
    public async Task MeasureObserverCost(int observers, bool drainPeers, bool terminal)
    {
        var token = TestContext.Current.CancellationToken;
        var now = DagRunCertification.WakeTestTime();
        var writer = certificationStore!;
        var documents = new SqlServerStateDocumentStore(container.ConnectionString, certificationDocuments!.Schema);
        await documents.InitializeAsync(token);
        var reader = new SqlServerWorkflowStore(documents, TimeProvider.System);
        writer.DagTransactionClock.TestUtcNow = reader.DagTransactionClock.TestUtcNow = () => now;
        await DagRunCertification.MeasureObserverCostAsync(writer, reader, observers, drainPeers, terminal,
            "SqlServer", now, SeedRemaining, token);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public Task MeasureTargetTerminal(int trial)
    {
        Assert.InRange(trial, 0, 9);
        return MeasureObserverCost(100, false, true);
    }

    private async Task SeedRemaining(DagRunSubscriptionV1 slow, Guid peerHost, int count, CancellationToken token)
    {
        if (count == 0) return;
        var documents = certificationDocuments!;
        await using var connection = new SqlConnection(documents.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        var table = "[" + documents.Schema.Replace("]", "]]", StringComparison.Ordinal) + "].[dag_run_subscriptions]";
        command.CommandText = $"""
            insert into {table} (subscription_id, recipient_host_id, run_id, after_version, lease_expires_at)
            select top (@count) newid(), @peer, s.run_id, s.after_version, s.lease_expires_at
            from {table} s cross join sys.all_objects a cross join sys.all_objects b
            where s.subscription_id = @slow
            """;
        command.Parameters.AddWithValue("@peer", peerHost);
        command.Parameters.AddWithValue("@slow", slow.SubscriptionId);
        command.Parameters.AddWithValue("@count", count);
        (await command.ExecuteNonQueryAsync(token)).Should().Be(count);
    }
}
