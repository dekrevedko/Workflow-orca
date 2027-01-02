using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Trait("AC", "AC-648")]
[Trait("AC", "AC-649")]
[Trait("AC", "AC-650")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerOwnerProcessTests(SqlServerContainerFixture database)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public async Task ParkedItemsRetainDagWindowAndFreePaths(bool local)
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await ParkedWorkerCertification.VerifyCompositionAsync(
            SqlServerOwnerProcessWorker.Services(database.ConnectionString, schema), local, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public async Task LocalParkedVisitsLeaveWorkersForUnrelatedWork(bool hosted)
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await ParkedWorkerCertification.VerifyAsync(
            SqlServerOwnerProcessWorker.Services(database.ConnectionString, schema), hosted, TestContext.Current.CancellationToken, local: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public async Task Issue126_ParkedVisitsLeaveWorkersForUnrelatedWork(bool hosted)
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await ParkedWorkerCertification.VerifyAsync(
            SqlServerOwnerProcessWorker.Services(database.ConnectionString, schema), hosted, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task HostLocalResourceWorkerReadinessAndShutdown()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await InstanceOwnerTests.VerifyHostedResourcesAsync(() =>
            SqlServerOwnerProcessWorker.Services(database.ConnectionString, schema), TestContext.Current.CancellationToken, local: true);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedResourceWorkerReadinessAndShutdown()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await InstanceOwnerTests.VerifyHostedResourcesAsync(() =>
            SqlServerOwnerProcessWorker.Services(database.ConnectionString, schema), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedBankPartitions() =>
        await Bank().PartitionsAsync(TestContext.Current.CancellationToken);

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedBankReplayEvidence() =>
        await Bank().ReplayEvidenceAsync(TestContext.Current.CancellationToken);

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DistributedBankContention() =>
        await Bank().ContentionAsync(TestContext.Current.CancellationToken);

    private DistributedResourceCertification Bank()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(database.ConnectionString);
        var target = int.Parse(connection.DataSource.Split(',').Last(), System.Globalization.CultureInfo.InvariantCulture);
        return new(schema, port => SqlServerOwnerProcessWorker.Services(port == target ? database.ConnectionString :
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(database.ConnectionString)
            {
                DataSource = $"127.0.0.1,{port}", ConnectRetryCount = 0, PoolBlockingPeriod = Microsoft.Data.SqlClient.PoolBlockingPeriod.NeverBlock
            }.ConnectionString, schema), () => new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString),
            typeof(SqlServerDurableProviderOptions), target, postgres: false);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public Task WorkerLoss(OwnerProcessCertification.Cut cut) =>
        OwnerProcessCertification.RunAsync(cut, database.ConnectionString,
            typeof(SqlServerOwnerProcessWorker), SqlServerOwnerProcessWorker.Services, typeof(SqlServerDurableProviderOptions));

    public static TheoryData<OwnerProcessCertification.Cut> Cases =>
        new(Enum.GetValues<OwnerProcessCertification.Cut>());
}

public sealed class SqlServerOwnerProcessWorker
{
    internal static IServiceCollection Services(string connection, string schema) =>
        new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(connection, schema));

    public static bool IsWorker => OwnerProcessCertification.IsWorker;

    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Launched by the independent owner process controller.")]
    public Task RunWorker() => OwnerProcessCertification.WorkerAsync(Services);
}
