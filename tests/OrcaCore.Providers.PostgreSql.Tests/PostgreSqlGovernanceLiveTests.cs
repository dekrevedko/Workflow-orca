using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.PostgreSql.Tests;
[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlGovernanceLiveTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [Trait("AC", "AC-650")]
    [ClassData<DurableResourceGrantRaceCertification.LiveSchedules>]
    public Task Governance_LiveOwnership(DurableResourceGrantRaceCertification.LiveCase scenario) =>
        DurableResourceGrantRaceCertification.LiveOwnershipAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, "public")),
            typeof(PostgreSqlDurableProviderOptions), scenario);
}
