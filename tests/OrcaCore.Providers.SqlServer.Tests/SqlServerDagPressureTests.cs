using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerDagPressureCollection : ICollectionFixture<SqlServerContainerFixture>
{
    public const string Name = "SQL Server DAG pressure gauges";
}

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerDagPressureCollection.Name)]
public sealed class SqlServerDagPressureTests(SqlServerContainerFixture container)
{
    [Fact]
    public async Task DagPressure_ClassifiesAllOutboxStatesByLane()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(), TimeProvider.System);
        await DagRunCertification.ExactDagPressureAsync(store, store, token);
    }
}
