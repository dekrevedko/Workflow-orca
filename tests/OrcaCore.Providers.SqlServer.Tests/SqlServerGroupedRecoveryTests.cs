using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Trait("AC", "AC-685")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerGroupedRecoveryTests(SqlServerContainerFixture database)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task KilledClaimantRecoversAcrossHosts(bool partial) =>
        GroupedRecoveryCertification.RunAsync(partial, database.ConnectionString,
            typeof(SqlServerGroupedRecoveryWorker), SqlServerOwnerProcessWorker.Services);
}

public sealed class SqlServerGroupedRecoveryWorker
{
    public static bool IsWorker => GroupedRecoveryCertification.IsWorker;

    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Launched by the grouped recovery controller.")]
    public Task RunWorker() => GroupedRecoveryCertification.WorkerAsync(SqlServerOwnerProcessWorker.Services);
}
