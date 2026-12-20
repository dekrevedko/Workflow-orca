using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Benchmarks.Fixtures;

namespace OrcaCore.Benchmarks.Scenarios;

[MemoryDiagnoser]
public class ResourcePoolTimerSchedulingBenchmarks
{
    private ServiceProvider services = null!;
    private IResourcePoolStore resourcePools = null!;
    private IWorkflowEventStore events = null!;
    private readonly DateTimeOffset now = ProviderBenchmarkFixtures.StartedAt;
    private int sequence;

    [IterationSetup]
    public async Task SetupAsync()
    {
        services = ProviderBenchmarkFixtures.CreateServices();
        resourcePools = services.GetRequiredService<IResourcePoolStore>();
        events = services.GetRequiredService<IWorkflowEventStore>();
        await resourcePools
            .UpsertPoolAsync(new ResourcePoolDefinition("benchmark", 128, TimeSpan.FromMinutes(5)), CancellationToken.None)
            .ConfigureAwait(false);
    }

    [IterationCleanup]
    public void Cleanup() => services.Dispose();

    [Benchmark]
    public async Task<ResourcePoolReleaseResult> AcquireAndReleasePoolTicket()
    {
        var current = Interlocked.Increment(ref sequence);
        var instanceId = DeterministicIds.Instance(80_000 + current);
        var holderKey = $"step-{current}";
        await resourcePools.AcquireAsync(
            new ResourcePoolAcquireRequest(
                instanceId,
                holderKey,
                [new ResourcePoolRequirement("benchmark", 1)],
                now,
                now.AddMinutes(5)),
            CancellationToken.None).ConfigureAwait(false);
        return await resourcePools
            .ReleaseAsync(new ResourcePoolReleaseRequest(instanceId, holderKey, now), CancellationToken.None)
            .ConfigureAwait(false);
    }

    [Benchmark]
    public async Task<TimerId> CommitTimerSchedule()
    {
        var seed = 90_000 + Interlocked.Increment(ref sequence);
        var timerId = DeterministicIds.Timer(seed);
        var result = await events.AppendAsync(Schedule(seed, timerId), CancellationToken.None).ConfigureAwait(false);
        if (result.IsFailure)
            throw new InvalidOperationException(result.Error.Message);
        return timerId;
    }

    // Smoke only. The public provider port must refuse to redirect the committed
    // timer to a different stream. Claiming is internal to the durable host.
    internal async Task VerifyTimerOwnershipAsync(TimerId timerId)
    {
        var seed = 90_000 + Interlocked.Increment(ref sequence);
        var other = Schedule(seed, timerId);
        if ((await events.AppendAsync(other, CancellationToken.None)).IsSuccess ||
            (await events.AppendAsync(Schedule(seed, DeterministicIds.Timer(seed)), CancellationToken.None)).IsFailure)
            throw new InvalidOperationException("Timer ownership was not preserved across workflow streams.");
    }

    private ProviderCommitBatch Schedule(int seed, TimerId timerId)
    {
        var instance = DeterministicIds.Instance(seed);
        return new ProviderCommitBatch
        {
            StreamId = new(instance),
            ExpectedVersion = StreamVersion.Empty,
            Events = [ProviderBenchmarkFixtures.StartedEvent(seed, instance, DeterministicIds.Definition(90_000))],
            TimerSchedules = [new TimerScheduleRequest
            {
                TimerId = timerId,
                InstanceId = instance,
                CommandId = DeterministicIds.Command(seed),
                FireAt = now,
                WakeupName = "benchmark"
            }]
        };
    }
}
