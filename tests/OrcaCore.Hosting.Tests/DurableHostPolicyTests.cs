using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OrcaCore.Durable.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Hosting.Tests;

[Trait("AC", "AC-687")]
public sealed class DurableHostPolicyTests
{
    [Fact]
    [Trait("AC", "DR-AC-031")]
    public async Task ValidatedValuesReachTheHostedProjectionOnEachWorker()
    {
        var policy = new DurableHostPolicyOptions
        {
            OutboxPumpInterval = TimeSpan.FromMilliseconds(101),
            OutboxPumpBatchSize = 47,
            OutboxClaimLeaseDuration = TimeSpan.FromSeconds(71),
            ContinuationPumpInterval = TimeSpan.FromSeconds(2),
            ContinuationPumpBatchSize = 17,
            ContinuationClaimLeaseDuration = TimeSpan.FromSeconds(23),
            ExpiredOwnerScanInterval = TimeSpan.FromMilliseconds(102),
            ContinuationDrainTimeout = TimeSpan.FromSeconds(29),
            ContinuationMaxDriveAttemptsBeforePark = 4,
            ContinuationInitialFailureBackoff = TimeSpan.FromSeconds(5),
            MaxCommandsPerSegment = 31,
            MaxSegmentDuration = TimeSpan.FromSeconds(37),
            TimerSweepInterval = TimeSpan.FromMilliseconds(103),
            TimerSweepBatchSize = 41,
            TimerClaimLeaseDuration = TimeSpan.FromSeconds(73),
            OperationalSweepInterval = TimeSpan.FromMilliseconds(104),
            StuckDetectionThreshold = TimeSpan.FromSeconds(79),
            TransientFailureBackoff = TimeSpan.FromMilliseconds(105)
        };
        await using var first = Build(Options(policy));
        await using var second = Build(Options(new()));
        var custom = first.GetRequiredService<IOptions<DurableHostedServiceOptions>>().Value;
        var defaults = second.GetRequiredService<IOptions<DurableHostedServiceOptions>>().Value;

        Assert.NotSame(custom, defaults);
        AssertProjection(policy, custom);
        AssertProjection(new(), defaults);
        AssertProjection(new(), new DurableHostedServiceOptions());
        Assert.Throws<InvalidOperationException>(() => custom.MaxCommandsPerSegment = 12);
        Assert.Throws<InvalidOperationException>(() => custom.Policy = defaults.Policy);
        AssertProjection(policy, first.GetRequiredService<IOptions<DurableHostedServiceOptions>>().Value);
    }

    [Fact]
    public async Task AcceptedProfileIsIndependentOfMutableInputs()
    {
        var pools = new List<DurableResourcePoolDefinition>();
        var throttles = new List<StepExecutionThrottle>();
        var policy = new DurableHostPolicyOptions { MaxCommandsPerSegment = 24 };
        await using var provider = Build(Options(policy, pools, throttles));
        pools.Add(DurableResourcePoolDefinition.Create(ResourcePoolName.Create("later"), 1, TimeSpan.FromMinutes(1)));
        throttles.Add(StepExecutionThrottle.For<Body>(1));
        // Simulate a binder retaining the caller's init-only object after registration.
        typeof(DurableHostPolicyOptions).GetProperty(nameof(policy.MaxCommandsPerSegment))!.SetValue(policy, 1);

        var accepted = provider.GetRequiredService<DurableEngineRoleRegistration>().Options!;
        Assert.Empty(accepted.ResourcePools);
        Assert.Empty(accepted.StructuredExecution.StepThrottles);
        Assert.Equal(24, provider.GetRequiredService<IOptions<DurableHostedServiceOptions>>().Value.MaxCommandsPerSegment);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnInternalOverrideCannotReplaceTheWorkerProfileBeforeStartup(bool configureFirst, bool direct)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var services = builder.Services;
        var sentinel = new StartupSentinel();
        services.AddSingleton<IHostedService>(sentinel);
        services.AddOrcaCoreInMemoryDurableProvider();
        void Override()
        {
            if (direct)
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new DurableHostedServiceOptions
                    { ContinuationDrainTimeout = TimeSpan.FromSeconds(6) }));
            else
                services.Configure<DurableHostedServiceOptions>(value => value.ContinuationDrainTimeout = TimeSpan.FromSeconds(6));
        }
        if (configureFirst) Override();
        services.AddOrcaCoreDurableEngine(Options(new() { ContinuationDrainTimeout = TimeSpan.FromSeconds(7) }));
        if (!configureFirst) Override();
        using var host = builder.Build();
        var failure = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));
        Assert.True(failure is OptionsValidationException or InvalidOperationException, failure?.ToString());
        Assert.False(sentinel.Started);
    }

    [Fact]
    public async Task CallbackIngressHasNoWorkerPolicyOrContinuationPump()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddOrcaCoreDurableEventIngress();
        await using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetRequiredService<DurableEngineRoleRegistration>().Options);
        Assert.Empty(provider.GetServices<IConfigureOptions<DurableHostedServiceOptions>>());
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType.FullName == "OrcaCore.Engine.Durable.Driver.DurableContinuationPump");
        Assert.NotNull(provider.GetRequiredService<IWorkflowEventIngress>());
    }

    private static void AssertProjection(DurableHostPolicyOptions expected, DurableHostedServiceOptions actual)
    {
        actual.Validate();
        foreach (var member in typeof(DurableHostPolicyOptions).GetProperties())
        {
            var projected = typeof(DurableHostedServiceOptions).GetProperty(member.Name);
            Assert.NotNull(projected);
            Assert.Equal(member.GetValue(expected), projected.GetValue(actual));
        }
    }

    private static ServiceProvider Build(DurableEngineHostOptions options)
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddOrcaCoreDurableEngine(options);
        return services.BuildServiceProvider();
    }

    private static DurableEngineHostOptions Options(DurableHostPolicyOptions policy,
        IReadOnlyList<DurableResourcePoolDefinition>? pools = null,
        IReadOnlyList<StepExecutionThrottle>? throttles = null) => new()
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = throttles ?? [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("policy"), Pools = pools ?? [] },
        ContinuationWorkerConcurrency = 3,
        OperatingPolicy = policy
    };

    private sealed class StartupSentinel : IHostedService
    {
        internal bool Started { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Body : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
