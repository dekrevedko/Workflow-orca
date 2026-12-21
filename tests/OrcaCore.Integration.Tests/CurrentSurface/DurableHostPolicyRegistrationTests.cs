using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("AC", "AC-687")]
public sealed class DurableHostPolicyRegistrationTests
{
    private const long TimerMaximum = 4_294_967_294;

    public static TheoryData<string, int, long> Durations => new()
    {
        { nameof(DurableHostPolicyOptions.OutboxPumpInterval), 1_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.OutboxClaimLeaseDuration), 300_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.ContinuationPumpInterval), 1_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.ContinuationClaimLeaseDuration), 300_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.ExpiredOwnerScanInterval), 5_000, 5_000 },
        { nameof(DurableHostPolicyOptions.ContinuationDrainTimeout), 25_000, TimerMaximum - 4_000 },
        { nameof(DurableHostPolicyOptions.ContinuationInitialFailureBackoff), 1_000, 60_000 },
        { nameof(DurableHostPolicyOptions.MaxSegmentDuration), 30_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.TimerSweepInterval), 1_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.TimerClaimLeaseDuration), 300_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.OperationalSweepInterval), 60_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.StuckDetectionThreshold), 300_000, TimerMaximum },
        { nameof(DurableHostPolicyOptions.TransientFailureBackoff), 1_000, TimerMaximum }
    };

    public static TheoryData<string, int, int> Counts => new()
    {
        { nameof(DurableHostPolicyOptions.OutboxPumpBatchSize), 100, int.MaxValue },
        { nameof(DurableHostPolicyOptions.ContinuationPumpBatchSize), 100, int.MaxValue },
        { nameof(DurableHostPolicyOptions.ContinuationMaxDriveAttemptsBeforePark), 5, int.MaxValue },
        { nameof(DurableHostPolicyOptions.MaxCommandsPerSegment), 64, 64 },
        { nameof(DurableHostPolicyOptions.TimerSweepBatchSize), 100, int.MaxValue }
    };

    [Fact]
    public void OmissionAndExplicitDefaultsShareOneGraphAndOnePublicPolicyType()
    {
        var policy = typeof(DurableHostPolicyOptions);
        Assert.True(policy.IsSealed);
        Assert.Equal(typeof(DurableEngineHostOptions).Assembly, policy.Assembly);
        Assert.Equal("OrcaCore.Hosting", policy.Namespace);
        Assert.Equal(18, policy.GetProperties().Length);
        foreach (var property in policy.GetProperties().Append(typeof(DurableEngineHostOptions)
                     .GetProperty(nameof(DurableEngineHostOptions.OperatingPolicy))!))
        {
            Assert.True(property.GetMethod!.IsPublic);
            Assert.True(property.SetMethod!.IsPublic);
            Assert.Contains(typeof(IsExternalInit), property.SetMethod.ReturnParameter.GetRequiredCustomModifiers());
        }

        var services = Services();
        var omitted = DurableTestHosts.CreateOptions();
        Assert.NotNull(omitted.OperatingPolicy);
        Assert.NotSame(omitted.OperatingPolicy, new DurableEngineHostOptions().OperatingPolicy);
        Assert.Equal(5, omitted.WorkflowEventFailureLimit);
        services.AddOrcaCoreDurableEngine(omitted);
        var before = services.ToArray();
        services.AddOrcaCoreDurableEngine(Options(new()));
        AssertDescriptors(before, services);
    }

    [Theory]
    [MemberData(nameof(Durations))]
    public void DurationBoundsAreInclusiveWholeMilliseconds(string name, int milliseconds, long maximum)
    {
        var minimum = TimeSpan.FromMilliseconds(1);
        var maximumValue = TimeSpan.FromMilliseconds(maximum);
        CheckMember(name, TimeSpan.FromMilliseconds(milliseconds), minimum, maximumValue,
            TimeSpan.Zero, Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(-1), TimeSpan.FromTicks(1),
            minimum.Add(TimeSpan.FromTicks(1)), maximumValue + minimum, TimeSpan.MaxValue);
    }

    [Theory]
    [MemberData(nameof(Counts))]
    public void CountBoundsRejectInvalidOrConflictingValues(string name, int expected, int maximum)
    {
        int[] invalid = maximum == int.MaxValue ? [0, -1] : [0, -1, maximum + 1];
        CheckMember(name, expected, 1, maximum, invalid);
    }

    [Fact]
    public void MissingPolicyInvalidAndConflictingPublicationLimitsPreserveAcceptedProfile()
    {
        var services = Services();
        var before = services.ToArray();
        Assert.Throws<ArgumentNullException>("OperatingPolicy", () => services.AddOrcaCoreDurableEngine(Options(null!)));
        Assert.Throws<ArgumentOutOfRangeException>("WorkflowEventFailureLimit",
            () => services.AddOrcaCoreDurableEngine(Options(new(), eventLimit: 0)));
        AssertDescriptors(before, services);

        services.AddOrcaCoreDurableEngine(Options(new(), eventLimit: 2));
        before = services.ToArray();
        Assert.Throws<InvalidOperationException>(() => services.AddOrcaCoreDurableEngine(Options(new(), eventLimit: 3)));
        services.AddOrcaCoreDurableEngine(Options(new(), eventLimit: 2));
        AssertDescriptors(before, services);
    }

    private static void CheckMember<T>(string name, T expected, T minimum, T maximum, params T[] invalid)
        where T : struct
    {
        // Select each public init property independently. A one-row claim limit
        // masks the continuation batch difference but must not mask a conflict.
        var property = typeof(DurableHostPolicyOptions).GetProperty(name)!;
        Assert.Equal(typeof(T), property.PropertyType);
        Assert.Equal(expected, Assert.IsType<T>(property.GetValue(new DurableHostPolicyOptions())));
        DurableEngineHostOptions Make(T value)
        {
            var policy = new DurableHostPolicyOptions();
            property.SetValue(policy, value);
            return Options(policy, claimLimit: 1);
        }

        var services = Services();
        var before = services.ToArray();
        foreach (var bad in invalid)
        {
            Assert.Throws<ArgumentOutOfRangeException>(name, () => services.AddOrcaCoreDurableEngine(Make(bad)));
            AssertDescriptors(before, services);
        }

        services.AddOrcaCoreDurableEngine(Make(minimum));
        before = services.ToArray();
        Assert.Throws<InvalidOperationException>(() => services.AddOrcaCoreDurableEngine(Make(maximum)));
        services.AddOrcaCoreDurableEngine(Make(minimum));
        AssertDescriptors(before, services);
        Services().AddOrcaCoreDurableEngine(Make(maximum));
    }

    private static void AssertDescriptors(ServiceDescriptor[] before, IServiceCollection actual)
    {
        Assert.Equal(before.Length, actual.Count);
        for (var index = 0; index < before.Length; index++) Assert.Same(before[index], actual[index]);
    }

    private static IServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        return services;
    }

    private static DurableEngineHostOptions Options(DurableHostPolicyOptions policy, int eventLimit = 5, int claimLimit = 8) =>
        new()
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("integration"), Pools = [] },
            WorkflowEventFailureLimit = eventLimit,
            ContinuationMaxRecordsPerClaim = claimLimit,
            OperatingPolicy = policy
        };
}
