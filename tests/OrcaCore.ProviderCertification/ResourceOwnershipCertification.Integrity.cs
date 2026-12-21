using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceOwnershipCertification
{
    private static async Task<bool> PreJournalIntegrityAsync(Fixture f, Case schedule)
    {
        await EditAsync(f.Governance, f.Partition, state =>
        {
            var tickets = state["Tickets"]!.AsArray();
            if (schedule == Case.PreJournalMissingAll) tickets.Clear();
            else if (schedule == Case.PreJournalMissingSecond) tickets.Remove(tickets.Single(t => t!["PoolName"]!.GetValue<string>() == "Y"));
            else if (schedule == Case.PreJournalReplacedSecond) tickets.Single(t => t!["PoolName"]!.GetValue<string>() == "Y")!["TicketId"] = Guid.CreateVersion7().ToString("N");
            else if (schedule == Case.CorruptOriginAtReplay) state["ReservationProvenance"]![0]!["ObligationId"] = "wrong-obligation";
            else state["ReservationProvenance"]![0]!["WorkflowVersion"] = f.Checkpoint.StreamVersion.Value + 100;
        }, f.Ct);
        var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        await using var cold = f.Actor(); var gate = new Capture(null, f);
        ResourcePoolAcquireResult? rejected = null;
        try { rejected = await cold.GetRequiredService<IResourcePoolStore>().AcquireAsync(f.Request, f.Ct); }
        catch (InvalidOperationException) { /* Inspect the raw committed state before classifying a damaged reply. */ }
        AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct), "R03.NoDuplicateReservation");
        Assert.True(rejected?.Status == ResourcePoolAcquireStatus.Rejected,
            "R03.PreJournalIntegrity: a damaged committed reservation must never grant again or enqueue");
        Assert.Empty((await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(p => p.QueuedWaiters));
        Assert.Empty(await f.Events.LoadTailAsync(new(f.Instance), f.Checkpoint.StreamVersion, f.Ct));
        Assert.Equal(0, f.Body.Calls);
        var result = await f.Runtime(cold, gate).DriveAsync(f.Instance, f.Ct);
        Assert.Equal(DurableSegmentOutcome.Parked, result.Outcome);
        Assert.Empty(gate.Facts); Assert.Equal(0, f.Body.Calls);
        AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct), "R03.NoFalseB2OnReplay");
        return true;
    }

    private static async Task PromotionCutIsolationAsync(Fixture f)
    {
        var blocker = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "blocker", [new("Y", 2)], DateTimeOffset.UtcNow, null);
        Assert.Equal(ResourcePoolAcquireStatus.Granted, (await f.Pools.AcquireAsync(blocker, f.Ct)).Status);
        Assert.Equal(ResourcePoolAcquireStatus.Queued, (await f.Pools.AcquireAsync(f.Request, f.Ct)).Status);
        var publishing = new Capture(DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted, f);
        var other = new Capture(null, f);
        await using var actor = f.Actor(promotionGate: publishing);
        await using var independent = f.Actor(promotionGate: other);
        // Later processors, including Null, cannot redirect an immutable host gate.
        _ = new DurableCommandProcessor(f.Events, actor.GetRequiredService<IResourcePoolStore>());
        _ = new DurableCommandProcessor(f.Events, actor.GetRequiredService<IResourcePoolStore>()) { LeaseCertificationGate = other };
        var operation = ResourcePoolOperationId.Create("promotion-cut");
        await Assert.ThrowsAsync<Cut>(async () => await actor.GetRequiredService<IDurableResourcePoolManagement>()
            .ResizeAsync(ResourcePoolName.Create("Y"), 4, operation, f.Ct));
        var fact = Assert.Single(publishing.Facts); Assert.Empty(other.Facts);
        var observation = Assert.Single(publishing.Observations);
        Assert.Equal(observation.Head.Version, fact.GovernanceVersion);
        Assert.Equal(f.Checkpoint.StreamVersion.Value, fact.WorkflowVersion);
        Assert.Empty((await f.Events.LoadTailAsync(new(f.Instance), StreamVersion.Empty, f.Ct)).OfType<WorkflowResourcePoolAcquiredEvent>());
        Assert.Equal(0, f.Body.Calls);
        var head = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        Assert.IsType<DurableResourcePoolResizeResult.Applied>(await actor.GetRequiredService<IDurableResourcePoolManagement>()
            .ResizeAsync(ResourcePoolName.Create("Y"), 4, operation, f.Ct));
        Assert.Single(publishing.Facts); AssertHead(head, await f.Governance.LoadLatestAsync(f.Partition, f.Ct), "R03.PromotionReplyLossReplay");
        await f.Pools.ReleaseAsync(new(blocker.HolderInstanceId, blocker.HolderKey, DateTimeOffset.UtcNow), f.Ct);
        f.Original = await f.TicketsAsync();
        await using var cold = f.Actor();
        var pools = cold.GetRequiredService<IResourcePoolStore>();
        var acquired = await pools.AcquireAsync(f.Request, f.Ct);
        var proof = await ((IDurableResourceLeaseOwnershipStore)pools).ReadReservationAsync(f.Owner, acquired.Tickets,
            (await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value.StreamVersion.Value, f.Ct);
        Assert.NotNull(proof); Assert.Equal(fact.GovernanceVersion, proof.Position.Version);
        Assert.Equal(fact.Tickets.Select(t => t.TicketId), proof.Tickets.Select(t => t.TicketId.ToString("N")));
        Assert.Empty(other.Facts);
    }

    private static async Task TwoSiblingActivationsAsync(Fixture f)
    {
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")), ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y")));
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => 0)
            .Parallel<int>(branches => branches
                .Branch(AuthoredBranchId.Create("A"), s => s.Value,
                    branch => branch.AcquireResources(request, lease => lease.Then<Body>().Return(_ => 1)))
                .Branch(AuthoredBranchId.Create("B"), s => s.Value,
                    branch => branch.AcquireResources(request, lease => lease.Then<Body>().Return(_ => 2))))
            .WhenAll((snapshot, _) => snapshot.Value).End().Build();
        DurableWorkflowRuntime Runtime(Capture? gate = null)
        {
            var processor = new DurableCommandProcessor(f.Events, f.Pools)
                { LeaseCertificationGate = gate ?? (IDurableResourceLeaseCertificationGate)NullDurableResourceLeaseCertificationGate.Instance };
            var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(f.Host), TimeProvider.System);
            runtime.RegisterDefinition(definition); return runtime;
        }
        var blocker = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "blocker", [new("X", 2), new("Y", 2)], DateTimeOffset.UtcNow, null);
        Assert.Equal(ResourcePoolAcquireStatus.Granted, (await f.Pools.AcquireAsync(blocker, f.Ct)).Status);
        var handle = await Runtime().StartOrGetAsync<string, int>(f.Partition.Value + "-siblings", definition.DefinitionId, definition.DefinitionVersion, "start", f.Ct);
        var pending = (await f.Events.LoadCheckpointAsync(handle.InstanceId, f.Ct)).Value;
        var siblings = DurableExecutionEnvelopeV2.Deserialize(pending.Payload).OwnedObligations
            .Where(o => o.Kind == DurableOwnedObligationKind.Resource).ToArray();
        Assert.Equal(2, siblings.Length);
        var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        foreach (var lease in siblings)
        {
            Assert.NotNull(lease.ScopeId);
            var missingScope = new ResourcePoolAcquireRequest(handle.InstanceId, lease.HolderKey!,
                lease.LeaseRequirements, DateTimeOffset.UtcNow, null)
            {
                FiberId = new FiberId(lease.FiberId),
                ProtectionToken = LeaseProtectionToken.Parse(lease.ProtectionToken!)
            };
            Assert.Equal(ResourcePoolAcquireStatus.Rejected, (await f.Pools.AcquireAsync(missingScope, f.Ct)).Status);
            AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct), "R03.MissingScopeReadOnly");
        }
        Assert.Equal(2, (await f.Pools.GetPoolAsync("X", f.Ct)).Value.QueuedWaiters.Count);
        await f.Pools.ReleaseAsync(new(blocker.HolderInstanceId, blocker.HolderKey, DateTimeOffset.UtcNow), f.Ct);
        var gate = new Capture(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, f);
        await Assert.ThrowsAsync<Cut>(() => Runtime(gate).DriveAsync(handle.InstanceId, f.Ct));
        var activationRows = gate.Observations.Where(o => o.Fact.Barrier == DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted).ToArray();
        Assert.Equal(2, activationRows.Length);
        Assert.Equal(2, activationRows.Select(o => o.Fact.LeaseProtectionToken).Distinct().Count());
        Assert.Single(activationRows.Select(o => o.Fact.WorkflowVersion).Distinct());
        foreach (var row in activationRows)
        {
            Assert.Equal(row.Checkpoint.StreamVersion.Value, row.Fact.WorkflowVersion);
            using var raw = JsonDocument.Parse(row.Head.Record!.Payload);
            Assert.Empty(raw.RootElement.GetProperty("State").GetProperty("OwnershipConfirmations").EnumerateArray());
        }
        Assert.Equal(0, f.Body.Calls);
        for (var turn = 0; turn < 16 && (await f.Events.LoadCheckpointAsync(handle.InstanceId, f.Ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
            await Runtime().DriveAsync(handle.InstanceId, f.Ct);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await f.Events.LoadCheckpointAsync(handle.InstanceId, f.Ct)).Value.Status);
        Assert.Equal(2, f.Body.Calls);
        Assert.Empty((await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(p => p.HeldTickets));
    }
}
