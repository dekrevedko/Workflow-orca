using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
[Trait("AC", "AC-685")]
public sealed class PostgreSqlGroupedRecoveryTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task KilledClaimantRecoversAcrossHosts(bool partial) =>
        GroupedRecoveryCertification.RunAsync(partial, database.ConnectionString,
            typeof(PostgreSqlGroupedRecoveryWorker), PostgreSqlOwnerProcessWorker.Services, async (schema, token) =>
            {
                await using var command = database.DataSource.CreateCommand($"create schema {schema}");
                await command.ExecuteNonQueryAsync(token);
            });
}

public sealed class PostgreSqlGroupedRecoveryWorker
{
    public static bool IsWorker => GroupedRecoveryCertification.IsWorker;

    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Launched by the grouped recovery controller.")]
    public Task RunWorker() => GroupedRecoveryCertification.WorkerAsync(PostgreSqlOwnerProcessWorker.Services);
}
