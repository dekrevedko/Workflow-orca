using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerTimerSchedulerCertificationTests : TimerSchedulerCertificationTests, IAsyncLifetime
{
    private readonly SqlServerContainerFixture container;
    private SqlServerWorkflowStore? store;
    private readonly string schema = SqlServerContainerFixture.CreateSchemaName();

    public SqlServerTimerSchedulerCertificationTests(SqlServerContainerFixture container)
    {
        this.container = container;
    }

    public async ValueTask InitializeAsync() =>
        store = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task BlockedOwnerRenewalTimesOutAndCannotReviveAfterTakeover()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await InstanceOwnerTests.VerifyBlockedRenewalAsync((IWorkflowEventStore)CreateTimerScheduler(),
            peer, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task CompetingStoresRejectExpiredExecutionAuthority()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await InstanceOwnerTests.VerifyStoreAsync((IWorkflowEventStore)CreateTimerScheduler(),
            TestContext.Current.CancellationToken, peer,
            new SqlServerResourceGovernanceStore(await container.CreateDocumentsAsync(schema)));
    }

    [Fact]
    [Trait("AC", "AC-651")]
    public async Task ReplacementRejectsStaleTimerAndContinuationDisposition()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await VerifyCompetingStoresAsync(CreateTimerScheduler(), peer, TestContext.Current.CancellationToken);
    }

    protected override ITimerScheduler CreateTimerScheduler() =>
        store ?? throw new InvalidOperationException("SQL Server timer scheduler is not initialized.");
}
