using OrcaCore.ProviderCertification;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;
using static OrcaCore.ProviderCertification.ProviderResponseFaultCertification;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlProviderResponseFaultTests
{
    [Theory]
    [InlineData(Protocol.Start, Schedule.NoCommit)]
    [InlineData(Protocol.Start, Schedule.Committed)]
    [InlineData(Protocol.Start, Schedule.Competitor)]
    [InlineData(Protocol.Inbox, Schedule.NoCommit)]
    [InlineData(Protocol.Inbox, Schedule.Committed)]
    [InlineData(Protocol.Inbox, Schedule.Competitor)]
    public async Task LostProviderReply_ColdOwnerReconcilesExactIntent(Protocol protocol, Schedule schedule)
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("orcacore").WithUsername("orcacore").WithPassword("orcacore").Build();
        await database.StartAsync(token);
        await RunAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")),
            protocol, schedule, token);
    }
}
