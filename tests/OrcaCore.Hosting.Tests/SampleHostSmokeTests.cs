using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.SampleHost;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed class SampleHostSmokeTests
{
    [Fact]
    public async Task ApprovalExample_CompletesAndDispatchesBothOrders()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(1));
        using var host = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(SampleHostApplication).Assembly.Location, "--approval-example", "--environment", "Development" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        try
        {
            var output = host.StandardOutput.ReadToEndAsync(budget.Token);
            var errors = host.StandardError.ReadToEndAsync(budget.Token);
            await host.WaitForExitAsync(budget.Token);
            var stdout = await output;
            var stderr = await errors;
            Assert.True(host.ExitCode == 0, stdout + stderr);
            Assert.Contains("Approved and dispatched order-42 while order-41 was still waiting, then approved order-41.", stdout);
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void SampleHost_StartsWithInMemoryProvider_ResolvesHostedServices()
    {
        using var host = SampleHostApplication.Build([]);

        host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().Should().NotBeNull();
        host.Services.GetRequiredService<IWorkflowEventStore>().Should().NotBeNull();
        host.Services.GetRequiredService<IWorkflowProjectionStore>().Should().NotBeNull();
        host.Services.GetServices<IHostedService>()
            .Select(service => service.GetType().Name)
            .Should()
            .Equal(
                "DurableDagPumpHostedService",
                "OrcaCoreDurableWorkflowCatalogReadinessHostedService",
                "OrcaCoreContinuationPumpHostedService",
                "OrcaCoreTimerHostedService",
                "OrcaCoreOperationalSweepHostedService",
                "OrcaCoreWorkflowEventOutboxPumpHostedService",
                "OrcaCoreOutboxPumpHostedService");
    }
}
