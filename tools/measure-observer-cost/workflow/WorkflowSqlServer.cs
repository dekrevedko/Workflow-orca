using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed partial class SqlServerProviderCertificationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public Task MeasureWorkflowWaitCost(int waiters) =>
        WorkflowWaitCost.MeasureAsync("SqlServer", waiters, role =>
        {
            var connection = new SqlConnectionStringBuilder(container.ConnectionString)
                { ApplicationName = role, MaxPoolSize = WorkflowWaitCost.ReaderPoolSize };
            return new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(connection.ConnectionString, certificationDocuments!.Schema));
        }, TestContext.Current.CancellationToken);
}
