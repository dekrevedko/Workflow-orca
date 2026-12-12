using OrcaCore.ProviderCertification;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.TestSupport;
using Xunit;
using static OrcaCore.ProviderCertification.ProviderResponseFaultCertification;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerProviderResponseFaultTests(SqlServerContainerFixture database)
{
    [Theory]
    [InlineData(Protocol.Start, Schedule.NoCommit)]
    [InlineData(Protocol.Start, Schedule.Committed)]
    [InlineData(Protocol.Start, Schedule.Competitor)]
    [InlineData(Protocol.Inbox, Schedule.NoCommit)]
    [InlineData(Protocol.Inbox, Schedule.Committed)]
    [InlineData(Protocol.Inbox, Schedule.Competitor)]
    public Task LostProviderReply_ColdOwnerReconcilesExactIntent(Protocol protocol, Schedule schedule)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)),
            protocol, schedule, token);
    }
}
