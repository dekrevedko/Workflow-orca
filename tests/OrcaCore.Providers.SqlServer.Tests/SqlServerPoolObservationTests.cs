using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerPoolObservationTests(SqlServerContainerFixture database)
{
    public enum Observation { GetPool, ListPools, ReleaseEvidence, ConfirmationBinding }

    private static readonly DateTimeOffset Now = new(2026, 7, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly InstanceId Owner = InstanceId.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly InstanceId Next = InstanceId.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly LeaseProtectionToken Protection = LeaseProtectionToken.Parse("lease-owner");
    private static readonly StopConfirmationId Confirmation = StopConfirmationId.Create("stop-owner");
    private static readonly ResourcePoolDefinition Pool = new("db", 1, TimeSpan.FromMinutes(1));
    private static ResourcePoolAcquireRequest Grant => new(Owner, "owner", [new("db", 1)], Now, null)
        { ProtectionToken = Protection };
    private static ResourcePoolStopConfirmationRequest Confirm =>
        new(Owner, "owner", Protection, Confirmation, Now.AddSeconds(30));

    [Fact]
    public async Task MissingObservations_DoNotCreatePoolDocument()
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync();
        var store = new SqlServerResourcePoolStore(documents);
        Assert.Null(await RevisionAsync(documents, token));
        Assert.False((await store.GetPoolAsync("db", token)).HasValue);
        Assert.Empty(await store.ListPoolsAsync(token));
        Assert.False((await store.GetReleaseEvidenceAsync(Protection, token)).HasValue);
        Assert.False((await store.GetConfirmationBindingAsync(Confirmation, token)).HasValue);
        Assert.Null(await RevisionAsync(documents, token));
    }

    [Theory]
    [InlineData(Observation.GetPool)]
    [InlineData(Observation.ListPools)]
    [InlineData(Observation.ReleaseEvidence)]
    [InlineData(Observation.ConfirmationBinding)]
    public async Task RepeatedObservations_DoNotAdvanceRevision(Observation observation)
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync();
        var store = new SqlServerResourcePoolStore(documents);
        await store.UpsertPoolAsync(Pool, token);
        var ticket = Assert.Single((await store.AcquireAsync(Grant, token)).Tickets);
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await store.ConfirmAndReleaseAsync(Confirm, token));
        var revision = await RevisionAsync(documents, token);
        Assert.NotNull(revision);
        for (var i = 0; i < 2; i++)
        {
            switch (observation)
            {
                case Observation.GetPool:
                    Assert.Equal(1, (await store.GetPoolAsync("db", token)).Value.AvailableCapacity);
                    break;
                case Observation.ListPools:
                    Assert.Equal(1, Assert.Single(await store.ListPoolsAsync(token)).AvailableCapacity);
                    break;
                case Observation.ReleaseEvidence:
                    var evidence = (await store.GetReleaseEvidenceAsync(Protection, token)).Value;
                    Assert.Equal(Confirmation, evidence.ConfirmationId);
                    Assert.Equal(ticket, Assert.Single(evidence.ReleasedTickets));
                    break;
                case Observation.ConfirmationBinding:
                    Assert.Equal(Protection, (await store.GetConfirmationBindingAsync(Confirmation, token)).Value);
                    break;
            }
        }
        Assert.Equal(revision, await RevisionAsync(documents, token));
    }

    [Theory]
    [InlineData(Observation.GetPool, false)]
    [InlineData(Observation.ListPools, false)]
    [InlineData(Observation.ReleaseEvidence, false)]
    [InlineData(Observation.ConfirmationBinding, false)]
    [InlineData(Observation.GetPool, true)]
    public async Task ObservationDuringMutation_SeesCommittedStateAndOnlyWriterAdvancesRevision(Observation observation, bool ambient)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var documents = new SqlServerStateDocumentStore(barrier.Writer, schema);
        var readerDocuments = new SqlServerStateDocumentStore(barrier.Peer, schema);
        await readerDocuments.InitializeAsync(token);
        var writer = new SqlServerResourcePoolStore(documents);
        var reader = new SqlServerResourcePoolStore(readerDocuments);
        await writer.UpsertPoolAsync(Pool, token);
        ResourcePoolTicket? held = null;
        if (observation != Observation.GetPool)
            held = Assert.Single((await writer.AcquireAsync(Grant, token)).Tickets);
        if (observation == Observation.ListPools)
            Assert.Equal(ResourcePoolAcquireStatus.Queued,
                (await writer.AcquireAsync(new(Next, "next", [new("db", 1)], Now.AddSeconds(1), null), token)).Status);

        var before = await RevisionAsync(documents, token);
        Assert.NotNull(before);
        const SqlServerTransactionBarrier.Phase phase = SqlServerTransactionBarrier.Phase.PoolUpdate;
        Task<ResourcePoolReleaseResult> ReleaseAsync() => writer.ReleaseAsync(new(Owner, "owner", Now.AddSeconds(20)), token);

        // A snapshot reader can finish before commit with the old view. A blocked reader
        // must see the new view after commit. Neither may return a dirty or mixed result.
        switch (observation)
        {
            case Observation.GetPool:
            {
                var (grant, observed, wait) = await barrier.RunAsync(phase,
                    () => writer.AcquireAsync(Grant, token), ReadAsync, token);

                async Task<OrcaCore.Abstractions.Primitives.Option<ResourcePoolSnapshot>> ReadAsync()
                {
                    if (!ambient) return await reader.GetPoolAsync("db", token);
                    using var scope = new System.Transactions.TransactionScope(
                        System.Transactions.TransactionScopeOption.RequiresNew,
                        new System.Transactions.TransactionOptions
                        {
                            IsolationLevel = System.Transactions.IsolationLevel.ReadUncommitted
                        }, System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
                    var snapshot = await reader.GetPoolAsync("db", token);
                    scope.Complete();
                    return snapshot;
                }

                var ticket = Assert.Single(grant.Tickets);
                Assert.Equal(wait is null ? 1 : 0, observed.Value.AvailableCapacity);
                if (wait is null) Assert.Empty(observed.Value.HeldTickets);
                else Assert.Equal(ticket, Assert.Single(observed.Value.HeldTickets));
                Assert.Equal(ticket, Assert.Single((await reader.GetPoolAsync("db", token)).Value.HeldTickets));
                break;
            }
            case Observation.ListPools:
            {
                var (release, observed, wait) = await barrier.RunAsync(phase,
                    ReleaseAsync, () => reader.ListPoolsAsync(token), token);
                Assert.Equal(held, Assert.Single(release.ReleasedTickets));
                Assert.Equal(Next, Assert.Single(release.GrantedWaiters).HolderInstanceId);
                var pool = Assert.Single(observed);
                Assert.Equal(0, pool.AvailableCapacity);
                Assert.Equal(wait is null ? Owner : Next, Assert.Single(pool.HeldTickets).HolderInstanceId);
                if (wait is null) Assert.Equal(Next, Assert.Single(pool.QueuedWaiters).HolderInstanceId);
                else Assert.Empty(pool.QueuedWaiters);
                var promoted = Assert.Single(await reader.ListPoolsAsync(token));
                Assert.Equal(Next, Assert.Single(promoted.HeldTickets).HolderInstanceId);
                Assert.Empty(promoted.QueuedWaiters);
                break;
            }
            case Observation.ReleaseEvidence:
            {
                var (release, observed, wait) = await barrier.RunAsync(phase,
                    ReleaseAsync, () => reader.GetReleaseEvidenceAsync(Protection, token), token);
                Assert.Equal(held, Assert.Single(release.ReleasedTickets));
                Assert.Equal(wait is not null, observed.HasValue);
                if (observed.HasValue) Assert.Equal(held, Assert.Single(observed.Value.ReleasedTickets));
                var evidence = (await reader.GetReleaseEvidenceAsync(Protection, token)).Value;
                Assert.Equal(held, Assert.Single(evidence.ReleasedTickets));
                Assert.Null(evidence.ConfirmationId);
                break;
            }
            case Observation.ConfirmationBinding:
            {
                var (status, observed, wait) = await barrier.RunAsync(phase,
                    () => writer.ConfirmAndReleaseAsync(Confirm, token),
                    () => reader.GetConfirmationBindingAsync(Confirmation, token), token);
                Assert.Equal(ResourcePoolStopConfirmationStatus.Released, status);
                Assert.Equal(wait is not null, observed.HasValue);
                if (observed.HasValue) Assert.Equal(Protection, observed.Value);
                Assert.Equal(Protection, (await reader.GetConfirmationBindingAsync(Confirmation, token)).Value);
                var evidence = (await reader.GetReleaseEvidenceAsync(Protection, token)).Value;
                Assert.Equal(Confirmation, evidence.ConfirmationId);
                Assert.Equal(held, Assert.Single(evidence.ReleasedTickets));
                break;
            }
        }
        Assert.Equal(before + 1, await RevisionAsync(documents, token));
    }

    private static async Task<long?> RevisionAsync(SqlServerStateDocumentStore documents, CancellationToken token)
    {
        await using var connection = new SqlConnection(documents.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand($"""
            select state_revision from [{documents.Schema}].orcacore_provider_state where state_key=N'resource-pools'
            """, connection);
        return (long?)await command.ExecuteScalarAsync(token);
    }
}
