using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.SqlServer.Tests;
[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceSettlementTests(SqlServerContainerFixture container)
{
    [Theory]
    [ClassData<ResourceSettlementCertification.Schedules>]
    public Task ResourceSettlement_Protocol(ResourceSettlementCertification.Case schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceSettlementCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)), typeof(SqlServerDurableProviderOptions), schedule);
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
    public Task ProtectedDisposition_RequiresExactAuthorityAndRecovery(ResourceSettlementCertification.DispositionCut schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceSettlementCertification.VerifyDispositionAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)), typeof(SqlServerDurableProviderOptions), schedule);
    }

    [Theory]
    [Trait("AC", "AC-675")]
    [InlineData(ResourceSettlementCertification.StoreCut.OldProtocol)]
    [InlineData(ResourceSettlementCertification.StoreCut.BeforeAcceptance)]
    [InlineData(ResourceSettlementCertification.StoreCut.AfterAcceptance)]
    public async Task ProtectedDisposition_RevalidatesRestoredHistory(ResourceSettlementCertification.StoreCut cut)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        await ResourceSettlementCertification.VerifyStoreCutAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), cut, async ct =>
            {
                await using var connection = new Microsoft.Data.SqlClient.SqlConnection(container.ConnectionString);
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = cut == ResourceSettlementCertification.StoreCut.OldProtocol
                    ? $"""
                       alter table [{schema}].orcacore_execution_store nocheck constraint all;
                       update [{schema}].orcacore_execution_store set protocol = 1
                       """
                    : $"""
                       begin transaction;
                       declare @store uniqueidentifier = newid();
                       update [{schema}].orcacore_execution_store set incarnation = @store;
                       update [{schema}].orcacore_instance_authority
                       set payload = json_modify(json_modify(payload, '$.Store', convert(nvarchar(36), @store)), '$.Current', null);
                       commit transaction;
                       """;
                await command.ExecuteNonQueryAsync(ct);
            });
    }
}
