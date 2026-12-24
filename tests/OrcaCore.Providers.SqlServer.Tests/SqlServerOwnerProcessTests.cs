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
    [Fact]
    [Trait("AC", "AC-702")]
    public async Task DistributedResourceWorkerReadinessAndShutdown()
    {
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        await InstanceOwnerTests.VerifyHostedResourcesAsync(() =>
            SqlServerOwnerProcessWorker.Services(database.ConnectionString, schema), TestContext.Current.CancellationToken);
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
