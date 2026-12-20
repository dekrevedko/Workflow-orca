using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlSubscriptionTests
{
    [Fact]
    public async Task RegistrationRollbackAndTerminalRacePreserveIndependentDeliveries()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var options = new PostgreSqlWorkflowStoreOptions();
        await using var writer = new PostgreSqlWorkflowStore(database.GetConnectionString(), options: options);
        await writer.InitializeAsync(token);
        await using var reader = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        await PostgreSqlSubscriptionCertification.VerifyAsync(writer, reader,
            hook => options.BeforeCommitAsync = hook is null ? null : (_, ct) => hook(ct), BlockedAsync, token);

        async Task BlockedAsync()
        {
            await using var command = new NpgsqlCommand(
                """
                select exists (select 1 from pg_locks where relation = 'orcacore_subscription_members'::regclass
                    and mode = 'ShareRowExclusiveLock' and not granted)
                """, db);
            while (await command.ExecuteScalarAsync(token) is false)
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
        }
    }

    [Fact]
    public async Task InitReleasesOnlyOrdinaryFanoutReservations()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var writer = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await writer.InitializeAsync(token);
        await using var reader = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await PostgreSqlSubscriptionCertification.VerifyReservationReleaseAsync(writer, reader, token);
    }

    [Fact]
    public async Task FullAudienceAndBackpressureAreAtomic()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var writer = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await writer.InitializeAsync(token);
        await using var reader = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await PostgreSqlSubscriptionCertification.LimitsAsync(writer, reader,
            message => TestContext.Current.TestOutputHelper!.WriteLine(message), token);
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        await using var measure = new NpgsqlCommand(
            """
            select count(*), sum(pg_column_size(t)), pg_total_relation_size('orcacore_subscription_members')
            from orcacore_inbox_fanout_targets t where event_id = 'audience'
            """, db);
        await using var result = await measure.ExecuteReaderAsync(token);
        Assert.True(await result.ReadAsync(token));
        Assert.Equal(1024, result.GetInt64(0));
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Target tuples {result.GetInt64(1)} bytes, membership with indexes {result.GetInt64(2)} bytes");
    }
}
