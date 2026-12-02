using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public abstract class GovernanceRetryCertificationTests
{
    private const string ResizeExhausted = "Durable resource governance resize could not serialize after repeated conflicts.";
    private static readonly ResourcePoolName Target = ResourcePoolName.Create("database");
    private static readonly ResourcePoolName Rival = ResourcePoolName.Create("cache");
    private readonly ResourceGovernancePartitionId partition = ResourceGovernancePartitionId.Create($"retry-{Guid.NewGuid():N}");

    protected abstract IServiceCollection CreateProviderServices();

    [Fact]
    public async Task ExhaustedResizeLeavesNoMutationAndSameOperationCanBeRetried()
    {
        var token = TestContext.Current.CancellationToken;
        await using var otherHost = BuildHost();
        var other = otherHost.GetRequiredService<IDurableResourcePoolManagement>();
        var pools = otherHost.GetRequiredService<IResourcePoolStore>();
        var held = await pools.AcquireAsync(Request("holder"), token);
        var queued = await pools.AcquireAsync(Request("waiter"), token);
        Assert.Equal(ResourcePoolAcquireStatus.Granted, held.Status);
        Assert.Equal(ResourcePoolAcquireStatus.Queued, queued.Status);
        var before = await other.GetAsync(Target, token);
        var originalTarget = (await pools.GetPoolAsync(Target.Value, token)).Value;
        var audit = otherHost.GetRequiredService<IDurableResourceGovernanceStore>();
        var initialHead = await audit.LoadLatestAsync(partition, token);
        var initialVersion = initialHead.Version;

        await using var raw = CreateProviderServices().BuildServiceProvider();
        var probe = new CompetingResizeStore(raw.GetRequiredService<IDurableResourceGovernanceStore>(), other);
        await using var victimHost = BuildHost(probe);
        var victim = victimHost.GetRequiredService<IDurableResourcePoolManagement>();
        var operation = ResourcePoolOperationId.Create("victim");
        DurableResourcePoolResizeResult? outcome = null; Exception? error = null;
        try { outcome = await victim.ResizeAsync(Target, 2, operation, token); } catch (Exception caught) { error = caught; }
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-native-retry-call-outcome", initialVersion,
            outcome = outcome is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(outcome, outcome.GetType()),
            errorType = error?.GetType().FullName, error?.Message, attempts = probe.Attempts }));
        Assert.True(error?.GetType() == typeof(InvalidOperationException) && outcome is null, "R07.ExhaustedNativeCASDoesNotReportApplied:");
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(ResizeExhausted, failure.Message);
        Assert.Equal(32, probe.Conflicts);
        Assert.Equal(initialVersion + 32, (await audit.LoadAsync(partition, token)).Version);
        Assert.Equal(before, await other.GetAsync(Target, token));
        var persisted = (await pools.GetPoolAsync(Target.Value, token)).Value;
        Assert.Equal(Assert.Single(held.Tickets), Assert.Single(persisted.HeldTickets));
        Assert.Equal(queued.QueuedWaiter!.WaiterId, Assert.Single(persisted.QueuedWaiters).WaiterId);
        Assert.Equal(JsonSerializer.Serialize(originalTarget), JsonSerializer.Serialize(persisted));
        Assert.Equal(JsonSerializer.Serialize(queued.QueuedWaiter), JsonSerializer.Serialize(Assert.Single(persisted.QueuedWaiters)));
        var exhaustedHead = await audit.LoadLatestAsync(partition, token);
        using (var state = JsonDocument.Parse(exhaustedHead.Record!.Payload))
        {
            using var initialState = JsonDocument.Parse(initialHead.Record!.Payload);
            foreach (var field in new[] { "Tickets", "Waiters" })
                Assert.True(JsonElement.DeepEquals(initialState.RootElement.GetProperty("State").GetProperty(field), state.RootElement.GetProperty("State").GetProperty(field)), "R07.ExhaustionPreservesCompleteTicketAndWaiter:");
            var bindings = state.RootElement.GetProperty("State").GetProperty("ResizeOperations").EnumerateArray().ToArray();
            Assert.Equal(32, bindings.Length);
            Assert.DoesNotContain(bindings, row => row.GetProperty("OperationId").GetString() == operation.Value);
            Assert.Equal(Enumerable.Range(0, 32).Select(i => "rival-" + i), bindings.Select(row => row.GetProperty("OperationId").GetString()));
        }
        Assert.Equal(Enumerable.Range(0, 32).Select(i => initialVersion + i), probe.Attempts.Select(row => row.Expected));

        await using var restarted = BuildHost();
        var recovery = restarted.GetRequiredService<IDurableResourcePoolManagement>();
        var applied = Assert.IsType<DurableResourcePoolResizeResult.Applied>(await recovery.ResizeAsync(Target, 2, operation, token));
        var expectedApplied = new DurableResourcePoolResizeResult.Applied(operation, Target, 2,
            new(Target, 2, 2, 0, 0, Assert.Single(held.Tickets).ReviewDeadline));
        Assert.Equal(expectedApplied, applied);
        var afterApplied = await audit.LoadLatestAsync(partition, token); Assert.Equal(initialVersion + 33, afterApplied.Version);
        var promoted = (await pools.GetPoolAsync(Target.Value, token)).Value;
        Assert.Equal(2, promoted.Capacity); Assert.Equal(0, promoted.AvailableCapacity); Assert.Empty(promoted.QueuedWaiters);
        Assert.Equal(2, promoted.HeldTickets.Count); Assert.Contains(Assert.Single(held.Tickets), promoted.HeldTickets);
        var successor = Assert.Single(promoted.HeldTickets, row => row.HolderInstanceId.Equals(queued.QueuedWaiter.HolderInstanceId));
        Assert.NotEqual(Assert.Single(held.Tickets).TicketId, successor.TicketId); Assert.Equal(Target.Value, successor.PoolName); Assert.Equal(1, successor.Count);
        Assert.Equal(queued.QueuedWaiter.HolderKey, successor.HolderKey); Assert.Equal(queued.QueuedWaiter.FiberId, successor.FiberId); Assert.Equal(queued.QueuedWaiter.ScopeId, successor.ScopeId);
        Assert.Equal(Assert.Single(held.Tickets).ProviderGeneration + 1, successor.ProviderGeneration);
        var replay = await other.ResizeAsync(Target, 2, operation, token); Assert.Equal(expectedApplied, replay);
        var conflict = await other.ResizeAsync(Target, 3, operation, token);
        Assert.Equal(new DurableResourcePoolResizeResult.Conflict(operation, Target, 2, Target, 3), conflict);
        Assert.Equal(initialVersion + 33, (await audit.LoadAsync(partition, token)).Version);
        var final = await audit.LoadLatestAsync(partition, token);
        Assert.Equal(afterApplied.Version, final.Version); Assert.Equal(afterApplied.Record!.Checksum, final.Record!.Checksum);
        Assert.Equal(afterApplied.Record.Payload.ToArray(), final.Record.Payload.ToArray());
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
        {
            phase = "R07-native-exhausted-retry", partition, nativeStore = audit.GetType().FullName, initialVersion,
            initial = new { initialHead.Record!.Sequence, initialHead.Record.FormatId, initialHead.Record.Checksum, payload = Convert.ToBase64String(initialHead.Record.Payload.Span) },
            exhausted = new { exhaustedHead.Version, exhaustedHead.Record!.Checksum, payload = Convert.ToBase64String(exhaustedHead.Record.Payload.Span) },
            final = new { final.Version, final.Record!.Checksum, payload = Convert.ToBase64String(final.Record.Payload.Span) },
            held, queued, before, originalTarget, persisted, promoted, attempts = probe.Attempts, applied,
            afterApplied = new { afterApplied.Version, afterApplied.Record!.Checksum, payload = Convert.ToBase64String(afterApplied.Record.Payload.Span) },
            replay = JsonSerializer.SerializeToElement(replay, replay.GetType()), conflict = JsonSerializer.SerializeToElement(conflict, conflict.GetType())
        }));
    }

    [Fact(Explicit = true)]
    public async Task MeasureConcurrentResizeBurst()
    {
        const int hosts = 6;
        const int requests = 36;
        var token = TestContext.Current.CancellationToken;
        var providers = new List<ServiceProvider>();
        try
        {
            var clients = new List<IDurableResourcePoolManagement>();
            for (var i = 0; i < hosts; i++)
            {
                var host = BuildHost();
                providers.Add(host);
                var management = host.GetRequiredService<IDurableResourcePoolManagement>();
                await management.GetAsync(Target, token);
                clients.Add(management);
            }

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, requests).Select(async i =>
            {
                var operation = ResourcePoolOperationId.Create($"burst-{i}");
                var capacity = 2 + i;
                await start.Task.WaitAsync(token);
                var began = Stopwatch.GetTimestamp();
                try
                {
                    var result = await clients[i % hosts].ResizeAsync(Target, capacity, operation, token);
                    Assert.Equal(capacity, Assert.IsType<DurableResourcePoolResizeResult.Applied>(result).Snapshot.ConfiguredCapacity);
                    return (operation, capacity, applied: true, elapsed: Stopwatch.GetElapsedTime(began));
                }
                catch (InvalidOperationException e) when (e.Message == ResizeExhausted)
                {
                    return (operation, capacity, applied: false, elapsed: Stopwatch.GetElapsedTime(began));
                }
            }).ToArray();
            var began = Stopwatch.GetTimestamp();
            start.SetResult();
            var outcomes = await Task.WhenAll(calls);
            var duration = Stopwatch.GetElapsedTime(began);
            var ordered = outcomes.Select(o => o.elapsed.TotalMilliseconds).Order().ToArray();
            var committed = outcomes.Count(o => o.applied);
            var output = TestContext.Current.TestOutputHelper!;
            output.WriteLine($"hosts={hosts} requests={requests} committed={committed} exhausted={requests - committed} wall_ms={duration.TotalMilliseconds:F1} p50_ms={ordered[(requests - 1) / 2]:F1} p95_ms={ordered[(int)Math.Ceiling(requests * .95) - 1]:F1} max_ms={ordered[^1]:F1}");
            foreach (var call in outcomes)
                output.WriteLine($"{call.operation.Value} applied={call.applied} ms={call.elapsed.TotalMilliseconds:F1}");

            var audit = providers[0].GetRequiredService<IDurableResourceGovernanceStore>();
            long version = 1 + committed;
            Assert.Equal(version, (await audit.LoadAsync(partition, token)).Version);
            var final = await clients[0].GetAsync(Target, token);
            Assert.Contains(outcomes, o => o.applied && o.capacity == final.ConfiguredCapacity);
            Assert.Equal(new DurableResourcePoolSnapshot(Target, final.ConfiguredCapacity, 0, 0, 0, null), final);
            foreach (var call in outcomes)
            {
                var replay = await clients[0].ResizeAsync(Target, call.capacity, call.operation, token);
                Assert.Equal(call.capacity, Assert.IsType<DurableResourcePoolResizeResult.Applied>(replay).Capacity);
                if (!call.applied)
                    version++;
                Assert.Equal(version, (await audit.LoadLatestAsync(partition, token)).Version);
            }
        }
        finally
        {
            foreach (var host in providers)
                await host.DisposeAsync();
        }
    }

    private static ResourcePoolAcquireRequest Request(string holder) =>
        new(InstanceId.Parse(Guid.NewGuid().ToString()), holder, [new ResourcePoolRequirement(Target.Value, 1)], DateTimeOffset.UtcNow, null);

    private ServiceProvider BuildHost(IDurableResourceGovernanceStore? store = null)
    {
        var services = CreateProviderServices();
        if (store is not null)
            services.AddSingleton(store);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions
            {
                PartitionId = partition,
                Pools = [DurableResourcePoolDefinition.Create(Target, 1, TimeSpan.FromHours(1)),
                         DurableResourcePoolDefinition.Create(Rival, 1, TimeSpan.FromHours(1))]
            }
        });
        return services.BuildServiceProvider();
    }

    private sealed class CompetingResizeStore(IDurableResourceGovernanceStore inner, IDurableResourcePoolManagement other) : IDurableResourceGovernanceStore
    {
        internal sealed record Attempt(long Expected, long CompetingVersion, long ActualConflict, string CompetingOperation, string CompetingChecksum);
        public List<Attempt> Attempts { get; } = [];
        public int Conflicts { get; private set; }

        public ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId id, CancellationToken token) =>
            inner.LoadLatestAsync(id, token);

        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId id, CancellationToken token) =>
            inner.LoadAsync(id, token);

        public async ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId id, long expectedVersion,
            IReadOnlyList<ResourceGovernanceRecord> records, CancellationToken token)
        {
            if (Conflicts >= 32)
                return await inner.AppendAsync(id, expectedVersion, records, token);

            Assert.Equal(expectedVersion, (await inner.LoadLatestAsync(id, token)).Version);
            var operation = ResourcePoolOperationId.Create($"rival-{Conflicts}");
            var competing = await other.ResizeAsync(Rival, Conflicts + 2, operation, token);
            Assert.IsType<DurableResourcePoolResizeResult.Applied>(competing);
            var committed = await inner.LoadLatestAsync(id, token); Assert.Equal(expectedVersion + 1, committed.Version);
            var result = await inner.AppendAsync(id, expectedVersion, records, token);
            Assert.Equal(new ResourceGovernanceAppendResult.Conflict(expectedVersion + 1), result);
            var after = await inner.LoadLatestAsync(id, token);
            Assert.Equal(committed.Version, after.Version); Assert.Equal(committed.Record!.Checksum, after.Record!.Checksum);
            Assert.Equal(committed.Record.Payload.ToArray(), after.Record.Payload.ToArray());
            Attempts.Add(new(expectedVersion, committed.Version, Assert.IsType<ResourceGovernanceAppendResult.Conflict>(result).ActualVersion,
                operation.Value, committed.Record.Checksum));
            Conflicts++;
            return result;
        }
    }
}
