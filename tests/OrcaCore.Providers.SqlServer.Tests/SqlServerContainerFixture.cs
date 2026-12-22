using OrcaCore.Providers.SqlServer.Internal;
using Testcontainers.MsSql;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerContainerFixture>
{
    public const string Name = "SQL Server provider";
}

public sealed class SqlServerContainerFixture : IAsyncLifetime
{
    private const string ContainerPassword = "OrcaCore!123";
    private readonly MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .WithPassword(ContainerPassword)
        .Build();

    public string ConnectionString => container.GetConnectionString();

    public async ValueTask InitializeAsync() =>
        await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    internal async Task<SqlServerStateDocumentStore> CreateDocumentsAsync()
    {
        var schema = CreateSchemaName();
        return await CreateDocumentsAsync(schema);
    }

    internal async Task<SqlServerStateDocumentStore> CreateDocumentsAsync(string schema)
    {
        var documents = new SqlServerStateDocumentStore(ConnectionString, schema);
        await documents.InitializeAsync(TestContext.Current.CancellationToken);
        return documents;
    }

    // Simulate a separately verified restore in the certificate fixtures. A bare execution_store
    // update must fail activation, so rotate the marker and execution rows in one transaction.
    internal static string RotateRestoredStore(string schema) => $"""
        begin transaction;
        declare @store uniqueidentifier = newid();
        update [{schema}].orcacore_execution_store set incarnation = @store;
        update [{schema}].orcacore_instance_authority
        set payload = json_modify(json_modify(payload, '$.Store', convert(nvarchar(36), @store)), '$.Current', null);
        update [{schema}].orcacore_activation set incarnation = @store;
        update a set seal = {SqlServerSchema.ActivationSeal} from [{schema}].orcacore_activation a;
        commit transaction;
        """;

    internal static string CreateSchemaName() => "orcacore_" + Guid.NewGuid().ToString("N");
}
