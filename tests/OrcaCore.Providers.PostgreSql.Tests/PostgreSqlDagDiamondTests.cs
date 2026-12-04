using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagDiamondTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    [Fact]
    public Task DagFacade_TypedDiamondAndParkedAdmissionSurviveProcessRestart() => DagProcessRestartCertification.RunDiamondAsync(
        "postgres", container.GetConnectionString(), "public", TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_SeparatesResourceBudgetFromNodeAdmissionAcrossRestart() => DagProcessRestartCertification.RunResourceBudgetAsync(
        "postgres", container.GetConnectionString(), "public", TestContext.Current.CancellationToken);

    [Fact]
    public Task Companion_QuarantineIsDiscoverableAfterWorkerDiesBeforeJobLabelling() => DagProcessRestartCertification.RunUnlabelledJobAsync(
        "postgres", container.GetConnectionString(), "public", TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DagFacade_CrashHandoffSurvivesProcessTermination(bool successfulOutputCommitted) => DagProcessRestartCertification.RunCrashHandoffAsync(
        "postgres", container.GetConnectionString(), "public", successfulOutputCommitted, TestContext.Current.CancellationToken);
}
