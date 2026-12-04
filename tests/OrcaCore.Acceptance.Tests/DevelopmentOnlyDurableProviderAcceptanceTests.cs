using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Hosting;
using OrcaCore.Provider.Abstractions;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Acceptance.Tests;

public sealed class DevelopmentOnlyDurableProviderAcceptanceTests
{
    [Theory]
    [Trait("AC", "AC-317")]
    [InlineData("Production", true, true)]
    [InlineData("Staging", true, true)]
    [InlineData(null, true, true)]
    [InlineData("Development", false, true)]
    [InlineData("Test", false, true)]
    [InlineData("testing", false, true)]
    [InlineData("Production", false, false)]
    public async Task DurableHostWarnsOutsideExplicitDevelopmentOrTestUse(
        string? environmentName, bool expectWarning, bool developmentOnly)
    {
        var token = TestContext.Current.CancellationToken;
        using var logger = new WarningRecorder();
        var registrations = new ServiceCollection();
        registrations.AddLogging(builder => builder.AddProvider(logger));
        if (environmentName is not null)
            registrations.AddSingleton<IHostEnvironment>(new HostEnvironment(environmentName));

        registrations.AddOrcaCoreInMemoryDurableProvider();
        if (!developmentOnly)
            registrations.Replace(ServiceDescriptor.Singleton<IDurableProviderRole>(new RestartDurableRole()));

        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
            {
                MaxConcurrentExecutionPathsPerInstance = 1,
                StepThrottles = []
            },
            ResourcePools = new DurableResourcePoolOptions
            {
                PartitionId = ResourceGovernancePartitionId.Create("dev-provider-acceptance"),
                Pools = []
            }
        });

        await using var services = registrations.BuildServiceProvider();
        var started = new List<IHostedService>();
        try
        {
            foreach (var service in services.GetServices<IHostedService>())
            {
                await service.StartAsync(token);
                started.Add(service);
            }

            if (expectWarning)
            {
                var warning = Assert.Single(logger.Warnings);
                Assert.Contains("in-memory", warning, StringComparison.Ordinal);
                Assert.Contains("Restart durability is unsupported", warning, StringComparison.Ordinal);
            }
            else
            {
                Assert.Empty(logger.Warnings);
            }
        }
        finally
        {
            for (var index = started.Count - 1; index >= 0; index--)
                await started[index].StopAsync(token);
        }
    }

    private sealed class RestartDurableRole : IDurableProviderRole
    {
        public string Name => "restart-durable-control";
        public bool IsDevelopmentOnly => false;
    }

    private sealed class HostEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = nameof(DevelopmentOnlyDurableProviderAcceptanceTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class WarningRecorder : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level == LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Warning && eventId.Name == "DevelopmentOnlyProviderUsed")
                Warnings.Add(formatter(state, exception));
        }
    }
}
