using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ResourceOwnershipConfirmationTests
{
    [Fact]
    public async Task ReservationFact_ReportsActualPartitionAndCommittedPosition()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new Fixture();
        var pools = fixture.Host.GetRequiredService<IResourcePoolStore>();
        await pools.GetPoolAsync("X", ct);
        // Real unrelated mutations deliberately separate G position from ticket generation.
        var management = fixture.Host.GetRequiredService<IDurableResourcePoolManagement>();
        await management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("prior-1"), ct);
        await management.ResizeAsync(ResourcePoolName.Create("X"), 2, ResourcePoolOperationId.Create("prior-2"), ct);
        var gate = new ObserveGate(fixture.Governance, fixture.Partition);
        await Assert.ThrowsAsync<Stopped>(() => fixture.Runtime(gate).StartOrGetAsync<string, State>("metadata",
            fixture.Definition.DefinitionId, fixture.Definition.DefinitionVersion, "start", ct));
        var fact = Assert.IsType<DurableResourceLeaseCommitBarrierFact>(gate.Fact);
        Assert.True(fixture.Partition.Equals(fact.PartitionId), "R03.ActualPartition: reservation cut must name the selected partition");
        Assert.True(fact.GovernanceVersion == gate.ActualVersion, "R03.ActualGovernancePosition: generation is not a governance stream version");
        Assert.NotEqual(fact.Tickets.Max(t => t.ProviderGeneration), gate.ActualVersion);
        Assert.Equal(0, fixture.Body.Calls);
    }

    [Fact]
    public async Task NullGate_ConfirmsActiveOwnershipBeforePhysicalBodyEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new Fixture();
        var result = await fixture.Runtime().StartOrGetAsync<string, State>("null-gate",
            fixture.Definition.DefinitionId, fixture.Definition.DefinitionVersion, "start", ct);
        Assert.Equal(1, fixture.Body.Calls);
        Assert.True(fixture.Body.ConfirmedAtEntry, "R03.OwnershipConfirmationPrecedesBody: Null gate execution requires a durable active-owner receipt before physical entry");
        Assert.Equal(WorkflowInstanceStatus.Completed, (await fixture.Workflows.LoadCheckpointAsync(result.InstanceId, ct)).Value.Status);
    }

    [Fact]
    public void BarrierFact_ConstructorDefendsTicketSnapshot()
    {
        var original = Ticket("X", 1);
        var input = new[] { original };
        var fact = Fact(input);
        input[0] = Ticket("Y", 2);
        Assert.True(fact.Tickets[0] == original, "R03.ImmutableConstructor: mutating the caller array must not change an emitted fact");
        if (fact.Tickets is IList<DurableResourceLeaseTicketSnapshot> list)
            Assert.Throws<NotSupportedException>(() => list[0] = Ticket("Z", 3));
    }

    [Fact]
    public void BarrierFact_WithDefendsTicketSnapshot()
    {
        var original = Ticket("X", 1);
        var input = new[] { original };
        var fact = Fact([]) with { Tickets = input };
        input[0] = Ticket("Y", 2);
        Assert.True(fact.Tickets[0] == original, "R03.ImmutableWith: assigning a ticket array through with must snapshot it");
    }

    [Fact]
    public void BarrierFact_EqualityUsesWholeTicketValue()
    {
        var original = Fact([Ticket("X", 1), Ticket("Y", 2)]);
        var equal = original with { Tickets = original.Tickets.Select(t => t with { }).Reverse().ToArray() };
        Assert.True(original.Equals(equal), "R03.StructuralFactEquality: equal canonical ticket values must compare equal across materialization");
        Assert.Equal(original.GetHashCode(), equal.GetHashCode());
        Assert.NotEqual(original, equal with { Tickets = [Ticket("X", 1), Ticket("Y", 3)] });
    }

    [Fact]
    public void BarrierFact_RoundtripPreservesStructuralValueAndSnapshot()
    {
        var original = Fact([Ticket("Y", 2), Ticket("X", 1)]);
        var decoded = JsonSerializer.Deserialize<DurableResourceLeaseCommitBarrierFact>(JsonSerializer.Serialize(original));
        Assert.Equal(original, decoded); Assert.Equal(original.GetHashCode(), decoded!.GetHashCode());
        if (decoded.Tickets is IList<DurableResourceLeaseTicketSnapshot> list)
            Assert.Throws<NotSupportedException>(() => list[0] = Ticket("Z", 3));
    }

    private static DurableResourceLeaseTicketSnapshot Ticket(string pool, int units) =>
        new(pool == "X" ? "00000000000000000000000000000001" : "00000000000000000000000000000002",
            ResourcePoolName.Create(pool), units, 1, DateTimeOffset.MaxValue, false);

    private static DurableResourceLeaseCommitBarrierFact Fact(IReadOnlyList<DurableResourceLeaseTicketSnapshot> tickets) =>
        new(DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted, ResourceGovernancePartitionId.Create("facts"),
            "obligation", InstanceId.Parse("00000000-0000-0000-0000-000000000001"), 0, "root", "root",
            LeaseProtectionToken.Parse("lease/facts"), 4, 9, tickets);

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly ResourceGovernancePartitionId Partition = ResourceGovernancePartitionId.Create("r03-observation");
        internal readonly ServiceProvider Host;
        internal readonly ProbeBody Body;
        internal readonly DurableWorkflowDefinition<string> Definition;
        internal IWorkflowEventStore Workflows => Host.GetRequiredService<IWorkflowEventStore>();
        internal IDurableResourceGovernanceStore Governance => Host.GetRequiredService<IDurableResourceGovernanceStore>();
        internal Fixture()
        {
            var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new DurableResourcePoolOptions { PartitionId = Partition,
                    Pools = [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 2, TimeSpan.FromHours(1)),
                        DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(1))] }
            });
            Host = services.BuildServiceProvider();
            Body = new ProbeBody(Governance, Partition);
            Definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State())
                .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")),
                    ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y"), 2)), lease => lease.Then<ProbeBody>()).End().Build();
        }
        internal DurableWorkflowRuntime Runtime(IDurableResourceLeaseCertificationGate? gate = null)
        {
            var processor = new DurableCommandProcessor(Workflows, Host.GetRequiredService<IResourcePoolStore>())
                { LeaseCertificationGate = gate ?? NullDurableResourceLeaseCertificationGate.Instance };
            var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(new BodyServices(Body)), TimeProvider.System);
            runtime.RegisterDefinition(Definition);
            return runtime;
        }
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }
    private sealed class State;
    private sealed class BodyServices(ProbeBody body) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(ProbeBody) ? body : null;
    }
    private sealed class ProbeBody(IDurableResourceGovernanceStore governance, ResourceGovernancePartitionId partition) : IStep<State>
    {
        internal int Calls;
        internal bool ConfirmedAtEntry;
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            Calls++;
            var head = await governance.LoadLatestAsync(partition, cancellationToken);
            using var document = JsonDocument.Parse(head.Record!.Payload);
            ConfirmedAtEntry = document.RootElement.GetProperty("State").TryGetProperty("OwnershipConfirmations", out var receipts) &&
                receipts.EnumerateArray().Any(r => r.GetProperty("ProtectionToken").GetString() == context.ResourceLease!.ProtectionToken.Value);
            return new StepResult.Completed();
        }
    }
    private sealed class Stopped : Exception;
    private sealed class ObserveGate(IDurableResourceGovernanceStore governance, ResourceGovernancePartitionId partition) : IDurableResourceLeaseCertificationGate
    {
        internal DurableResourceLeaseCommitBarrierFact? Fact;
        internal long ActualVersion;
        public async ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact, CancellationToken cancellationToken = default)
        {
            if (fact.Barrier != DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted) return;
            Fact = fact;
            ActualVersion = (await governance.LoadLatestAsync(partition, cancellationToken)).Version;
            throw new Stopped();
        }
    }
}
