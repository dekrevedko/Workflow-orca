using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.PostgreSql.Tests;
[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceQueueResizeTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [Trait("AC", "AC-651")]
    [ClassData<DurableResourceGrantRaceCertification.ColdOwnershipSchedules>]
    public Task Governance_ColdOwnership(bool resize, bool deadline, bool reserveFirst) =>
        DurableResourceGrantRaceCertification.ColdOwnershipAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, "public")),
            typeof(PostgreSqlDurableProviderOptions), resize, deadline, reserveFirst);

    [Theory]
    [ClassData<DurableResourceGrantRaceCertification.QueueResizeSchedules>]
    public Task ResourceQueueResize_MixedPool(DurableResourceGrantRaceCertification.QueueResizeCase schedule) =>
        DurableResourceGrantRaceCertification.QueueResizeAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, "public")),
            typeof(PostgreSqlDurableProviderOptions), schedule);
}
