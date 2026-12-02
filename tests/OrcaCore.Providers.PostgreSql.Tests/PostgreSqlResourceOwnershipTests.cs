using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.PostgreSql.Tests;
[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceOwnershipTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [ClassData<ResourceOwnershipCertification.Schedules>]
    public Task ResourceOwnership_Protocol(ResourceOwnershipCertification.Case schedule)
    {
        return ResourceOwnershipCertification.RunAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, "public")),
            typeof(PostgreSqlDurableProviderOptions), schedule);
    }
}
