using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed partial class PostgreSqlProviderCertificationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public Task MeasureWorkflowWaitCost(int waiters) =>
        WorkflowWaitCost.MeasureAsync("PostgreSql", waiters, role =>
        {
            var connection = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
                { ApplicationName = role, MaxPoolSize = WorkflowWaitCost.ReaderPoolSize };
            return new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(connection.ConnectionString, "public"));
        }, TestContext.Current.CancellationToken);
}
