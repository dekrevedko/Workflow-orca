using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Trait("AC", "AC-648")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerWriterAuditTests(SqlServerContainerFixture container)
{
    [Fact]
    public async Task SqlServerWriterAudit()
    {
        var documents = await container.CreateDocumentsAsync(SqlServerContainerFixture.CreateSchemaName());
        var store = new SqlServerWorkflowStore(documents, TimeProvider.System);
        await ProviderWriterAuditTests.VerifyAsync(store, TestContext.Current.CancellationToken);
    }
}
