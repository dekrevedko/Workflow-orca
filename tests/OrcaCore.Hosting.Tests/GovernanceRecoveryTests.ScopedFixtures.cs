using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class GovernanceRecoveryTests
{
    private async Task<ResourcePoolAcquireRequest> PendingScopedRequestAsync(ServiceProvider backing,
        DurableResourcePoolOptions options, ResourcePoolRequirement[] requirements, DateTimeOffset requestedAt, string label,
        Func<ResourcePoolAcquireRequest, Task>? reserveThenDetach = null)
    {
        var events = backing.GetRequiredService<IWorkflowEventStore>();
        var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        Assert.IsAssignableFrom<ICheckpointGuardedResourceGovernanceStore>(governance);
        var step = new ScopedFixtureStep(); InstanceId? instance = null;
        var probe = new DagEventStoreProbe
        {
            Inner = events,
            AfterAppend = batch =>
            {
                if (batch.Checkpoint is not { ContentType: DurableExecutionEnvelopeV2.ContentType } checkpoint) return;
                var pending = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations
                    .SingleOrDefault(row => row.Kind == DurableOwnedObligationKind.Resource);
                if (reserveThenDetach is not null && pending?.LeasePhase == "Held")
                    throw new ScopedPendingCommittedException();
                if (pending?.LeasePhase != "Queued") return;
                Assert.Empty(pending.LeaseTickets); instance = checkpoint.InstanceId;
                throw new ScopedPendingCommittedException();
            }
        };
        var requested = requirements.Select(row => ResourceLeaseRequirement.Require(ResourcePoolName.Create(row.PoolName), row.Count)).ToArray();
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value)
            .AcquireResources(ResourceLeaseRequest.Create(requested[0], requested.Skip(1).ToArray()), scope => scope.Then<ScopedFixtureStep>())
            .End().Build();
        var collection = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(events.GetType(), events).AddSingleton(governance.GetType(), governance)
            .AddSingleton<IWorkflowEventStore>(probe).AddSingleton(backing.GetRequiredService<IWorkflowProjectionStore>())
            .AddSingleton(step).AddLogging();
        collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = options
        }).AddWorkflow(definition);
        await using var host = collection.BuildServiceProvider();
        var registered = host.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        await Assert.ThrowsAsync<ScopedPendingCommittedException>(() => registered.StartOrGetAsync(0,
            StartIdempotencyKey.Create("r07-fixture-" + label + "-" + Guid.CreateVersion7().ToString("N")), token).AsTask());
        Assert.NotNull(instance); Assert.Equal(0, step.Calls);
        var stored = (await events.LoadCheckpointAsync(instance, token)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(stored.Payload);
        var lease = Assert.Single(envelope.OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        Assert.Equal(instance, envelope.InstanceId); Assert.Equal("Queued", lease.LeasePhase);
        Assert.Empty(lease.LeaseTickets); Assert.Empty(stored.RuntimeState.ActiveResourceTickets);
        Assert.Contains(envelope.Fibers, row => row.FiberId == lease.FiberId && row.OwningScopeId == lease.ScopeId &&
            row.Phase is not (DurableFiberPhase.Completed or DurableFiberPhase.Failed or DurableFiberPhase.Cancelled));
        Assert.Equal(requirements.OrderBy(row => row.PoolName), lease.LeaseRequirements.OrderBy(row => row.PoolName));
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            { phase = "R07-inherited-fixture-actual-W-pending", label, stored.InstanceId, stored.StreamVersion, lease, step.Calls }));
        var request = new ResourcePoolAcquireRequest(instance, lease.HolderKey!, lease.LeaseRequirements.ToArray(), requestedAt, null)
        {
            ProtectionToken = LeaseProtectionToken.Parse(lease.ProtectionToken!), FiberId = new FiberId(lease.FiberId),
            ScopeId = lease.ScopeId is null ? null : new ScopeId(lease.ScopeId)
        };
        if (reserveThenDetach is not null)
        {
            // A reservation and a review mark cannot authorize a stop confirmation.
            // Activate the exact group, then terminate before the first body call.
            await reserveThenDetach(request);
            await ProviderCertification.ResourceSettlementCertification.DetachBeforeEntryAsync<ScopedPendingCommittedException>(
                host, instance, token);
            var detached = (await events.LoadCheckpointAsync(instance, token)).Value;
            var stopped = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(detached.Payload).OwnedObligations,
                row => row.Kind == DurableOwnedObligationKind.Resource);
            Assert.Equal("Quarantined", stopped.LeasePhase);
            Assert.Equal(lease.ProtectionToken, stopped.ProtectionToken);
            Assert.Equal(0, step.Calls);
        }
        return request;
    }

    private async Task<string> CaptureScopedCheckpointsAsync(IWorkflowEventStore events, params ResourcePoolAcquireRequest[] requests)
    {
        var checkpoints = new List<object>();
        foreach (var request in requests)
        {
            var checkpoint = (await events.LoadCheckpointAsync(request.HolderInstanceId, token)).Value;
            checkpoints.Add(new { checkpoint.InstanceId, checkpoint.StreamVersion, checkpoint.Status, Payload = checkpoint.Payload.ToArray() });
        }
        return JsonSerializer.Serialize(checkpoints);
    }

    private sealed class ScopedPendingCommittedException : Exception;
    private sealed class ScopedFixtureStep : IStep<int>
    {
        internal int Calls { get; private set; }
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("R07 inherited fixture entered a body before its pending cut.");
        }
    }
}
