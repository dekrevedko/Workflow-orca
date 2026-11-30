using AwesomeAssertions;
using Npgsql;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.ProviderCertification;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed partial class PostgreSqlProviderCertificationTests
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
        await using var reader = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await reader.InitializeAsync(token);
        writer.DagTransactionClock.TestUtcNow = reader.DagTransactionClock.TestUtcNow = () => now;
        await DagRunCertification.MeasureObserverCostAsync(writer, reader, observers, drainPeers, terminal,
            "PostgreSql", now, SeedRemaining, token);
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
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            insert into dag_run_subscriptions (subscription_id, recipient_host_id, run_id, after_version, lease_expires_at)
            select gen_random_uuid(), @peer, s.run_id, s.after_version, s.lease_expires_at
            from dag_run_subscriptions s cross join generate_series(1, @count)
            where s.subscription_id = @slow
            """;
        command.Parameters.AddWithValue("@peer", peerHost);
        command.Parameters.AddWithValue("@slow", slow.SubscriptionId);
        command.Parameters.AddWithValue("@count", count);
        (await command.ExecuteNonQueryAsync(token)).Should().Be(count);
    }
}
