using OrcaCore.Durable.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceWakeCertification
{
    private static async Task RearmAsync(Fixture f, Type? providerType)
    {
        var first = new Port(f) { Inner = f.EventStore }; var sender = f.Actor(first, ingressOnly: true);
        var e1 = f.Event("E1", correlation: true);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await sender.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(e1, f.Ct));
        var firstMatch = Assert.Single(first.Returned, row => row.Result.IsSuccess).Batch;
        await f.AssertPendingAsync(e1, firstMatch); await f.DrainEarlierSignalsAsync();
        var expectedRearmW = await f.VersionAsync();

        var ready = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => release.TrySetResult());
        var stopped = f.Cancellation(); var losingPort = new Port(f) { Inner = f.EventStore };
        losingPort.BeforeNative = async (batch, token) =>
        {
            if (batch.StreamId.InstanceId.Equals(f.Instance) && batch.ExpectedVersion.Equals(expectedRearmW) &&
                batch.Events.OfType<WorkflowResourcePoolQueuedEvent>().Any(row => row.WaitId.Equals(f.Wait.WaitId)) && ready.TrySetResult(batch))
                await release.Task.WaitAsync(token);
        };
        losingPort.AfterNative = (batch, result) =>
        {
            if (ready.Task.IsCompletedSuccessfully && ReferenceEquals(batch, ready.Task.Result) && result.IsFailure)
            { stopped.Cancel(); throw new OperationCanceledException(stopped.Token); }
        };
        var losing = f.Runtime(f.Actor(losingPort), losingPort).DriveAsync(f.Instance, stopped.Token); f.Tasks.Add(losing);
        var stale = await AwaitPreparedAsync(ready.Task, losing, f.Ct);
        AssertQueuedResume(f, stale);
        Assert.Empty(stale.InboxOperations); Assert.Empty(stale.InboxRouteMutations);
        await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Instance, f.Ct);
        var winnerPort = new Port(f) { Inner = f.EventStore };
        await f.Runtime(f.Actor(winnerPort), winnerPort).DriveAsync(f.Instance, f.Ct);
        var rearm = Assert.Single(winnerPort.Returned, row => row.Result.IsSuccess && row.Batch.Events.OfType<WorkflowResourcePoolQueuedEvent>().Any()).Batch;
        Assert.Equal(stale.ExpectedVersion, rearm.ExpectedVersion); AssertQueuedResume(f, rearm);
        var consumed = Assert.Single(rearm.Events.OfType<WorkflowResumeConsumedEvent>());
        var queued = Assert.Single(rearm.Events.OfType<WorkflowResourcePoolQueuedEvent>());
        Assert.Equal(consumed.CommandId, queued.CommandId); Assert.Equal(f.Wait.WaitId, consumed.WaitId);
        var checkpoint = await f.CheckpointAsync(); var active = Assert.Single(checkpoint.RuntimeState.ActiveWaits);
        Assert.Equal(f.Wait, active); Assert.Empty(checkpoint.RuntimeState.PendingResumes); Assert.Empty(checkpoint.RuntimeState.ActiveResourceTickets);
        AssertOccurrence(f, DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload));
        Assert.DoesNotContain(f.Facts.Rows, row => row.Barrier == OrcaCore.Engine.Durable.ResourceGovernance.DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed);
        Assert.DoesNotContain(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers, fiber => fiber.AttemptInFlight);
        Assert.Equal(InboxRecordState.Applied, (await f.InboxStore.GetByEventIdAsync(e1.EventId, f.Ct)).Value.State);
        Assert.Empty(await f.TicketsAsync()); Assert.Equal(0, f.Body.Calls);
        var rearmedW = await f.VersionAsync(); var rearmedG = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await sender.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(e1, f.Ct));
        Assert.Equal(rearmedW, await f.VersionAsync());
        Assert.Equal(rearmedG, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        await f.ObserveAsync("E1-applied-same-wait-rearmed-duplicate-no-E2");
        await f.DrainEarlierSignalsAsync(); await f.PromoteAsync(); f.Clock.Now = f.Deadline.AddSeconds(-1);

        var e2 = f.Event("E2", correlation: true); var acceptanceCut = new Port(f) { Inner = f.EventStore };
        acceptanceCut.AfterAcceptance = (accepted, result, _) =>
        {
            Assert.Equal(e2.EventId, accepted.Envelope.EventId);
            Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, result.Disposition);
            throw new AcceptedCut(); // Real durable acceptance; original sender never gets to delivery.
        };
        var cutSender = f.Actor(acceptanceCut, ingressOnly: true);
        await Assert.ThrowsAsync<AcceptedCut>(() => cutSender.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(e2, f.Ct).AsTask());
        await cutSender.DisposeAsync();
        Assert.Equal(InboxRecordState.Received, (await f.InboxStore.GetByEventIdAsync(e2.EventId, f.Ct)).Value.State);
        Assert.Equal(rearmedW, await f.VersionAsync());
        Assert.Empty(acceptanceCut.Candidates);
        var duplicate = new Port(f) { Inner = f.EventStore }; var dupSender = f.Actor(duplicate, ingressOnly: true);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await dupSender.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(e1, f.Ct));
        Assert.True(duplicate.Returned.Count(row => row.Result.IsSuccess && row.Batch.Events.OfType<WorkflowWaitMatchedEvent>().Any()) == 1,
            "R04.DuplicateDrivesNextReceivedEvent: duplicate E1 must transfer pending E2 through the real inbox match");
        var e2Match = Assert.Single(duplicate.Returned, row => row.Result.IsSuccess).Batch;
        await f.AssertPendingAsync(e2, e2Match); await f.ObserveAsync("duplicate-E1-matched-real-E2-before-stale-append");
        var pendingW = await f.VersionAsync(); var governance = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        release.TrySetResult();
        Assert.IsAssignableFrom<OperationCanceledException>(await Record.ExceptionAsync(() => losing));
        var native = Assert.Single(losingPort.Returned).Result; Assert.True(native.IsFailure);
        Assert.True(stopped.IsCancellationRequested);
        var versionConflict = EventStoreConflict.ExpectedVersionMismatch(stale.ExpectedVersion, pendingW).Error;
        Assert.Equal(providerType is null ? versionConflict.Message : InstanceAuthority.Conflict().Error.Message, native.Error.Message);
        // The real loser was superseded. Give only the test replay a fresh
        // grant so that an omitted expected-version predicate still fails.
        var versionOnly = await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, stale, f.Ct);
        Assert.True(versionOnly.IsFailure);
        Assert.Equal(versionConflict.Message, versionOnly.Error.Message);
        await AssertExpiredGrantAsync(f, stale, pendingW);
        Assert.Equal(pendingW, await f.VersionAsync());
        Assert.Equal(governance.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        await f.AssertPendingAsync(e2, e2Match);
        foreach (var signal in stale.OutboxRecords) Assert.False((await f.OutboxStore.GetStateAsync(signal.OutboxRecordId, f.Ct)).HasValue);
        Assert.Equal(f.Original, await f.TicketsAsync());
        await sender.DisposeAsync(); await dupSender.DisposeAsync();

        var outbox = new OutboxProbe(f.OutboxStore); var owner = new Port(f) { Inner = f.EventStore };
        var pump = f.PumpAsync(outbox, owner); f.Tasks.Add(pump); await AwaitBodyAsync(f, pump);
        await AssertOwnedBodyAsync(f, outbox, owner, e2Match, e2, priorConsumes: 1);
        await FinishBodyAsync(f, outbox, pump, e2Match);
    }

    private static async Task AssertExpiredGrantAsync(Fixture f, ProviderCommitBatch stale,
        Abstractions.Ids.StreamVersion current)
    {
        Assert.NotNull(stale.Owner);
        var expired = await f.EventStore.AppendAsync(new ProviderCommitBatch
        {
            StreamId = stale.StreamId, ExpectedVersion = current, Owner = stale.Owner
        }, f.Ct);
        Assert.True(expired.IsFailure);
        Assert.Equal(InstanceAuthority.Conflict().Error.Message, expired.Error.Message);
    }

    private static void AssertQueuedResume(Fixture f, ProviderCommitBatch proposal)
    {
        Assert.True(proposal.Events.OfType<WorkflowResumeConsumedEvent>().Count() == 1,
            "R04.QueuedResumeConsumed: a premature wake must be consumed with the rearmed queued wait");
        var consumed = Assert.Single(proposal.Events.OfType<WorkflowResumeConsumedEvent>());
        var queued = Assert.Single(proposal.Events.OfType<WorkflowResourcePoolQueuedEvent>());
        Assert.Equal(f.Wait.WaitId, consumed.WaitId); Assert.Equal(f.Wait.FiberId, consumed.FiberId); Assert.Equal(f.Wait.ScopeId, consumed.ScopeId);
        Assert.Equal(consumed.CommandId, queued.CommandId);
    }
}
