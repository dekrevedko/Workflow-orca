using Microsoft.Data.SqlClient;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerStorageReservationTests(SqlServerContainerFixture database)
{
    [Fact]
    public async Task EmptyExistingAuthorityNeverResetsAnEpoch()
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var store = new SqlServerWorkflowStore(await database.CreateDocumentsAsync(schema), TimeProvider.System);
        await using var connection = new SqlConnection(database.ConnectionString);
        var id = Guid.NewGuid();
        Assert.True(await StorageReservationProbe.TakeAsync(store, id, token));
        await connection.OpenAsync(token);
        await using var damage = connection.CreateCommand();
        damage.CommandText = $"update {schema}.orcacore_instance_authority set payload=null where instance_id=@id";
        damage.Parameters.AddWithValue("@id", id);
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<InvalidDataException>(() => StorageReservationProbe.TakeAsync(store, id, token));
    }

    [Fact]
    [Trait("AC", "AC-698")]
    public async Task AggregateReservation_AliasesContendButIndependentSchemasAndKeysProgress()
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName().PadRight(128, 's');
        var id = Guid.NewGuid();
        var alias = new SqlServerWorkflowStore(await database.CreateDocumentsAsync(schema), TimeProvider.System);
        var independent = new SqlServerWorkflowStore(await database.CreateDocumentsAsync(), TimeProvider.System);
        await using var controller = new SqlConnection(database.ConnectionString);
        await controller.OpenAsync(token);
        await using var transaction = (SqlTransaction)await controller.BeginTransactionAsync(token);
        await using var lookup = new SqlCommand("select object_id(@table, N'U')", controller, transaction);
        lookup.Parameters.AddWithValue("@table", $"[{schema.ToUpperInvariant()}].orcacore_execution_store");
        var physical = Assert.IsType<int>(await lookup.ExecuteScalarAsync(token));
        await SqlServerSchema.AcquireTransactionLockAsync(controller, transaction, $"orcacore:{physical}:aggregate:{id:D}", token);
        Assert.True(await StorageReservationProbe.TakeAsync(independent, id, token));
        Assert.True(await StorageReservationProbe.TakeAsync(alias, Guid.NewGuid(), token));
        var error = await Assert.ThrowsAsync<SqlException>(() => StorageReservationProbe.TakeAsync(alias, id, token));
        Assert.Equal(51000, error.Number);
        Assert.Contains("transaction lock", error.Message);
        await transaction.RollbackAsync(token);
        Assert.True(await StorageReservationProbe.TakeAsync(alias, id, token));
    }

    [Fact]
    [Trait("AC", "AC-698")]
    public async Task OpenAuthorityAndCatalog_RejectDamagedActivation()
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync();
        var store = new SqlServerWorkflowStore(documents, TimeProvider.System);
        await StorageReservationProbe.VerifyBlockedStoreAsync(store, async () =>
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync(token);
            await using var command = new SqlCommand($"update [{documents.Schema}].orcacore_activation set seal=0x0", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        }, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdAuthority_OnlyTheSameInstanceWaits(bool same)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var a = new SqlServerStateDocumentStore(barrier.Writer, schema);
        var b = new SqlServerStateDocumentStore(barrier.Peer, schema);
        await a.InitializeAsync(token);
        await b.InitializeAsync(token);
        var id = Guid.NewGuid();
        var other = same ? id : Guid.NewGuid();
        var (first, second, wait) = await barrier.RunAsync(SqlServerTransactionBarrier.Phase.AuthorityInsert,
            () => StorageReservationProbe.TakeAsync(new SqlServerWorkflowStore(a, TimeProvider.System), id, token),
            () => StorageReservationProbe.TakeAsync(new SqlServerWorkflowStore(b, TimeProvider.System), other, token), token);

        Assert.True(first);
        Assert.Equal(!same, second);
        if (same) Assert.StartsWith("LCK_M_X/APP", wait);
        else Assert.Null(wait);
        var reopened = new SqlServerWorkflowStore(await database.CreateDocumentsAsync(schema), TimeProvider.System);
        Assert.False(await StorageReservationProbe.TakeAsync(reopened, id, token));
        Assert.False(await StorageReservationProbe.TakeAsync(reopened, other, token));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task WaitPreparation_ReservesOnlyTheMatchingBinding(bool installed, bool same, bool bind)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var writer = new SqlServerWorkflowStore(new(barrier.Writer, schema), TimeProvider.System);
        var peer = new SqlServerWorkflowStore(new(barrier.Peer, schema), TimeProvider.System);
        await StorageReservationProbe.VerifyWaitAsync(writer, peer, installed, same, bind, token,
            async (startWriter, startPeer) =>
            {
                var (first, second, wait) = await barrier.RunAsync(SqlServerTransactionBarrier.Phase.AuthorityInsert,
                    startWriter, startPeer, token);
                if (same) Assert.StartsWith("LCK_M_X/APP", wait);
                return (first, second, wait is not null);
            });
    }
}
