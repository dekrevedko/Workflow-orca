using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerPromotionRecoveryTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task ProducerQueueLoss_ColdHostedSweepAdoptsPersistedPromotion() =>
        RunAsync(PromotionRecoveryCertification.ColdSweepAsync);

    [Fact]
    public Task StaleAndDuplicateOccurrenceHints_CurrentHintCompetesWithHostedSweep() =>
        RunAsync(PromotionRecoveryCertification.HintRaceAsync);

    private Task RunAsync(Func<Func<IServiceCollection>, Type, Func<DbConnection>, string, bool, Task> schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return schedule(() => new ServiceCollection()
            .AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), () => new SqlConnection(container.ConnectionString), schema, true);
    }
}
