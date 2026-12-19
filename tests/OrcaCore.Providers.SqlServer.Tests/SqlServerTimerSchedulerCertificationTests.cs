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
                // The provider's five-second command timeout can beat an idle
                // deadlock monitor. First run a raw read-only conversion cycle
                // with the normal client timeout. Then require a second, real
                // 1205 on the provider. A timeout never counts as a deadlock.
                await ForceConflictAsync(id, async collide =>
                {
                    await using var probe = new SqlConnection(container.ConnectionString);
                    await probe.OpenAsync(ct);
                    await using var tx = (SqlTransaction)await probe.BeginTransactionAsync(ct);
                    await ReadLockedAsync(probe, tx, id, "updlock", ct);
                    collide();
                    await ReadLockedAsync(probe, tx, id, "xlock", ct);
                }, ct);
                await ForceConflictAsync(id, update, ct);
            }, ct);
    }

    private async Task ForceConflictAsync(Guid id, Func<Action, Task> update, CancellationToken ct)
    {
        // The peer holds S while the writer holds U. Both seek conversion.
        await using var peer = new SqlConnection(container.ConnectionString);
        await peer.OpenAsync(ct);
        await using var tx = (SqlTransaction)await peer.BeginTransactionAsync(ct);
        await using var priority = new SqlCommand("set deadlock_priority high", peer, tx);
        await priority.ExecuteNonQueryAsync(ct);
        await ReadLockedAsync(peer, tx, id, "holdlock", ct);
        Task? competing = null;
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(() =>
                update(() => competing = ReadLockedAsync(peer, tx, id, "updlock", ct)));
        }
        finally
        {
            if (competing is not null) await competing;
        }
        Assert.NotNull(competing);
        Assert.Equal(1205, Assert.IsType<SqlException>(failure).Number);
        await tx.CommitAsync(ct);
    }

    private async Task ReadLockedAsync(SqlConnection connection, SqlTransaction tx, Guid id, string hint, CancellationToken ct)
    {
        var table = SqlServerSchema.QuoteSchema(schema) + ".orcacore_instance_authority";
        await using var read = new SqlCommand($"select payload from {table} with ({hint}, rowlock) " +
            "where instance_id=@id", connection, tx);
        read.Parameters.AddWithValue("@id", id);
        Assert.NotNull(await read.ExecuteScalarAsync(ct));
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
