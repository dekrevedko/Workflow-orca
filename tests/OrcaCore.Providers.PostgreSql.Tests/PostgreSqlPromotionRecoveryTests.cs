using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlPromotionRecoveryTests
{
    [Fact]
    public Task ProducerQueueLoss_ColdHostedSweepAdoptsPersistedPromotion() =>
        RunAsync(PromotionRecoveryCertification.ColdSweepAsync);

    [Fact]
    public Task StaleAndDuplicateOccurrenceHints_CurrentHintCompetesWithHostedSweep() =>
        RunAsync(PromotionRecoveryCertification.HintRaceAsync);

    private static async Task RunAsync(Func<Func<IServiceCollection>, Type, Func<DbConnection>, string, bool, Task> schedule)
    {
        await using var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("orcacore")
            .WithUsername("orcacore")
            .WithPassword("orcacore")
            .Build();
        await container.StartAsync(TestContext.Current.CancellationToken);
        const string schema = "public";
        await schedule(() => new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), schema)),
            typeof(PostgreSqlDurableProviderOptions), () => new NpgsqlConnection(container.GetConnectionString()), schema, false);
    }
}
