using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

// Resource outcome counters are process-wide, just like the DAG gauges.
[Collection(PostgreSqlDagPressureCollection.Name)]
[Trait(Traits.Container, "PostgreSql")]
[Trait("AC", "AC-648")]
[Trait("AC", "AC-649")]
[Trait("AC", "AC-650")]
public sealed class PostgreSqlOwnerProcessTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public async Task ParkedItemsRetainDagWindowAndFreePaths(bool local)
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ParkedWorkerCertification.VerifyCompositionAsync(
            PostgreSqlOwnerProcessWorker.Services(database.ConnectionString, schema), local, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public async Task LocalParkedVisitsLeaveWorkersForUnrelatedWork(bool hosted)
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ParkedWorkerCertification.VerifyAsync(
            PostgreSqlOwnerProcessWorker.Services(database.ConnectionString, schema), hosted, TestContext.Current.CancellationToken, local: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public async Task Issue126_ParkedVisitsLeaveWorkersForUnrelatedWork(bool hosted)
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ParkedWorkerCertification.VerifyAsync(
            PostgreSqlOwnerProcessWorker.Services(database.ConnectionString, schema), hosted, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task HostLocalResourceWorkerReadinessAndShutdown()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await InstanceOwnerTests.VerifyHostedResourcesAsync(() =>
            PostgreSqlOwnerProcessWorker.Services(database.ConnectionString, schema), TestContext.Current.CancellationToken, local: true);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedResourceWorkerReadinessAndShutdown()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await InstanceOwnerTests.VerifyHostedResourcesAsync(() =>
            PostgreSqlOwnerProcessWorker.Services(database.ConnectionString, schema), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedBankPartitions() =>
        await (await BankAsync()).PartitionsAsync(TestContext.Current.CancellationToken);

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedBankReplayEvidence() =>
        await (await BankAsync()).ReplayEvidenceAsync(TestContext.Current.CancellationToken);

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedBankContention() =>
        await (await BankAsync()).ContentionAsync(TestContext.Current.CancellationToken);

    private async Task<DistributedResourceCertification> BankAsync()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await using var command = database.DataSource.CreateCommand($"create schema {schema}");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(database.ConnectionString);
        return new(schema, port => PostgreSqlOwnerProcessWorker.Services(
            new Npgsql.NpgsqlConnectionStringBuilder(database.ConnectionString) { Host = "127.0.0.1", Port = port }.ConnectionString,
            schema), () => new Npgsql.NpgsqlConnection(database.ConnectionString),
            typeof(PostgreSqlDurableProviderOptions), connection.Port, postgres: true);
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
