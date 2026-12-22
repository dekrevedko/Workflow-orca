using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("AC", "AC-682")]
public sealed class ContinuationGroupingRegistrationTests
{
    [Fact]
    public void OmittedAndExplicitDefaultsShareOneWorkerGraph()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        var defaults = DurableTestHosts.CreateOptions();
        Assert.Equal((8, 3, 4, 8), (defaults.ContinuationWorkerConcurrency,
            defaults.ContinuationMaxRecordsPerInstance, defaults.ContinuationExtraRecordLimit,
            defaults.ContinuationMaxRecordsPerClaim));
        services.AddOrcaCoreDurableEngine(defaults);
        var registered = services.ToArray();

        services.AddOrcaCoreDurableEngine(Options(8, 3, 4, 8));

        Assert.Equal<ServiceDescriptor>(registered, services);
    }

    [Theory]
    [InlineData(0, 1, 0, 1, nameof(DurableEngineHostOptions.ContinuationWorkerConcurrency))]
    [InlineData(-1, 1, 0, 1, nameof(DurableEngineHostOptions.ContinuationWorkerConcurrency))]
    [InlineData(1, 0, 0, 1, nameof(DurableEngineHostOptions.ContinuationMaxRecordsPerInstance))]
    [InlineData(1, -1, 0, 1, nameof(DurableEngineHostOptions.ContinuationMaxRecordsPerInstance))]
    [InlineData(1, 1, -1, 1, nameof(DurableEngineHostOptions.ContinuationExtraRecordLimit))]
    [InlineData(int.MaxValue, 1, 1, 1, nameof(DurableEngineHostOptions.ContinuationExtraRecordLimit))]
    [InlineData(1, 1, int.MaxValue, 1, nameof(DurableEngineHostOptions.ContinuationExtraRecordLimit))]
    [InlineData(1, 1, 0, 0, nameof(DurableEngineHostOptions.ContinuationMaxRecordsPerClaim))]
    [InlineData(1, 1, 0, -1, nameof(DurableEngineHostOptions.ContinuationMaxRecordsPerClaim))]
    public void InvalidLimitsLeaveServicesIntact(int workers, int perInstance, int extras, int perClaim, string property)
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        var before = services.ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(property,
            () => services.AddOrcaCoreDurableEngine(Options(workers, perInstance, extras, perClaim)));

        Assert.Equal<ServiceDescriptor>(before, services);
    }

    [Theory]
    [InlineData(2, 1, 0, 1)]
    [InlineData(1, 2, 0, 1)]
    [InlineData(1, 1, 1, 1)]
    [InlineData(1, 1, 0, 2)]
    public void EachDifferentDeclarationConflictsEvenWhenMasked(int workers, int perInstance, int extras, int perClaim)
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        var pools = new List<DurableResourcePoolDefinition>();
        services.AddOrcaCoreDurableEngine(Options(1, 1, 0, 1, pools));
        var before = services.ToArray();

        pools.Add(DurableResourcePoolDefinition.Create(ResourcePoolName.Create("later"), 1, TimeSpan.FromMinutes(1)));
        services.AddOrcaCoreDurableEngine(Options(1, 1, 0, 1));
        Assert.Throws<InvalidOperationException>(
            () => services.AddOrcaCoreDurableEngine(Options(workers, perInstance, extras, perClaim)));

        Assert.Equal<ServiceDescriptor>(before, services);
    }

    [Fact]
    public async Task IndependentHostsPassTheirOwnWorkerLimitsToOrdinaryClaims()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        // This observer wraps only the ordinary port. It never negotiates extra records.
        using var first = BuildHost(Options(1, int.MaxValue, int.MaxValue - 1, int.MaxValue), out var firstRead);
        using var second = BuildHost(Options(3, 1, 0, 8), out var secondRead);

        await Task.WhenAll(first.StartAsync(token), second.StartAsync(token));
        try
        {
            Assert.Equal(1, await firstRead.WaitAsync(token));
            Assert.Equal(3, await secondRead.WaitAsync(token));
        }
        finally
        {
            await Task.WhenAll(first.StopAsync(token), second.StopAsync(token));
        }
    }

    private static IHost BuildHost(DurableEngineHostOptions options, out Task<int> firstRead)
    {
        var read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        firstRead = read.Task;
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        HostedPolicyTests.Observe<IWorkflowOutboxStore>(builder.Services, request =>
        {
            if (request is [OutboxClaimRequest claim, ..] && claim.KindSelector?.Include?.Contains(OutboxKinds.Continue) == true)
                read.TrySetResult(claim.MaxCount);
        });
        builder.Services.AddOrcaCoreDurableEngine(options);
        return builder.Build();
    }

    private static DurableEngineHostOptions Options(int workers, int perInstance, int extras, int perClaim,
        IReadOnlyList<DurableResourcePoolDefinition>? pools = null) => new()
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("integration"), Pools = pools ?? [] },
        ContinuationWorkerConcurrency = workers,
        ContinuationMaxRecordsPerInstance = perInstance,
        ContinuationExtraRecordLimit = extras,
        ContinuationMaxRecordsPerClaim = perClaim
    };
}
