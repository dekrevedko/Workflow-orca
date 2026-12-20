using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.PostgreSql.Tests;
[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceSettlementTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [ClassData<ResourceSettlementCertification.Schedules>]
    public async Task ResourceSettlement_Protocol(ResourceSettlementCertification.Case schedule)
    {
        var schema = "rs_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(database.ConnectionString); await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection); await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ResourceSettlementCertification.RunAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, schema)), typeof(PostgreSqlDurableProviderOptions), schedule);
    }

    [Theory]
    [Trait("AC", "AC-673")]
    [Trait("AC", "AC-675")]
    [InlineData(ResourceSettlementCertification.DispositionCut.FirstWins)]
    [InlineData(ResourceSettlementCertification.DispositionCut.SecondWins)]
    [InlineData(ResourceSettlementCertification.DispositionCut.RejectLive)]
    [InlineData(ResourceSettlementCertification.DispositionCut.RejectOldGrant)]
    [InlineData(ResourceSettlementCertification.DispositionCut.SubstitutedCheckpoint)]
    [InlineData(ResourceSettlementCertification.DispositionCut.SubstitutedClose)]
    [InlineData(ResourceSettlementCertification.DispositionCut.DeadlineBeforeTombstone)]
    [InlineData(ResourceSettlementCertification.DispositionCut.WorkerCapability)]
    public async Task ProtectedDisposition_RequiresExactAuthorityAndRecovery(ResourceSettlementCertification.DispositionCut schedule)
    {
        var schema = "rs_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(database.ConnectionString); await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection); await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ResourceSettlementCertification.VerifyDispositionAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, schema)), typeof(PostgreSqlDurableProviderOptions), schedule);
    }

    [Theory]
    [Trait("AC", "AC-675")]
    [InlineData(ResourceSettlementCertification.StoreCut.OldProtocol)]
    [InlineData(ResourceSettlementCertification.StoreCut.BeforeAcceptance)]
    [InlineData(ResourceSettlementCertification.StoreCut.AfterAcceptance)]
    public async Task ProtectedDisposition_RevalidatesRestoredHistory(ResourceSettlementCertification.StoreCut cut)
    {
        var schema = "rs_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"create schema {schema}", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ResourceSettlementCertification.VerifyStoreCutAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, schema)),
            typeof(PostgreSqlDurableProviderOptions), cut, async ct =>
            {
                command.CommandText = cut == ResourceSettlementCertification.StoreCut.OldProtocol
                    ? $"""
                       alter table {schema}.orcacore_execution_store drop constraint orcacore_execution_store_protocol_check;
                       update {schema}.orcacore_execution_store set protocol = 1
                       """
                    : $"""
                       update {schema}.orcacore_execution_store set incarnation = gen_random_uuid();
                       update {schema}.orcacore_instance_authority a
                       set payload = (a.payload::jsonb || jsonb_build_object('Store', s.incarnation, 'Current', null))::text
                       from {schema}.orcacore_execution_store s
                       """;
                await command.ExecuteNonQueryAsync(ct);
            });
    }
}
