using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
[Trait("AC", "AC-648")]
[Trait("AC", "AC-649")]
[Trait("AC", "AC-650")]
public sealed class PostgreSqlOwnerProcessTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Fact]
    [Trait("AC", "AC-702")]
    public async Task DistributedResourceWorkerReadinessAndShutdown()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await InstanceOwnerTests.VerifyHostedResourcesAsync(() =>
            PostgreSqlOwnerProcessWorker.Services(database.ConnectionString, schema), TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("AC", "DR-AC-024")]
    public Task WorkerLoss(OwnerProcessCertification.Cut cut) =>
        OwnerProcessCertification.RunAsync(cut, database.ConnectionString,
            typeof(PostgreSqlOwnerProcessWorker), PostgreSqlOwnerProcessWorker.Services, typeof(PostgreSqlDurableProviderOptions), async (schema, token) =>
            {
                await using var command = database.DataSource.CreateCommand($"create schema {schema}");
                await command.ExecuteNonQueryAsync(token);
            });

    public static TheoryData<OwnerProcessCertification.Cut> Cases =>
        new(Enum.GetValues<OwnerProcessCertification.Cut>());
}

public sealed class PostgreSqlOwnerProcessWorker
{
    internal static IServiceCollection Services(string connection, string schema) =>
        new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));

    public static bool IsWorker => OwnerProcessCertification.IsWorker;

    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Launched by the independent owner process controller.")]
    public Task RunWorker() => OwnerProcessCertification.WorkerAsync(Services);
}
