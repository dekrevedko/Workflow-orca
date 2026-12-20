using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting.Tests;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-650")]
public sealed class StoppedReservationRecoveryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task SweepAdoptsTheStoppedReservationAfterTerminalAppend(bool granted, bool stopAfterClose) =>
        DurableResourceGrantRaceCertification.VerifyStoppedRecoveryAsync(granted, stopAfterClose, TestContext.Current.CancellationToken);
}

public static partial class DurableResourceGrantRaceCertification
{
    internal static async Task VerifyStoppedRecoveryAsync(bool granted, bool stopAfterClose, CancellationToken token)
    {
        var partition = ResourceGovernancePartitionId.Create($"stopped-{Guid.CreateVersion7():N}");
        await using var host = BuildHost(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), partition);
        var events = host.GetRequiredService<IWorkflowEventStore>();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
        var clock = Assert.IsAssignableFrom<IFencedTimerScheduler>(events).InstanceAuthorityClock;
        var time = DateTimeOffset.UtcNow;
        clock.TestUtcNow = () => time;
        var pools = host.GetRequiredService<IResourcePoolStore>();
        var projections = host.GetRequiredService<IWorkflowProjectionStore>();
        var gate = new InterruptedGrant(granted ? DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted
            : DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted);
        var seed = CreateRuntime(host, gate);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => v)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("slot"))),
                scope => scope.Then<CountedStep>()).End().Build();
        seed.RegisterDefinition(definition);
        await Assert.ThrowsAsync<WorkerStopped>(() => seed.StartOrGetAsync<int, int>($"start-{partition}",
            definition.DefinitionId, definition.DefinitionVersion, 0, token));
        var id = gate.Fact!.InstanceId;
        var protection = gate.Fact.LeaseProtectionToken;

        // Drop the terminal reply before governance has seen any close.
        var probe = new DagEventStoreProbe
        {
            Inner = events,
            AfterAppend = batch =>
            {
                if (batch.Events.Any(e => e is WorkflowTerminalEvent)) throw new WorkerStopped();
            }
        };
        var stop = new DurableCommandProcessor(probe, pools);
        await Assert.ThrowsAsync<WorkerStopped>(() => stop.ProcessAsync(new TerminateWorkflowCommand
        {
            InstanceId = id, CommandId = CommandId.New(), RequestedAt = time
        }, token));
        Assert.Equal(WorkflowInstanceStatus.Terminated, (await events.LoadCheckpointAsync(id, token)).Value.Status);
        Assert.False((await pools.GetReleaseEvidenceAsync(protection, token)).HasValue);
        time = time.AddMinutes(1);
        var due = await authority.DiscoverExpiredAsync(100, token);

        Assert.Contains(id.Value, due);
        var rival = InstanceId.Parse(Guid.CreateVersion7().ToString());
        Assert.Equal(granted ? ResourcePoolAcquireStatus.Queued : ResourcePoolAcquireStatus.Granted,
            (await pools.AcquireAsync(Request(rival, "rival"), token)).Status);
        var replacement = new DurableCommandProcessor(events, pools);
        await using (var busy = await DurableInstanceOwner.TryTakeAsync(replacement.Runtime, id, InstanceControl.None, token))
        {
            Assert.NotNull(busy);
            await DurableScopedReservationRecovery.SweepAsync(events, projections, pools, replacement, TimeProvider.System, token);
            Assert.False((await pools.GetReleaseEvidenceAsync(protection, token)).HasValue);
        }
        if (stopAfterClose)
        {
            var interrupted = new DagEventStoreProbe
            {
                Inner = events,
                BeforeAppend = batch =>
                {
                    if (batch.Events.Any(e => e is WorkflowResourcePoolReleasedEvent)) throw new WorkerStopped();
                }
            };
            await Assert.ThrowsAsync<WorkerStopped>(() => DurableScopedReservationRecovery.SweepAsync(
                interrupted, projections, pools, replacement, TimeProvider.System, token));
            Assert.True((await pools.GetReleaseEvidenceAsync(protection, token)).HasValue);
            time = time.AddMinutes(1);
            Assert.Contains(id.Value, await authority.DiscoverExpiredAsync(100, token));
        }
        await DurableScopedReservationRecovery.SweepAsync(events, projections, pools, replacement, TimeProvider.System, token);
        var receipt = (await pools.GetReleaseEvidenceAsync(protection, token)).Value;
        Assert.Equal(granted ? 1 : 0, receipt.ReleasedTickets.Count);
        Assert.Equal(granted ? "Released" : "CancelledBeforeGrant", (await ObligationAsync(events, id, token)).LeasePhase);
        await DurableScopedReservationRecovery.SweepAsync(events, projections, pools, replacement, TimeProvider.System, token);
        var tail = await events.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        Assert.Single(tail.OfType<WorkflowTerminalEvent>());
        Assert.Single(tail.OfType<WorkflowResourcePoolReleasedEvent>());
        var winner = Assert.Single((await pools.GetPoolAsync("slot", token)).Value.HeldTickets);
        Assert.Equal(rival, winner.HolderInstanceId);
        Assert.Equal(0, host.GetRequiredService<CountedStep>().Calls);
        time = time.AddMinutes(1);
        Assert.DoesNotContain(id.Value, await authority.DiscoverExpiredAsync(100, token));
    }
}
