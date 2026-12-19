using Microsoft.Data.SqlClient;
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
    public async Task DeadlockVictimReloadsTheCommittedEpochBeforeRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await InstanceOwnerTests.VerifyDeadlockRecoveryAsync((IWorkflowEventStore)CreateTimerScheduler(),
            async (id, update) =>
            {
                // Hold S while the provider holds U. Each then needs a lock
                // incompatible with the other. SQL Server must abort the provider.
                await using var peer = new SqlConnection(container.ConnectionString);
                await peer.OpenAsync(ct);
                await using var transaction = (SqlTransaction)await peer.BeginTransactionAsync(ct);
                var table = SqlServerSchema.QuoteSchema(schema) + ".orcacore_instance_authority";
                await using var read = new SqlCommand($"set deadlock_priority high; select payload from {table} " +
                    "with (holdlock, rowlock) where instance_id=@id", peer, transaction);
                read.Parameters.AddWithValue("@id", id);
                Assert.NotNull(await read.ExecuteScalarAsync(ct));
                await using var upgrade = new SqlCommand($"select payload from {table} " +
                    "with (updlock, rowlock) where instance_id=@id", peer, transaction);
                upgrade.Parameters.AddWithValue("@id", id);
                Task<object?>? competing = null;
                var error = await Assert.ThrowsAsync<SqlException>(() =>
                    update(() => competing = upgrade.ExecuteScalarAsync(ct)));
                Assert.Equal(1205, error.Number);
                Assert.NotNull(competing);
                Assert.NotNull(await competing);
                await transaction.CommitAsync(ct);
            }, ct);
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
